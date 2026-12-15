#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;

using KetPsi.Extensions.Logging.OpenTelemetry;
using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;

/// <summary>
/// Builds one exporter of each kind with matching settings. With BENCH_TARGET=collector both send to a real
/// OpenTelemetry Collector (otel/opentelemetry-collector-contrib, logs batched then discarded) on localhost:14318,
/// used by nothing else, and delivery is read from the collector's own otelcol_receiver_accepted/refused_log_records
/// counters on its Prometheus endpoint (localhost:18889); otherwise they send to <see cref="OtlpCountingReceiver"/>.
/// </summary>
public sealed class FairArm : IDisposable
{
    public static readonly bool UseCollector = Environment.GetEnvironmentVariable("BENCH_TARGET") == "collector";
    private const string CollectorEndpoint = "http://localhost:14318/v1/logs";
    private const string CollectorMetrics = "http://localhost:18889/metrics";

    // Same export interval on both sides. The SDK batches by records (512 per request, 2,048 queued: its defaults);
    // KetPsi batches by bytes (64 KB buffers, 1,024 queued: its defaults).
    public const int ExportIntervalMs = 2_000;
    public const int SdkMaxExportBatchSize = 512;
    public const int SdkMaxQueueSize = 2_048;

    private readonly ServiceProvider _services;
    private readonly HttpClient _control;
    private readonly Action _flush;
    private readonly Action _waitExported;
    private Func<long> _exporterDropped = () => -1;

    /// <summary>Records the exporter itself dropped (queue full), read from its internals; -1 if unavailable.</summary>
    public long ExporterDropped() => _exporterDropped();
    private readonly string _serviceName;
    private readonly long _baseline;

    public string Name { get; }
    public ILogger Logger { get; }

    private FairArm(string name, int port, ServiceProvider services, Func<ServiceProvider, (Action Flush, Action WaitExported)> flush)
    {
        Name = name;
        _services = services;
        _serviceName = ServiceName(name);
        _control = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}/") };
        if (!UseCollector) _control.GetStringAsync("reset").GetAwaiter().GetResult();
        _baseline = UseCollector ? CollectorCount() : 0; // the collector's counters are cumulative: count from here
        _refusedBaseline = UseCollector ? CollectorCounter("otelcol_receiver_refused_log_records") : 0;
        Logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Bench.Orders");
        (_flush, _waitExported) = flush(services);
        _exporterDropped = name == "KetPsi" ? KetPsiDropped(services) : SdkDropped(services);
    }

    private static Func<long> KetPsiDropped(ServiceProvider services)
    {
        var batcher = services.GetServices<ILoggerProvider>().OfType<ZeroAllocOtlpLoggerProvider>().Single().Batcher;
        // DroppedRecords: dropped before encoding while saturated. DroppedBatches: whole buffers dropped (records unknown).
        return () => batcher.DroppedRecords * 1_000_000 + batcher.DroppedBatches; // printed as records:batches below
    }

    private static Func<long> SdkDropped(ServiceProvider services)
    {
        const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        object provider = services.GetRequiredService<LoggerProvider>();
        object? processor = provider.GetType().GetProperty("Processor", Any)?.GetValue(provider);
        var dropped = processor?.GetType().GetProperty("DroppedCount", Any);
        return dropped is null ? () => -1 : () => (long)dropped.GetValue(processor)!;
    }

    private static string ServiceName(string arm) => "bench-" + arm.ToLowerInvariant();
    private static string Endpoint(int port) => UseCollector ? CollectorEndpoint : $"http://localhost:{port}/v1/logs";

    // The collector's own receiver counters. Only the benchmark talks to this collector and the arms run one after
    // another, so the change since this arm started is exactly this arm's records.
    private long CollectorCount() => CollectorCounter("otelcol_receiver_accepted_log_records");
    public long CollectorRefused() => CollectorCounter("otelcol_receiver_refused_log_records") - _refusedBaseline;
    private long _refusedBaseline;

    private long CollectorCounter(string name)
    {
        string text = _control.GetStringAsync(CollectorMetrics).GetAwaiter().GetResult();
        double total = 0;
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith(name, StringComparison.Ordinal)) continue;
            total += double.Parse(line[(line.LastIndexOf(' ') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        }
        return (long)total;
    }

    public static FairArm Microsoft(bool includeFormattedMessage)
    {
        int port = OtlpCountingReceiver.MicrosoftPort;
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddOpenTelemetry(options =>
            {
                options.IncludeFormattedMessage = includeFormattedMessage;
                options.IncludeScopes = false;
                options.SetResourceBuilder(ResourceBuilder.CreateEmpty().AddService(ServiceName("Microsoft")));
                options.AddOtlpExporter((exporter, processor) =>
                {
                    exporter.Endpoint = new Uri(Endpoint(port));
                    exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
                    processor.ExportProcessorType = ExportProcessorType.Batch;
                    processor.BatchExportProcessorOptions.ScheduledDelayMilliseconds = ExportIntervalMs;
                    processor.BatchExportProcessorOptions.MaxExportBatchSize = SdkMaxExportBatchSize;
                    processor.BatchExportProcessorOptions.MaxQueueSize = SdkMaxQueueSize;
                });
            });
        });
        // ForceFlush returns once the exporter has the collector's responses.
        return new FairArm("Microsoft", port, services.BuildServiceProvider(),
            sp => { var provider = sp.GetRequiredService<LoggerProvider>(); return (() => provider.ForceFlush(), () => provider.ForceFlush()); });
    }

    public static FairArm KetPsi(bool includeFormattedMessage)
    {
        int port = OtlpCountingReceiver.KetPsiPort;
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddZeroAllocOtlp(options => options
                .UseEndpoint(Endpoint(port))
                .ConfigureResource(new() { ["service.name"] = ServiceName("KetPsi") })
                .IncludeFormattedMessage(includeFormattedMessage));
        });
        // After Flush, wait until every queued batch has a response (accepted or failed), like the SDK's ForceFlush.
        return new FairArm("KetPsi", port, services.BuildServiceProvider(), sp =>
        {
            var batcher = sp.GetServices<ILoggerProvider>().OfType<ZeroAllocOtlpLoggerProvider>().Single().Batcher;
            return (batcher.Flush, () =>
            {
                batcher.Flush();
                var watch = Stopwatch.StartNew();
                while (batcher.ExportedBatches + batcher.FailedBatches < batcher.EnqueuedBatches
                       && watch.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(1);
            });
        });
    }

    /// <summary>Requests, records, discarded, bytes, malformed, then the sample record's lines.</summary>
    public string[] Stats()
    {
        if (UseCollector) return ["0", (CollectorCount() - _baseline).ToString(), CollectorRefused().ToString(), "0", "0", "(collector)"];
        string[] lines = _control.GetStringAsync("stats").GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return [.. lines[0].Split(' '), .. lines[1..]];
    }

    public long Received() => UseCollector ? CollectorCount() - _baseline : long.Parse(Stats()[1]);

    /// <summary>Sends everything buffered and waits until the exporter is done with it (not for the collector).</summary>
    public void WaitExported() => _waitExported();

    /// <summary>Sends everything buffered and waits until the receiver has <paramref name="sent"/> records.</summary>
    public bool Drain(long sent, TimeSpan timeout)
    {
        _flush();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (Received() >= sent) return true;
            Thread.Sleep(1);
        }
        return false;
    }

    public void Dispose()
    {
        _services.Dispose();
        _control.Dispose();
    }
}

/// <summary>
/// Caller cost per log call, with every record delivered. BenchmarkDotNet would otherwise call the method tens of
/// millions of times back to back, which overflows either exporter's queue so both start dropping (and dropping is
/// cheap). Instead each iteration is one burst of 1,024 calls (two full SDK batches, within its 2,048-record queue),
/// and an untimed <see cref="IterationCleanup"/> flushes and waits until the receiver has every record. The global
/// cleanup compares calls with decoded records and writes VALID or INVALID to the delivery file; a KetPsi call that
/// was not intercepted logs nothing, so a VALID KetPsi row also proves interception.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(Config))]
public class FairOtlpComparison
{
    public const int Burst = 1_024;

    private sealed class Config : ManualConfig
    {
        public Config()
        {
            AddJob(Job.Default
                .WithInvocationCount(Burst)
                .WithUnrollFactor(1)
                .WithWarmupCount(10)
                .WithIterationCount(FairArm.UseCollector ? 50 : 100)
                .WithLaunchCount(FairArm.UseCollector ? 2 : 3));
            AddColumn(StatisticColumn.Median, StatisticColumn.P95, StatisticColumn.OperationsPerSecond);
        }
    }

    /// <summary>
    /// False is the OpenTelemetry SDK's default (body = template, nothing rendered on the caller). True renders the
    /// message into the body, which is KetPsi's default.
    /// </summary>
    [Params(false, true)]
    public bool IncludeFormattedMessage;

    private FairArm _arm = null!;
    private ILogger _logger = null!;
    private long _calls, _plain, _structured;
    private int _undelivered;

    private readonly int _orderId = 12345;
    private readonly string _customer = "ACME Corp";
    private readonly decimal _amount = 1500.75m;

    [GlobalSetup(Targets = [nameof(Microsoft_Plain), nameof(Microsoft_Structured)])]
    public void SetupMicrosoft() { _arm = FairArm.Microsoft(IncludeFormattedMessage); _logger = _arm.Logger; }

    [GlobalSetup(Targets = [nameof(KetPsi_Plain), nameof(KetPsi_Structured)])]
    public void SetupKetPsi() { _arm = FairArm.KetPsi(IncludeFormattedMessage); _logger = _arm.Logger; }

    [IterationCleanup]
    public void Drain()
    {
        if (FairArm.UseCollector) _arm.WaitExported(); // the collector's count lags ~1 s; delivery is checked at the end
        else if (!_arm.Drain(_calls, TimeSpan.FromSeconds(30))) _undelivered++;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _arm.Drain(_calls, TimeSpan.FromSeconds(60));
        string[] stats = _arm.Stats();
        long requests = long.Parse(stats[0]), received = long.Parse(stats[1]), discarded = long.Parse(stats[2]);
        long bytes = long.Parse(stats[3]), malformed = long.Parse(stats[4]);
        bool valid = received == _calls && discarded == 0 && malformed == 0 && _undelivered == 0;
        string sample = string.Join(" | ", stats[5..]).Replace(",", ";");
        string kind = _plain > 0 && _structured == 0 ? "Plain" : _structured > 0 && _plain == 0 ? "Structured" : "?";

        string line = string.Join(",",
            DateTime.UtcNow.ToString("O"), _arm.Name, kind, IncludeFormattedMessage, _calls, received, _calls - received,
            discarded, malformed, _undelivered, requests, requests == 0 ? 0 : received / requests,
            received == 0 ? 0 : bytes / received, valid ? "VALID" : "INVALID", sample);
        File.AppendAllText(Environment.GetEnvironmentVariable("BENCH_DELIVERY_FILE")
            ?? Path.Combine(Path.GetTempPath(), "ketpsi-otlp-delivery.csv"), line + Environment.NewLine);
        Console.WriteLine("// DELIVERY " + line);
        _arm.Dispose();
    }

    // ---- Plain: no values. Both sides make the same MEL call: an interpolated string without holes is a
    //      constant string, so it binds to MEL's LogInformation(string, params object[]), not to KetPsi's handler.

    [Benchmark]
    public void Microsoft_Plain()
    {
        _calls++; _plain++;
        _logger.LogInformation("Order processing started");
    }

    [Benchmark]
    public void KetPsi_Plain()
    {
        _calls++; _plain++;
        _logger.LogInformation($"Order processing started");
    }

    // ---- Structured: three named values (int, string, decimal). KetPsi's call is intercepted.

    [Benchmark]
    public void Microsoft_Structured()
    {
        _calls++; _structured++;
        _logger.LogInformation("Order {OrderId} for {Customer} total {Amount}", _orderId, _customer, _amount);
    }

    [Benchmark]
    public void KetPsi_Structured()
    {
        _calls++; _structured++;
        _logger.LogInformation($"Order {_orderId:@OrderId} for {_customer:@Customer} total {_amount:@Amount}");
    }
}

/// <summary>
/// End-to-end cost per record: the whole process's CPU time and allocations (caller, export thread and HTTP) divided
/// by the records delivered, at a steady paced rate both exporters sustain without dropping. This matters because
/// the SDK defers protobuf serialization to its export thread, which a caller-side timing does not see.
/// </summary>
public static class FairEndToEnd
{
    private static readonly int OrderId = 12345;
    private static readonly string Customer = "ACME Corp";
    private static readonly decimal Amount = 1500.75m;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    private static ulong ProcessCycles() { QueryProcessCycleTime(GetCurrentProcess(), out ulong c); return c; }
    private static ulong ThreadCycles() { QueryThreadCycleTime(GetCurrentThread(), out ulong c); return c; }

    // The cycle counters tick at the constant TSC rate: calibrate it against Stopwatch with a busy spin.
    private static double CyclesPerNs()
    {
        var watch = Stopwatch.StartNew();
        ulong start = ThreadCycles();
        while (watch.ElapsedMilliseconds < 500) { }
        return (ThreadCycles() - start) / (watch.Elapsed.TotalMilliseconds * 1_000_000);
    }

    private static double s_cyclesPerNs;

    public static void Run(string output)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("The end-to-end mode reads Windows' per-process and per-thread cycle counters, so it runs on Windows only.");
            return;
        }

        s_cyclesPerNs = CyclesPerNs();
        Console.WriteLine($"TSC: {s_cyclesPerNs:F3} cycles/ns. Target: {(FairArm.UseCollector ? "OpenTelemetry Collector (localhost:14318)" : "local counting receiver")}");
        Console.WriteLine($"{"Exporter",-10} {"Case",-11} {"Fmt",-5} {"Burst",5} {"Records",9} {"Received",9} {"ExpDropped",10} {"CPU ns/rec",10} {"caller",7} {"other",7} {"Alloc B/rec",11} {"Gen0/1/2",10} {"Rate/s",7} Result");
        string only = Environment.GetEnvironmentVariable("BENCH_ONLY") ?? ""; // e.g. "Structured" or "KetPsi Structured False"
        foreach (bool fmt in new[] { false, true })
            foreach (string kind in new[] { "Plain", "Structured" })
                foreach (string exporter in new[] { "Microsoft", "KetPsi" })
                {
                    if (only.Length > 0 && only.Split(' ').Any(word => word != exporter && word != kind && word != fmt.ToString())) continue;
                    using var arm = exporter == "Microsoft" ? FairArm.Microsoft(fmt) : FairArm.KetPsi(fmt);
                    var log = kind == "Plain" ? Plain(arm.Logger, exporter) : Structured(arm.Logger, exporter);
                    Measure(arm, log, kind, fmt, output);
                }
    }

    private static Action Plain(ILogger logger, string exporter) => exporter == "Microsoft"
        ? () => logger.LogInformation("Order processing started")
        : () => logger.LogInformation($"Order processing started");

    private static Action Structured(ILogger logger, string exporter) => exporter == "Microsoft"
        ? () => logger.LogInformation("Order {OrderId} for {Customer} total {Amount}", OrderId, Customer, Amount)
        : () => logger.LogInformation($"Order {OrderId:@OrderId} for {Customer:@Customer} total {Amount:@Amount}");

    private static void Measure(FairArm arm, Action log, string kind, bool fmt, string output)
    {
        int Burst = int.TryParse(Environment.GetEnvironmentVariable("BENCH_BURST"), out int b0) ? b0 : FairOtlpComparison.Burst;
        int WarmupBursts = 100 * FairOtlpComparison.Burst / Burst;
        int Bursts = (FairArm.UseCollector ? 2_000 : 1_000) * FairOtlpComparison.Burst / Burst / (FairArm.UseCollector && Burst < FairOtlpComparison.Burst ? 4 : 1);
        long sent = 0;

        for (int b = 0; b < WarmupBursts; b++)
        {
            for (int i = 0; i < Burst; i++) log();
            sent += Burst;
            if (FairArm.UseCollector) arm.WaitExported(); else arm.Drain(sent, TimeSpan.FromSeconds(30));
        }

        if (!arm.Drain(sent, TimeSpan.FromSeconds(60))) Console.WriteLine($"  warmup not fully delivered: {arm.Received()} of {sent}");
        GC.Collect();
        GC.WaitForPendingFinalizers();
        ulong cycles0 = ProcessCycles(), caller0 = ThreadCycles();
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        long alloc0 = GC.GetTotalAllocatedBytes(precise: true);
        long received0 = arm.Received();
        var wall = Stopwatch.StartNew();

        // Paced: one burst, then 4 ms idle (no CPU, no allocation), about 200k records/s.
        for (int b = 0; b < Bursts; b++)
        {
            for (int i = 0; i < Burst; i++) log();
            sent += Burst;
            Thread.Sleep(4);
        }
        // Make the exporter finish its work (inside the measurement), then stop counting before polling delivery.
        arm.WaitExported();
        wall.Stop();
        ulong callerCycles = ThreadCycles() - caller0;
        ulong cycles = ProcessCycles() - cycles0;
        long alloc = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
        string gcs = $"{GC.CollectionCount(0) - gen0}/{GC.CollectionCount(1) - gen1}/{GC.CollectionCount(2) - gen2}";
        bool drained = arm.Drain(sent, TimeSpan.FromSeconds(60));
        double cpuNs = cycles / s_cyclesPerNs, callerNs = callerCycles / s_cyclesPerNs;
        long measured = (long)Bursts * Burst;
        long received = arm.Received() - received0;
        bool valid = drained && received == measured && arm.Received() == sent && (!FairArm.UseCollector || arm.CollectorRefused() == 0);

        long exporterDropped = arm.ExporterDropped();
        string drops = arm.Name == "KetPsi" && exporterDropped >= 0 ? $"{exporterDropped / 1_000_000}r/{exporterDropped % 1_000_000}b" : exporterDropped.ToString();
        string line = $"{arm.Name,-10} {kind,-11} {fmt,-5} {Burst,5} {measured,9} {received,9} {drops,10} {cpuNs / measured,10:F0} {callerNs / measured,7:F0} {(cpuNs - callerNs) / measured,7:F0} {(double)alloc / measured,11:F1} {gcs,10} {measured / wall.Elapsed.TotalSeconds,7:F0} {(valid ? "VALID" : "INVALID")}";
        Console.WriteLine(line);
        File.AppendAllText(output, line + Environment.NewLine);
    }
}
