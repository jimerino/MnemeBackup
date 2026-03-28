# Mneme 🏛️

**Mneme** is a high-performance backup solution built on **.NET 10**, designed for efficient file backup using the **VCDiff (RFC 3284)** protocol.

The project leverages **Native AOT** for the client-side, ensuring ultra-lightweight, zero-dependency binaries for both Windows and Linux environments.

## 🚀 Key Features

- **Delta Compression:** Custom VCDiff implementation to transmit only byte-level changes between files.
- **Native AOT:** Client compiled directly to native machine code (~15MB executable).
- **Zero-Allocation:** Heavy use of `Span<T>`, `ReadOnlySpan<T>`, and `ArrayPool` for maximum throughput and minimal GC pressure.
- **Hybrid Architecture:**
  - **Server:** Feature-rich WPF interface (Windows-exclusive).
  - **Client:** High-portability native binary (Windows/Linux).
- **License:** Apache License 2.0.

## 📁 Project Structure

```text
/src
├── Mneme.Core      # Shared library (VCDiff logic, models, AOT-compatible)
├── Mneme.Server    # WPF Server application (Management UI)
└── Mneme.Client    # Lightweight Client (Console / Native AOT)