# KetPsi.Extensions.Logging.OpenTelemetry 🌐

The ultimate zero-allocation OpenTelemetry (OTLP) log exporter for extreme-throughput .NET microservices.

The official OpenTelemetry .NET SDK is robust, but under heavy load its object-oriented pipeline (creating `LogRecord` instances, queueing objects, background serialization) creates significant GC pressure.

**KetPsi.Extensions.Logging.OpenTelemetry** bypasses that pipeline: compile-time interception, exact Protobuf size calculation, and raw OTLP binary written into a lock-free byte batcher.

### Performance Gains
* **22x Faster** execution time compared to the standard SDK.
* **0 Bytes Allocated** per log on the hot path (down from ~1KB per log).

## Installation

```bash
dotnet add package KetPsi.Extensions.Logging.OpenTelemetry
```

## Quick Start

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Logging.AddZeroAllocOtlp(opt => opt
    .UseEndpoint("http://localhost:4318/v1/logs")
    .ConfigureResource(new Dictionary<string, string>
    {
        ["service.name"] = "api.gateway",
        ["deployment.environment"] = "Production"
    }));

var app = builder.Build();
```

Or configure the endpoint in `appsettings.json`:

```json
{
  "Logging": {
    "OpenTelemetry": {
      "Endpoint": "http://localhost:4318/v1/logs",
      "Resources": {
        "service.name": "api.gateway"
      }
    }
  }
}
```

The endpoint must be an absolute `http` or `https` URL; anything else fails at startup with a message that says so. A URL without a path, such as `http://collector:4318`, gets the OTLP logs path `/v1/logs` appended. A URL with a path is used as given, for collectors behind a custom route.

## Authentication, timeout and TLS

```csharp
builder.Logging.AddZeroAllocOtlp(opt => opt
    .UseEndpoint("https://otlp.example.com/v1/logs")
    .AddHeader("Authorization", $"ApiKey {apiKey}")   // sent with every export request
    .SetTimeout(TimeSpan.FromSeconds(5))                // per request; the default is 10 s
    .ConfigureHttpHandler(handler =>                    // the exporter's own SocketsHttpHandler
        handler.SslOptions.ClientCertificates = [clientCertificate]));
```

Headers and the timeout can also be configured without code:

| Source | Headers | Timeout |
|---|---|---|
| Environment (OpenTelemetry standard) | `OTEL_EXPORTER_OTLP_HEADERS`, `OTEL_EXPORTER_OTLP_LOGS_HEADERS` (`name1=value1,name2=value2`, URL-encoded values) | `OTEL_EXPORTER_OTLP_TIMEOUT`, `OTEL_EXPORTER_OTLP_LOGS_TIMEOUT` (milliseconds) |
| `appsettings.json` | `Logging:OpenTelemetry:Headers:{name}` | `Logging:OpenTelemetry:Timeout` (milliseconds or `00:00:30`) |

Configuration overrides the environment, and code overrides both (headers are merged by name). Keep secrets such as API keys out of `appsettings.json`: use environment variables or a secret store.

## OTLP payload shape (aligned with the standard .NET exporter)

| Field | Source |
|-------|--------|
| `scope.name` | Logger category name (e.g. `Microsoft.AspNetCore.Routing.EndpointMiddleware`) |
| `body` | **Rendered** message text |
| `attributes.{OriginalFormat}` | Message template when it differs from the body |
| `attributes.logger` | Logger category (also in `scope.name`) |
| `attributes.event.id` / `event.name` | `EventId` when present |
| `event_name` | `EventId.Name` on the LogRecord (OTLP field 12) |
| `attributes.exception.*` | Exception type / message when an exception is logged |
| Active `StartScope` / `BeginScope` | Exported as log attributes |

### Structured formats

```csharp
// Single JSON string attribute
logger.LogInformation($"User {user:@user:json}");

// Nested OTLP map (kvlist) under "user" — backends may flatten for search
logger.LogInformation($"User {user:@user:json:indexed}");

// Scopes (await next so the scope stays active for the request)
using (logger.StartScope($"{user:@user:json:indexed}"))
{
    await next(context);
}
```

Empty resource attribute keys are rejected (Elasticsearch-safe).

## Architecture

```
[ Your Code: logger.LogInformation($"...") ]
                        │
                        ▼ (Compile-time interception)
[ Roslyn Source Generator ]
                        │
                        ▼
[ Protobuf size pre-calculation + Span write ]
                        │
                        ▼
[ Lock-free batcher (per scope.name / category) ]
                        │
                        ▼
[ HTTP worker → OTLP/HTTP protobuf ]
```

## Delivery and troubleshooting

Each batch is posted to the endpoint as one OTLP/HTTP protobuf request. As the OTLP specification describes, `429`, `502`, `503` and `504` responses and connection errors are retried up to three times with exponential backoff (starting at 1 s, honouring `Retry-After`, at most 30 s per wait). Any other non-success status, such as `400`, `401`, `404` or `413`, drops the batch.

The exporter cannot log its own failures through `ILogger`, because that would log into itself. Like the OpenTelemetry SDK, it reports them through an `EventSource` named `KetPsi-Extensions-Logging-OpenTelemetry`:

| Event | Level | Meaning |
|---|---|---|
| `ExportFailed` | Error | A batch was not delivered (status code, reason, attempts). |
| `ExportRetrying` | Warning | A send failed with a retryable outcome and will be retried. |
| `BatchDropped` | Warning | The export queue was full, so a batch was dropped. |
| `RecordDiscarded` | Error | A record failed to encode (for example, a value threw while it was written). That record is left out; the rest of its batch is still sent. |

To watch them in a running process:

```bash
dotnet-trace collect --process-id <pid> --providers KetPsi-Extensions-Logging-OpenTelemetry
```

Under NativeAOT, event sources are off unless the app sets `<EventSourceSupport>true</EventSourceSupport>`.

## License
MIT License
