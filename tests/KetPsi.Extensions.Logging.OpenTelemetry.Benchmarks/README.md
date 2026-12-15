# OpenTelemetry exporter benchmarks

These benchmarks compare KetPsi's OTLP exporter with the OpenTelemetry SDK's
(`OpenTelemetry.Exporter.OpenTelemetryProtocol`). Both export OTLP/HTTP protobuf with matching settings: the
same export interval, the same resource, and the same log calls.

A run counts only if **every record was delivered**. When an exporter's queue overflows, it drops records, and
dropping is cheaper than exporting. A run that loses records therefore looks fast and measures the wrong thing.
Each run compares the number of calls with the number of records the receiver got, and writes `VALID` or
`INVALID`. A KetPsi call that isn't intercepted logs nothing, so a `VALID` KetPsi row also proves the call was
intercepted.

| Benchmark | What it measures |
|---|---|
| `FairOtlpComparison` (BenchmarkDotNet) | Time and allocations per log call on the calling thread. Each iteration is a burst of 1,024 calls. An untimed cleanup then flushes and waits for delivery. |
| `e2e` mode (Windows only) | Total CPU and allocations per delivered record, across all threads: caller, export threads, HTTP and GC. The SDK serializes on its export thread, so caller-side timings don't show that work. |
| `OtlpLoggerBenchmarks` | KetPsi's own hot path, against a no-op HTTP handler. |

Each case logs either plain text or three named values (an `int`, a `string` and a `decimal`). Each runs with
`IncludeFormattedMessage` off (the SDK's default) and on (KetPsi's default).

Plain text is a `$"..."` with no values. Both sides make the same MEL call for it, because an interpolated string
without values is a constant string, which binds to MEL's `LogInformation(string, params object[])`.

## Against a local counting receiver

The receiver decodes every request and counts records per exporter, on ports 54318 (SDK) and 54319 (KetPsi). It
runs in its own process, so its allocations don't show up in the benchmark's numbers.

```powershell
dotnet build tests/KetPsi.Extensions.Logging.OpenTelemetry.Benchmarks -c Release
```

Copy the build output elsewhere first, so the next build doesn't fail on locked files, then start the receiver
from the copy:

```powershell
dotnet <copy>/KetPsi.Extensions.Logging.OpenTelemetry.Benchmarks.dll receiver
```

In a second terminal:

```powershell
dotnet run -c Release --project tests/KetPsi.Extensions.Logging.OpenTelemetry.Benchmarks -- --filter *FairOtlpComparison*
```

The receiver answers immediately, which a real collector doesn't, so use it to check delivery and caller cost,
not for exporter throughput.

## Against an OpenTelemetry Collector

`collector-config.yaml` runs a dedicated collector. It receives OTLP/HTTP, batches the logs (1 s / 1,024) and
then discards them, so nothing leaves the container. It publishes its own `otelcol_receiver_accepted_log_records`
and `otelcol_receiver_refused_log_records` counters, which the benchmarks use to check delivery. Use a collector
that nothing else sends to, or other traffic is counted too.

```powershell
docker run -d --name ketpsi-bench-collector -p 14318:4318 -p 18889:8889 -v "${PWD}/tests/KetPsi.Extensions.Logging.OpenTelemetry.Benchmarks/collector-config.yaml:/etc/otelcol-contrib/config.yaml" otel/opentelemetry-collector-contrib:latest
```

Caller cost per log call:

```powershell
$env:BENCH_TARGET = "collector"; dotnet run -c Release --project tests/KetPsi.Extensions.Logging.OpenTelemetry.Benchmarks -- --filter *FairOtlpComparison*
```

Total CPU per delivered record (Windows only). `BENCH_BURST` is the number of records sent per 15.6 ms timer
tick: 256 is about 16,000 records/s, and 1,024 (the default) is about 65,000 records/s.

```powershell
$env:BENCH_TARGET = "collector"; $env:BENCH_BURST = "256"; dotnet run -c Release --project tests/KetPsi.Extensions.Logging.OpenTelemetry.Benchmarks -- e2e e2e-results.txt
```

The settings:

| Variable | Effect |
|---|---|
| `BENCH_TARGET=collector` | Send to the collector on `localhost:14318` instead of the counting receiver. |
| `BENCH_BURST` | Records per timer tick in `e2e` mode. |
| `BENCH_ONLY` | Run only the matching `e2e` cases, for example `Structured` or `KetPsi Structured False`. |
| `BENCH_DELIVERY_FILE` | Where `FairOtlpComparison` appends its delivery check (default: `ketpsi-otlp-delivery.csv` in the temp folder). |

Check the link before trusting delivery numbers:

```powershell
dotnet run -c Release --project tests/KetPsi.Extensions.Logging.OpenTelemetry.Benchmarks -- sizes http://localhost:14318/v1/logs 40
```

On Docker Desktop for Windows, requests of about 7.5–65 KB stalled about 44 ms each while smaller and larger ones
took under 1 ms. That stall comes from the environment, not from either exporter, and it makes any exporter whose
requests fall in that range drop records under load.

Remove the collector when you're done:

```powershell
docker rm -f ketpsi-bench-collector
```
