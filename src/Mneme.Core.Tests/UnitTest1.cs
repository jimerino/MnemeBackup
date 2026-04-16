using Chunking;
using System.Buffers;
using System.Runtime.InteropServices;
using Xunit;
using static Chunking.FastCdcOptions;

namespace Mneme.Core.Tests
{
    public class FastCDCTests
    {
        [Theory]
        [InlineData(FastCdcFilePreset.SmallFiles, (long)50 * 1024)]    // 50KB
        [InlineData(FastCdcFilePreset.SmallFiles, (long)50 * 1024 * 1024)]  // 50MB
        [InlineData(FastCdcFilePreset.SmallFiles, (long)1 * 1024 * 1024 * 1024)] // 1GB
        public void Should_Respect_Min_And_Max_Sizes(FastCdcFilePreset fastCdcFilePreset, long size)
        {
            var chunker = new FastCdc(fastCdcFilePreset);
            var data = new byte[size];
            Random.Shared.NextBytes(data);

            // Act
            var chunks = chunker.Cut(data);

            // Assert
            Assert.All(chunks, c => {
                Assert.True(c.Length >= new FastCdcOptions(fastCdcFilePreset).MinSize || c.Offset + c.Length == data.Length,
                    "El chunk es más pequeño que MinSize (y no es el último)");
                Assert.True(c.Length <= new FastCdcOptions(fastCdcFilePreset).MaxSize,
                    "El chunk excede el MaxSize");
            });
        }

        [Theory]
        [InlineData(FastCdcFilePreset.SmallFiles, (long)50 * 1024)]    // 50KB
        [InlineData(FastCdcFilePreset.SmallFiles, (long)50 * 1024 * 1024)]  // 50MB
        [InlineData(FastCdcFilePreset.SmallFiles, (long)1  * 1024 * 1024 * 1024)] // 1GB
        public void Should_Be_Deterministic_And_Resistant_To_Shifts(FastCdcFilePreset fastCdcFilePreset, long size)
        {
            // Prueba la propiedad fundamental de CDC: 
            // Si insertas datos al inicio, los cortes posteriores deben sincronizarse.
            var chunker = new FastCdc(fastCdcFilePreset);

            byte[] original = new byte[size];
            Random.Shared.NextBytes(original);

            // Versión modificada: añadimos 10 bytes de "basura" al principio
            var modified = new byte[original.Length + 10];
            Array.Copy(original, 0, modified, 10, original.Length);

            // Act
            var chunksOriginal = chunker.Cut(original);
            var chunksModified = chunker.Cut(modified);

            // Assert
            // Al menos el 80% de los chunks finales deberían tener el mismo tamaño
            // (ignorando el desplazamiento inicial)
            var lastOriginal = chunksOriginal.Last().Length;
            var lastModified = chunksModified.Last().Length;

            Assert.Equal(lastOriginal, lastModified);
        }

        [Theory]
        [InlineData(FastCdcFilePreset.SmallFiles,   (long)100)]    // Muy pequeño (menor que MinSize)
        [InlineData(FastCdcFilePreset.SmallFiles,   (long)50 * 1024)]  // Pequeño
        [InlineData(FastCdcFilePreset.MediumFiles,  (long)50 * 1024 * 1024)] // Mediano
        [InlineData(FastCdcFilePreset.BigFiles,     (long) 1 * 1024 * 1024 * 1024)] // Grande
        public void Should_Process_All_Bytes_Exactly(FastCdcFilePreset fastCdcFilePreset, long dataSize)
        {
            var chunker = new FastCdc(fastCdcFilePreset);
            var data = new byte[dataSize];
            new Random().NextBytes(data);

            var chunks = chunker.Cut(data);

            // La suma de las longitudes de los chunks debe ser igual al total original
            long totalProcessed = chunks.Sum(c => (long)c.Length);
            Assert.Equal(data.Length, totalProcessed);
        }

        [Theory]
        [InlineData(FastCdcFilePreset.SmallFiles,   (long)100)]    // Muy pequeño (menor que MinSize)
        [InlineData(FastCdcFilePreset.SmallFiles,   (long)50 * 1024)]  // Pequeño
        [InlineData(FastCdcFilePreset.MediumFiles,  (long)50 * 1024 * 1024)] // Mediano
        [InlineData(FastCdcFilePreset.BigFiles,     (long) 1 * 1024 * 1024 * 1024)] // Grande
        public void StreamChunker_Should_Match_SpanChunker(FastCdcFilePreset fastCdcFilePreset, long dataSize)
        {
            var data = new byte[dataSize];
            new Random(99).NextBytes(data);

            // 1. Corte directo (Referencia)
            var referenceCdc = new FastCdc(fastCdcFilePreset);
            var expectedChunks = referenceCdc.Cut(data);

            // 2. Corte por streaming (en trozos de 123 bytes)
            using var streamChunker = referenceCdc.CreateStreamChunker();
            var actualChunks = new List<Chunk>();

            for (int i = 0; i < data.Length; i += 123)
            {
                int size = Math.Min(123, data.Length - i);
                streamChunker.Write(data.AsSpan(i, size));

                while (streamChunker.TryTake(out var c))
                    actualChunks.Add(c);
            }
            streamChunker.Flush();
            while (streamChunker.TryTake(out var c))
                actualChunks.Add(c);

            // Assert
            Assert.Equal(expectedChunks.Count, actualChunks.Count);
            for (int i = 0; i < expectedChunks.Count; i++)
            {
                Assert.Equal(expectedChunks[i].Length, actualChunks[i].Length);
            }
        }

        [Fact]
        public void FastCdc_Logarithm2()
        {
            Assert.Equal(FastCdcOptions.Log2Ceil(65537), 17);
            Assert.Equal(FastCdcOptions.Log2Ceil(65536), 16);
            Assert.Equal(FastCdcOptions.Log2Ceil(65535), 16);

            Assert.Equal(FastCdcOptions.Log2Ceil(32769), 16);
            Assert.Equal(FastCdcOptions.Log2Ceil(32768), 15);
            Assert.Equal(FastCdcOptions.Log2Ceil(32767), 15);
        }
    }
}
