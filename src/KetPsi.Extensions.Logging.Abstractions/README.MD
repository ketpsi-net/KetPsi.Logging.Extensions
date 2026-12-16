# KetPsi.Extensions.Logging 🚀

[![NuGet](https://img.shields.io/nuget/v/KetPsi.Extensions.Logging.Abstractions.svg)](https://www.nuget.org/packages/KetPsi.Extensions.Logging.Abstractions/)
[![.NET](https://img.shields.io/badge/.NET-9.0%20%7C%2010.0%20%7C%2011.0-purple.svg?style=flat-square)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg?style=flat-square)](LICENSE)

**KetPsi.Extensions.Logging** lets you write structured logs as plain interpolated strings, and turns each call into allocation-free structured logging at compile time.

```csharp
logger.LogInformation($"Order {orderId:@OrderId} for {customer:@Customer} total {amount:@Amount}");
```

It works with the standard `ILogger` from `Microsoft.Extensions.Logging`. A source generator uses C# 12 **interceptors** to replace each call site with generated code that hands the logger a strongly-typed struct: no `params object[]`, no boxing, and no message string built on the calling thread. The output is real structured logging, with named properties and an `{OriginalFormat}` template.

## The problem

Every .NET engineer learns the rule: **never use string interpolation in `ILogger` calls.**

```csharp
// ❌ Builds a string on every call and loses the structured properties
logger.LogInformation($"Order {orderId} failed for user {userId}");

// ⚠️ Structured, but the names and the arguments are matched by position, so they can drift apart
logger.LogInformation("Order {OrderId} failed for user {UserId}", orderId, userId);

// ⚠️ Fast, but needs a partial method declared for every message
[LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Order {OrderId} failed for user {UserId}")]
public static partial void LogOrderFailed(ILogger logger, string orderId, string userId);
```

With KetPsi the first form is the right one. Each property name sits next to its value, so a template and its arguments can't get out of step:

```csharp
logger.LogInformation($"Order {orderId:@OrderId} failed for user {userId:@UserId}");
```

---

## Key features

- **Structured logging as interpolated strings.** Name a property inline with `@` (`{orderId:@OrderId}`). Without a name, it's taken from the expression: `{orderId}` is `orderId` and `{order.Id}` is `Id`.
- **No boxing or per-call allocation.** Values are captured by an interpolated string handler into pooled buffers and read back as their own types.
- **Masking in the template.** `{card:@Card:mask}` or `{card:@Card:mask:4..8}`. Masking fails closed: a range that would hide nothing masks the whole value.
- **JSON in the template.** `{payload:@Payload:json}` serializes a value, using your `JsonSerializerContext` under Native AOT.
- **Native AOT safe.** No runtime reflection. CI publishes and runs a Native AOT app on every change.
- **Works with other logging providers.** Serilog, Application Insights or the OpenTelemetry SDK registered next to KetPsi's sinks still receive every value by name, plus `{OriginalFormat}`.
- **No silent failures.** A log call the generator can't intercept fails the build (`KPL005`), instead of logging nothing.

## Benchmarks

### Console

KetPsi's console logger against Microsoft's (`AddConsole`), both writing to a null stream. The baseline is Microsoft's `[LoggerMessage]` source generator. BenchmarkDotNet 0.16, .NET 11.0.1, Intel Core i7-12700, Windows 11.

| Case | Microsoft template | Microsoft `[LoggerMessage]` | KetPsi interpolated |
|---|---|---|---|
| Two values | 504.2 ns, 376 B | 476.1 ns, 352 B | **371.7 ns, 0 B** |
| Masked card number | 615.2 ns, 504 B | 574.6 ns, 480 B | **399.2 ns, 0 B** |
| Masked card number and a JSON payload | 839.2 ns, 736 B | 930.6 ns, 712 B | **472.1 ns, 0 B** |
| A scope around one log call | 586.7 ns, 496 B | – | **352.3 ns, 152 B** |

For the Microsoft cases, the masked string and the JSON string are built before the call, as you would have to do without KetPsi. A KetPsi scope allocates one immutable node per scope; the log calls inside it allocate nothing. The benchmark code is in [tests/KetPsi.Extensions.Logging.Benchmarks](tests/KetPsi.Extensions.Logging.Benchmarks).

### OpenTelemetry (OTLP)

KetPsi's OTLP exporter against the OpenTelemetry SDK's (`OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.18.0), both sending OTLP/HTTP protobuf to an OpenTelemetry Collector. Only runs where every record was delivered count. .NET 11.0.1, Intel Core i7-12700, Windows 11.

Per log call, on the calling thread:

| Case | Formatted message | OpenTelemetry SDK | KetPsi |
|---|---|---|---|
| Three named values | off | 188.9 ns, 170 B | 218.7 ns, **2 B** |
| Three named values | on | 278.7 ns, 277 B | 274.7 ns, **2 B** |
| Plain text, no values | off | 150.9 ns, 49 B | 181.0 ns, 81 B |

Total CPU per delivered record, all threads included (three named values, about 16,000 records/s):

| Formatted message | OpenTelemetry SDK | KetPsi |
|---|---|---|
| off | 877–1,052 ns, 196 B | 783–947 ns, 4.3 B |
| on | 1,072–1,185 ns, 300 B | 903–938 ns, 6 B |

KetPsi allocates almost nothing and uses about 10–20% less CPU per record in total. Its per-call time is similar or slightly higher, because it encodes protobuf on the calling thread, while the SDK does that work later on its export thread. Plain text without values isn't intercepted: it binds to Microsoft's own `LogInformation(string, params object[])`.

The benchmark code, with the delivery checks and the collector setup, is in [tests/KetPsi.Extensions.Logging.OpenTelemetry.Benchmarks](tests/KetPsi.Extensions.Logging.OpenTelemetry.Benchmarks).

---

## Usage & Setup

This package is typically consumed implicitly by the specific KetPsi logger implementations (Console, OpenTelemetry). However, you must enable C# 12 Interceptors in your `.csproj` so the generator can intercept the log calls:

```xml
<PropertyGroup>
  <TargetFramework>net11.0</TargetFramework>
  <ImplicitUsings>enable</ImplicitUsings>
  <Nullable>enable</Nullable>
  <!-- REQUIRED: Opt-in to C# 12 Interceptors -->
  <InterceptorsPreviewNamespaces>$(InterceptorsPreviewNamespaces);KetPsi.Extensions.Logging</InterceptorsPreviewNamespaces>
</PropertyGroup>
```

Build with the .NET 9 SDK (9.0.100) or later, or the .NET 11 SDK to target `net11.0`. The source generator needs Roslyn 4.12, which those SDKs include.

Once configured, interpolated log calls are intercepted:

```csharp
logger.LogInformation($"Processed order {orderId:@OrderId} for customer {customerId:@CustomerId}");
```

To configure the console logger, see [KetPsi.Extensions.Logging.Console](https://github.com/ketpsi-net/KetPsi.Logging.Extensions/tree/main/src/KetPsi.Extensions.Logging.Console).

To configure the OpenTelemetry exporter, see [KetPsi.Extensions.Logging.OpenTelemetry](https://github.com/ketpsi-net/KetPsi.Logging.Extensions/tree/main/src/KetPsi.Extensions.Logging.OpenTelemetry).

## Syntax Guide

### 1. Standard Structured Log
Prefix property names with `@` inside interpolation expressions:

```csharp
logger.LogInformation($"Processed order {orderId:@OrderId} for customer {customerId:@CustomerId} with amount {amount:@Amount:N0}");
```
*Emits structured properties `OrderId` and `CustomerId` without parameter matching bugs.*

---

### 2. Sensitive Data Masking (`:mask:start..end`)
Mask credit cards, tokens, or personal identifiers without creating temporary substring allocations:

```csharp
// Masks characters between index 4 and index 8
logger.LogInformation($"Payment processed on card {cardNumber:@Card:mask:4..8}");
// Output: Payment processed on card 4532****1092
```

Masking fails closed: when the range would hide nothing for a value, the whole value is masked. `{pin:@Pin:mask}` keeps the last 4 characters visible, so a 4-digit PIN or a 3-digit CVV is written as `****` or `***`, never in clear. A constant range that can never hide anything, such as `mask:5..2`, also gets warning `KPL004` at build time.

---

### 3. Zero-Alloc Inline JSON (`:json`)
Serializes complex records/DTOs directly into UTF-8 stream buffers without intermediate string allocations:

```csharp
var payload = new TransactionPayload(Amount: 150.50m, Currency: "USD");

logger.LogInformation($"Incoming checkout {payload:@Payload:json}");
```

---

### 4. Zero-Alloc Scopes
```csharp
using (logger.StartScope($"Tenant: {tenantId:@TenantId}"))
{
    logger.LogInformation("Processing tenant jobs...");
}
```

### 5. Alignment and format strings

Standard alignment and format strings work after the name:

```csharp
logger.LogInformation($"Total {amount:@Amount:N2} for {customer,-20:@Customer}");
```

---

## Working with other logging providers

KetPsi's sinks read the generated struct directly. Any other provider registered in the same `LoggerFactory`, such as Serilog, Application Insights or the OpenTelemetry SDK, reads the state as `IReadOnlyList<KeyValuePair<string, object?>>`, as it does for a Microsoft message template. It gets every value under its name, followed by `{OriginalFormat}`. Masked and `:json` values are passed as their rendered text, so no provider sees the raw value. Only those providers box the state.

## Calls that can't be intercepted (`KPL005`)

A source generator never sees another generator's output. A `logger.LogWarning($"...")` in a Razor `@code` block, or in any other generated source, can't be intercepted, so it would log nothing. The build reports it as error `KPL005`. Use a message template there instead:

```csharp
logger.LogWarning("Order {OrderId} failed", orderId);
```

## License
MIT License