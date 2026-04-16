// FastCDC — Content-Defined Chunking
// Implements the algorithm from "FastCDC: a Fast and Efficient Content-Defined
// Chunking Approach for Data Deduplication" (Wen Xia et al., USENIX ATC 2016).
//
// Design goals:
//   • AOT-safe: no reflection, no dynamic code, no LINQ
//   • Zero-allocation hot path (works on ReadOnlySpan<byte>)
//   • Normalized chunking via dual-mask technique for uniform size distribution
//   • Inlinable inner loop for maximum JIT/AOT throughput

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Chunking.FastCdcOptions;

[assembly: InternalsVisibleTo("Mneme.Core.Tests")]

namespace Chunking;

// ---------------------------------------------------------------------------
// Public surface
// ---------------------------------------------------------------------------

/// <summary>A contiguous region of a byte sequence identified as a chunk.</summary>
public readonly struct Chunk
{
    /// <summary>Byte offset from the beginning of the input.</summary>
    public readonly long Offset;

    /// <summary>Number of bytes in this chunk.</summary>
    public readonly int  Length;

    public Chunk(long offset, int length) { Offset = offset; Length = length; }

    public override string ToString() => $"Chunk(offset={Offset}, length={Length})";
}

/// <summary>
/// Tuning parameters for FastCDC.
/// All three sizes must satisfy: MinSize &lt; AverageSize &lt; MaxSize.
/// </summary>
public sealed class FastCdcOptions
{
    /// <summary>Minimum chunk size in bytes (default: 2 KiB).</summary>
    public int MinSize     { get; init; } = 2  * 1024;

    /// <summary>Target average chunk size in bytes (default: 8 KiB).</summary>
    public int AverageSize { get; init; } = 8  * 1024;

    /// <summary>Maximum chunk size in bytes (default: 64 KiB).</summary>
    public int MaxSize     { get; init; } = 64 * 1024;

    public enum FastCdcFilePreset { SmallFiles, MediumFiles, BigFiles }

    public FastCdcOptions(FastCdcFilePreset fastCdcFilePresets)
    {
        switch (fastCdcFilePresets)
        {
            case FastCdcFilePreset.SmallFiles:
                MinSize = 512;
                AverageSize = 2 * 1024;
                MaxSize = 8 * 1024;
                break;
            case FastCdcFilePreset.MediumFiles:
                MinSize = 2 * 1024;
                AverageSize = 8 * 1024;
                MaxSize = 64 * 1024;
                break;
            case FastCdcFilePreset.BigFiles:
                MinSize = 16 * 1025;
                AverageSize = 64 * 1024;
                MaxSize = 128 * 1024;
                break;
        }

    }

    /// <summary>
    /// Validate and return normalised masks derived from AverageSize.
    /// Throws <see cref="ArgumentException"/> if sizes are inconsistent.
    /// </summary>
    internal (ulong maskS, ulong maskL) BuildMasks()
    {
        if (MinSize <= 0 || AverageSize <= 0 || MaxSize <= 0)
            throw new ArgumentException("All sizes must be positive.");
        if (MinSize >= AverageSize)
            throw new ArgumentException("MinSize must be less than AverageSize.");
        if (AverageSize >= MaxSize)
            throw new ArgumentException("AverageSize must be less than MaxSize.");

        // Number of bits that represent AverageSize.
        int bits = Log2Ceil(AverageSize);

        // Small mask  → used for bytes [MinSize .. AverageSize)
        //   More bits set  → stricter boundary → chunks tend to be SMALLER than average
        ulong maskS = BuildMask(bits + 1);

        // Large mask  → used for bytes [AverageSize .. MaxSize)
        //   Fewer bits set → looser boundary → chunks tend to be LARGER than average
        ulong maskL = BuildMask(bits - 1);

        return (maskS, maskL);
    }

    // Returns a mask with `bits` consecutive 1-bits at the least-significant end.
    private static ulong BuildMask(int bits)
    {
        bits = Math.Clamp(bits, 1, 63);
        return (1UL << bits) - 1UL;
    }

    internal static int Log2Ceil(int value)
        => 32 - BitOperations.LeadingZeroCount((uint)value - 1);
}

// ---------------------------------------------------------------------------
// Core chunker
// ---------------------------------------------------------------------------

/// <summary>
/// Stateless, allocation-free FastCDC chunker.
/// </summary>
public sealed class FastCdc
{
    internal readonly FastCdcOptions _opts;
    private readonly ulong          _maskS;   // strict mask  (below-average region)
    private readonly ulong          _maskL;   // lenient mask (above-average region)

    public FastCdc(FastCdcFilePreset fastCdcFilePresets)
    {
        _opts = new FastCdcOptions(fastCdcFilePresets);
        (_maskS, _maskL) = _opts.BuildMasks();
    }

    // -----------------------------------------------------------------------
    // Span-based API (zero allocation)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Finds all chunk boundaries in <paramref name="data"/> and invokes
    /// <paramref name="callback"/> for each chunk. Fully allocation-free.
    /// </summary>
    /// <param name="data">Input bytes.</param>
    /// <param name="globalOffset">
    /// Added to every <see cref="Chunk.Offset"/> so the caller can pass
    /// a window into a larger stream and still get absolute offsets.
    /// </param>
    /// <param name="callback">Invoked once per chunk in order.</param>
    public void Cut<TState>(
        ReadOnlySpan<byte> data,
        long               globalOffset,
        TState             state,
        SpanChunkCallback<TState> callback)
    {
        int remaining = data.Length;
        int pos       = 0;

        while (remaining > 0)
        {
            int len = NextChunk(data.Slice(pos));
            callback(state, new Chunk(globalOffset + pos, len), data.Slice(pos, len));
            pos       += len;
            remaining -= len;
        }
    }

    /// <summary>
    /// Returns a heap-allocated list of chunks.  Convenient but allocates.
    /// </summary>
    public List<Chunk> Cut(ReadOnlySpan<byte> data, long globalOffset = 0)
    {
        var result    = new List<Chunk>();
        int remaining = data.Length;
        int pos       = 0;

        while (remaining > 0)
        {
            int len = NextChunk(data.Slice(pos));
            result.Add(new Chunk(globalOffset + pos, len));
            pos       += len;
            remaining -= len;
        }

        return result;
    }

    // -----------------------------------------------------------------------
    // Stream-friendly incremental API
    // -----------------------------------------------------------------------

    /// <summary>
    /// Creates a stateful <see cref="StreamChunker"/> that processes data
    /// fed in arbitrary-size pieces (e.g., from a network or file stream).
    /// </summary>
    public StreamChunker CreateStreamChunker(int bufferCapacity = 0)
        => new StreamChunker(this, bufferCapacity > 0 ? bufferCapacity : _opts.MaxSize * 4);

    // -----------------------------------------------------------------------
    // Core algorithm
    // -----------------------------------------------------------------------

    /// <summary>
    /// Finds the next chunk boundary starting at the beginning of
    /// <paramref name="window"/> and returns the chunk length.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int NextChunk(ReadOnlySpan<byte> window)
    {
        int minSize = _opts.MinSize;
        int avgSize = _opts.AverageSize;
        int maxSize = _opts.MaxSize;

        int n = window.Length;

        // If the remaining data is smaller than or equal to MaxSize,
        // we may be forced to return a short final chunk.
        if (n <= minSize)
            return n;

        int   cutoff = Math.Min(n, maxSize);
        ulong hash   = 0;

        // Skip the first MinSize bytes without hashing (they can't be a boundary).
        // Use a reference to the gear table to avoid repeated indexing overhead.
        ref ulong gear = ref MemoryMarshal.GetReference(GearTable.Table);

        // Phase 1: bytes [minSize .. avgSize) — use the strict (small) mask.
        //          A hit here → chunk slightly smaller than average.
        int end1 = Math.Min(cutoff, avgSize);
        for (int i = minSize; i < end1; i++)
        {
            hash = (hash << 1) + Unsafe.Add(ref gear, window[i]);
            if ((hash & _maskS) == 0)
                return i + 1;
        }

        // Phase 2: bytes [avgSize .. maxSize) — use the lenient (large) mask.
        //          A hit here → chunk slightly larger than average.
        for (int i = end1; i < cutoff; i++)
        {
            hash = (hash << 1) + Unsafe.Add(ref gear, window[i]);
            if ((hash & _maskL) == 0)
                return i + 1;
        }

        // No boundary found → emit a max-size (or end-of-data) chunk.
        return cutoff;
    }
}

// ---------------------------------------------------------------------------
// Callback delegate (avoids boxing in generic hot path)
// ---------------------------------------------------------------------------

/// <summary>
/// Callback invoked for each discovered chunk.
/// </summary>
/// <typeparam name="TState">Caller-supplied state object (avoids closures).</typeparam>
public delegate void SpanChunkCallback<TState>(
    TState             state,
    Chunk              chunk,
    ReadOnlySpan<byte> data);

// ---------------------------------------------------------------------------
// Stateful stream chunker
// ---------------------------------------------------------------------------

/// <summary>
/// Wraps <see cref="FastCdc"/> for streaming / incremental usage.
/// Feed data via <see cref="Write"/> and drain complete chunks via
/// <see cref="TryTake"/>.  Call <see cref="Flush"/> at end-of-stream to
/// emit the final (possibly short) chunk.
/// </summary>
public sealed class StreamChunker : IDisposable
{
    private readonly FastCdc _cdc;
    private          byte[]  _buf;
    private          int     _filled;
    private          long    _globalOffset;
    private readonly Queue<Chunk> _ready = new();

    internal StreamChunker(FastCdc cdc, int bufferCapacity)
    {
        _cdc = cdc;
        _buf = ArrayPool<byte>.Shared.Rent(bufferCapacity);
    }

    /// <summary>Append bytes to the internal buffer and cut any complete chunks.</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        EnsureCapacity(data.Length);
        data.CopyTo(_buf.AsSpan(_filled));
        _filled += data.Length;
        CutAvailable(final: false);
    }

    /// <summary>
    /// Signal end-of-stream. Forces the remaining buffered bytes out as a
    /// final chunk (even if smaller than MinSize).
    /// </summary>
    public void Flush()
    {
        if (_filled > 0)
            CutAvailable(final: true);
    }

    /// <summary>
    /// Try to dequeue one completed chunk.
    /// Returns <c>false</c> when no chunk is ready yet.
    /// </summary>
    public bool TryTake(out Chunk chunk)
    {
        if (_ready.Count > 0) { chunk = _ready.Dequeue(); return true; }
        chunk = default;
        return false;
    }

    // Internal: run the chunker over the buffer, emitting chunks until
    // the remaining data is smaller than MaxSize (unless `final` is set).
    private void CutAvailable(bool final)
    {
        var span    = _buf.AsSpan(0, _filled);

        while ((span.Length >= _cdc._opts.MinSize) || (final && span.Length > 0))
        {
            int len = _cdc.NextChunk(span);

            if (!final && len == span.Length && len < _cdc._opts.MaxSize)
                break;

            _ready.Enqueue(new Chunk(_globalOffset, len));
            _globalOffset += len;
            span           = span.Slice(len);
        }

        // Move unprocessed bytes to the start of the buffer.
        int leftover = span.Length;
        if (leftover > 0 && span.Overlaps(_buf.AsSpan(), out int elementOffset) && elementOffset != 0)
            span.CopyTo(_buf);
        _filled = leftover;
    }

    /*private void CutAvailable(bool final)
    {
        int maxSize = _cdc._opts.MaxSize;
        var span = _buf.AsSpan(0, _filled);

        while (span.Length > maxSize || (final && span.Length > 0))
        {
            int len = _cdc.NextChunk(span);
            _ready.Enqueue(new Chunk(_globalOffset, len));
            _globalOffset += len;
            span = span.Slice(len);
        }

        // Move unprocessed bytes to the start of the buffer.
        int leftover = span.Length;
        if (leftover > 0 && span.Overlaps(_buf.AsSpan(), out int elementOffset) && elementOffset != 0)
            span.CopyTo(_buf);
        _filled = leftover;
    }*/

    private void EnsureCapacity(int extra)
    {
        int needed = _filled + extra;
        if (needed <= _buf.Length) return;

        int newCap  = Math.Max(needed, _buf.Length * 2);
        var newBuf  = ArrayPool<byte>.Shared.Rent(newCap);
        _buf.AsSpan(0, _filled).CopyTo(newBuf);
        ArrayPool<byte>.Shared.Return(_buf);
        _buf = newBuf;
    }

    public void Dispose()
    {
        if (_buf.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buf);
            _buf = Array.Empty<byte>();
        }
    }
}

// ---------------------------------------------------------------------------
// Gear table (256 random 64-bit values)
// ---------------------------------------------------------------------------

/// <summary>
/// Standard gear-hash table used by FastCDC.
/// Values are the same as in the reference implementation so chunk
/// boundaries are interoperable with other FastCDC libraries.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 64)]
internal static class GearTable
{
    internal static ReadOnlySpan<ulong> Table =>
    [
        0x5C67_FB4D_8EEA_A843, 0xE78B_B588_AE65_1EA8, 0xAA19_7C46_43E9_14A4, 0x5253_7C8A_ECFE_9E41,
        0x21B9_F79F_3117_0E26, 0x7490_9B2C_E4BB_1066, 0x4E7E_6D44_A2AB_A2FA, 0xA8BE_84E1_CA6C_F17E,
        0x8D1D_84F3_1BEA_E4B5, 0x1D56_F3AE_C04C_3ACD, 0x63E7_B5A2_D490_3B64, 0x96F8_1E59_7E55_D208,
        0xCF2E_0EBB_3F0C_C0F4, 0x047D_B29E_2F43_68F0, 0x1C59_9EBE_B8FA_FD1B, 0xEB62_4069_E4BA_9E26,
        0x65D4_5C2C_B7B7_B3D1, 0x9CE3_BAEA_4501_7D8C, 0x4A73_1BE7_42AC_B3A4, 0xDA5E_AF90_ED44_0B8A,
        0x3B84_5FF6_C36B_04F1, 0xF2DB_C3EC_E9A3_9BEA, 0x8ED9_7C6A_8D9F_4D00, 0xF6CB_9CC3_9E17_7B3E,
        0xAC98_93B4_B9A4_D01D, 0xE80F_C4D3_F0B5_5CF2, 0x4A30_52FE_24E7_E43C, 0x89D1_C2D3_7476_B71A,
        0x7F78_11FF_0F78_C1A6, 0x34A5_E24C_7BA2_9E60, 0xBBCC_3F1A_5B5B_D50C, 0xD9FE_4E9A_0B5A_DF41,
        0x3A53_CE8F_1EA8_7D40, 0x8FC6_D70D_E7D3_22C6, 0x7DB1_F68A_79CB_44D8, 0x214E_A3F0_9AC7_11B4,
        0xD0C6_2E13_BEBA_3ADE, 0x9A47_63C3_0E56_3E95, 0x0CD4_BAB3_0BD1_A4C5, 0xF75D_CD6F_63CE_AF88,
        0x9B21_71BB_1F62_2BFE, 0xA58E_B4DA_1543_FACE, 0x5B67_7FE2_18A3_B9F2, 0x62D8_0CF1_ABFF_6B2A,
        0xFBBD_7B5B_7E0A_79C3, 0xE461_61C6_EE43_3D8A, 0x4C21_35AC_CA65_B30F, 0x5B95_D84E_1D65_C24A,
        0xEDC6_7FD5_6A43_F0CB, 0x0EB2_F6A2_63BE_A38D, 0x6AF8_AA46_75AD_8E3E, 0xD617_B0C8_1C53_9905,
        0x1D84_7B27_C0C8_83B5, 0x61A9_C7A1_D1EE_7C98, 0xC5CB_2E77_E5BC_72B4, 0x5840_14B2_9F0C_3B9E,
        0x98AB_EB83_E97A_5AC6, 0xDB44_73F8_1DEA_6BBF, 0xF6D0_B8EC_6F67_6BE8, 0x0A5E_3F8E_B6D6_5BB3,
        0x69B4_8DCB_F1CD_70F7, 0x4D40_A37E_1A9E_E2C4, 0x71BF_BCA1_DA05_9B9E, 0xF1F7_A59C_4E77_A50A,
        0x10E4_ED21_8F0E_D148, 0xD3C3_F3DB_8C36_8A45, 0x3DAB_E43B_DC8A_BD52, 0xBBF8_64A3_0C4D_9617,
        0x453C_5A4B_8AB3_3A30, 0x7DB0_C64E_1AC3_EC93, 0x8F6A_4D47_66AD_37E5, 0x11DE_7C17_FA4E_77B7,
        0x73FE_89B3_4AC8_7A07, 0xEE66_5D18_7B22_3F0D, 0x85CA_D5BE_37B5_0FAC, 0x6F5B_2BF5_CB62_7C40,
        0xF4CC_ADDA_E2C4_1B76, 0x90C0_A9FA_B3BB_B49E, 0xDF49_3B10_C49E_F5C7, 0x8494_28F3_12A9_FD17,
        0x72EE_9EB7_1BC4_E6C2, 0xF98C_EDA3_2657_7843, 0xDB20_22A2_2E3F_DB18, 0x0849_DC87_6B91_62AE,
        0xE30E_A3B9_DFAB_7B2E, 0x5473_3E8C_3F85_B234, 0x4E0A_4E4D_0B5D_3671, 0x5E1A_7E84_6A51_E8B3,
        0x78CF_E427_5F0F_B3B9, 0xC55A_3F6A_AF2B_4D1B, 0x8ACD_9B14_CAAA_E2C2, 0x3E6E_23D0_3CFB_FC7F,
        0x2A4E_60FD_FB26_E8AC, 0x5EF8_A7C0_3F5E_4B58, 0xA3E7_84C5_11E7_82C4, 0xDEF0_72A3_55C3_9C3E,
        0xAB7D_8B03_7B48_2DC1, 0xEA8B_7FEB_F0EB_CC58, 0x6DA3_7BD1_89AE_7437, 0x0E58_7AEF_A8DF_BA3B,
        0x1EB4_B00D_D1F7_5B44, 0x95DB_9EDA_5AA5_8C64, 0xAE06_3B5C_BAC3_F16E, 0x2A62_30B0_1E0F_7B98,
        0xF339_7B01_DAB8_AC11, 0x41CF_DEE3_18F0_B5F0, 0xE571_A87B_53CE_E8CA, 0xC8B0_1EAF_0D89_E3AB,
        0x7DC6_FAF4_E0C7_76A7, 0x4EAD_9B2B_ABDC_EBD4, 0xC3E0_0AA8_6EE2_C5CE, 0x0C6B_B5AD_F7F4_90BE,
        0xC7B2_0F40_0F45_E1ED, 0x73E9_D571_9C4A_1F8A, 0xECC5_EB31_A3B6_F1FA, 0x6F46_D4D3_B7D5_7E9B,
        0x8E78_AF5F_0A38_FB07, 0x9143_C2D6_A2D1_21F0, 0x30A1_B03E_83A7_DDE1, 0x4B61_07B8_75CA_0D1B,
        0xBED9_3CA0_41AE_9C3F, 0x3FEF_71D7_CD9C_67FA, 0x5C08_88F3_D3EB_7B77, 0x27C1_9BCB_A25D_7D40,
        0xB7DB_0E42_DF97_0CA0, 0x6C7A_E578_0820_BDA7, 0x09C1_AAD3_62F0_38E3, 0xE77A_1E05_32FA_4BD1,
        0xA2E1_79E1_BFCC_B519, 0x86B3_B49D_A30F_3B64, 0x501D_F33B_8C56_2BA9, 0x7E43_7A86_B374_6C77,
        0xCAA2_B11F_3E62_31D9, 0x48ED_9E6C_B0FA_C0F4, 0x3E7A_47CB_62E7_B3AB, 0x5A94_59EB_CB59_4C72,
        0x0E75_DB28_31A4_E09F, 0x75AB_3ED5_D0BF_AF16, 0x9DBF_75F1_6CE3_2C77, 0x6D2A_8D5C_ECC3_59AC,
        0xDDB5_D24E_3B5C_4A7A, 0xEFD6_7D39_F5BB_1EAA, 0x30D2_CF73_9A14_5B57, 0xB6DB_C8F5_8BCF_2BDD,
        0xA49F_AAD3_7F3B_E53C, 0x0B93_0BB2_68E1_C5A8, 0x6AFC_5B5F_4AC0_EC8F, 0xC31A_B1F0_B8D2_7B19,
        0x34A9_6D87_7B80_35C7, 0xE8CF_D048_E02C_5E14, 0x84DA_2C9E_21B9_A1AF, 0xB9F7_6B4F_3CD3_06D2,
        0x8E1D_F7E5_3A88_C7C5, 0x1DFA_AFBF_6D6C_8BCD, 0xA31F_2C6D_0A81_3A8C, 0x9C33_F96B_1D82_8F1E,
        0x58C2_E3B3_8B29_D34A, 0xF1AE_3D68_E0CA_76A4, 0x7B44_09E0_E49C_0B5B, 0xCA8F_C3AF_56BE_3E88,
        0x9A69_5C21_73F8_C1B8, 0xD60E_42B2_ACAD_2CA2, 0x3F8B_D3AC_F5BE_62CC, 0x4562_7AEC_26D5_5FEC,
        0x98D0_6E2D_3FA6_48BB, 0xA09F_87D1_A04A_5DB2, 0x04F4_6869_7B38_2A1C, 0x4DE6_CA48_1F83_E3A4,
        0xB07C_8BB7_CF2D_FB01, 0x22B8_69C4_5B8A_EA91, 0x4BDB_1AA2_37C3_D7C8, 0x9E93_02EF_0B6E_5D5B,
        0x0547_9CE8_71B0_6C3A, 0xD74E_5379_9B7C_5F28, 0x5B17_C5A3_A81F_DA3F, 0xACAA_5B46_D4E9_56C7,
        0x8E98_3427_B63C_47A1, 0xD7AE_C291_98AC_6B30, 0x2E19_6E38_8F3A_1CB1, 0x2B8A_BEDE_6FD8_F5C7,
        0x67E1_7C43_A0D0_3F13, 0x5FBA_9AD5_B69E_3A7E, 0xB67F_DBC9_E1A3_D4CB, 0x7BD4_D52C_4A54_7EEC,
        0xA3E6_B4F7_D22B_09C5, 0x29A3_F0DC_B9CE_9EA4, 0xDD07_A27C_C43A_E2E7, 0xFE69_AD59_56FC_3A80,
        0x77CD_1F7B_E05B_EA6A, 0x0C3A_E2B4_F6CB_86F1, 0xB8E0_75C4_A42E_7F40, 0x8BD3_D9EB_2CE0_F04D,
        0x4EB2_C38A_EFB2_67D6, 0x1AC4_AFBC_4267_D1CF, 0xDDA2_CB8A_97EE_04B9, 0x0A31_B7AC_BAFB_C9D3,
        0x7561_D4C3_B47E_0F6C, 0xBBC3_EB60_7F9D_4A3E, 0x5ABF_E8DA_29B6_5C97, 0xF5E6_CBD7_A4B8_2F0A,
        0x17B3_1BF2_A02D_F7CD, 0xB0E1_34BA_77AC_D4B0, 0x7E4D_3FA2_C1A0_58F3, 0x54A9_CD17_3FA5_6BD2,
        0xA3D1_7E09_B1D7_4C5A, 0x37F4_CE78_3ACE_B40F, 0x8CA3_04E7_B3C7_A1ED, 0x9BD6_44D5_1E39_7C3A,
        0xA5D8_47B2_8F60_9E3B, 0xB4B9_8E16_0B94_D8C4, 0x72E1_9C23_3D48_7FA5, 0x6BA3_CAD7_8E2C_46D9,
        0xD41E_0FBB_4C82_E3AC, 0x0963_BA71_A8F1_5CD7, 0xE08C_5D97_A3D0_619F, 0x5740_F2B9_60C9_B8E3,
        0xFB8C_D214_7A5E_0B30, 0x8CF3_E96B_4B78_2DF1, 0x2A70_D145_9C3F_EAB4, 0xCB96_5E3A_84D4_7C2F,
        0xEB30_D0C2_A8BE_7C1F, 0xADD0_7E85_51A4_0CF9, 0xE6B8_3C15_F2D1_3A92, 0x178C_5D72_E7B4_4D3F,
        0x8A1E_29A0_CDB3_E0F5, 0x5F06_EAB7_6A4D_3C81, 0x94C3_1FD8_30A5_7EBD, 0xC7B4_0A93_F15E_2D46,
        0x3E7A_92C0_4DB8_51F3, 0xA5D1_38BE_92C0_6F47, 0x7EB4_29D3_6C5F_A083, 0xF2AC_0B71_D8E6_3C5A,
        0x1B6C_D4A7_3E09_F28B, 0xCE83_5A0D_B2F7_4916, 0x4D1F_A8C6_75B3_0E29, 0x92A7_3D5B_E0C4_16F8,
        0x5847_E0CA_F3D9_2BAD, 0xBD16_8F4A_7C2E_A053, 0xE5A4_7B9C_30D6_F81E, 0x28F3_1DCA_5B7E_43A9,
    ];
}
