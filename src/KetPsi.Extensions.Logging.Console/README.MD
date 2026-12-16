# KetPsi.Extensions.Logging.Console ⚡

A console logger for .NET that allocates nothing per log call, built on `KetPsi.Extensions.Logging.Abstractions`.

In containers (Docker, Kubernetes), logging to stdout is the norm, and the standard console logger allocates strings and arrays for every message. This package formats each intercepted log call as UTF-8 into a reusable per-thread buffer and hands the bytes to a background writer, so a log call allocates nothing.

Against Microsoft's console logger, writing to a null stream (.NET 11, Intel Core i7-12700):

| Case | Microsoft `[LoggerMessage]` | KetPsi interpolated |
|---|---|---|
| Two values | 476.1 ns, 352 B | **371.7 ns, 0 B** |
| Masked card number and a JSON payload | 930.6 ns, 712 B | **472.1 ns, 0 B** |

A scope allocates one node (152 B) when it starts; the log calls inside it allocate nothing. The full table is in the [repository README](https://github.com/ketpsi-net/KetPsi.Logging.Extensions#benchmarks).

## Installation

```bash
dotnet add package KetPsi.Extensions.Logging.Console
```

## Quick Start

In your `Program.cs`:

```csharp
var builder = WebApplication.CreateBuilder(args);

// Clear default loggers and register the Zero-Alloc Console Logger
builder.Logging.ClearProviders();
builder.Logging.AddZeroAllocConsole();

var app = builder.Build();
```

## Configuration (`appsettings.json`)

`KetPsi.Extensions.Logging.Console` uses the `[ProviderAlias("Console")]` metadata, making it a drop-in replacement for standard configuration sections:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning"
    },
    "Console": {
      "FormatterName": "simple",
      "LogToStandardErrorThreshold": "Error",
      "FormatterOptions": {
        "SingleLine": false,
        "IncludeCategory": true,
        "IncludeEventId": false,
        "IncludeScopes": true,
        "TimestampFormat": "yyyy-MM-dd HH:mm:ss.fff "
      }
    }
  }
}
```

## Architecture

```
[ Your Code: logger.LogInformation($"...") ]
                        │
                        ▼ (Compile-time interception via Abstractions)
[ Roslyn Source Generator / Interceptor ]
   - Extracts keys (@OrderId)
   - Generates specialized unboxed struct
                        │
                        ▼ (Typed dispatch, no boxing, no reflection)
[ ZeroAllocationConsoleLogger ]
   - Level filtering by the Microsoft LoggerFactory rules
   - Formats into a per-thread ArrayBufferWriter<byte> in UTF-8 (Simple, Json or Systemd)
                        │
                        ▼ (Pooled byte array through a channel)
[ ConsoleLogProcessor ]
   - Background writer to stdout / stderr; on dispose, every queued line is written (at most 2 s)

```
1. **Roslyn Interceptor:** Hijacks the call site at compile time, bypassing `params object[]` boxing and parameter allocation.
2. **Typed dispatch:** Each generated file registers its state types from a `[ModuleInitializer]`, so the logger reaches the concrete struct without boxing it or using reflection, which keeps it Native AOT safe.
3. **Byte pipeline:** The formatted UTF-8 bytes go through a channel to a background writer for stdout or stderr, chosen by `LogToStandardErrorThreshold`.

## License
MIT License