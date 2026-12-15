using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.Logging;

namespace OpenTelemetry;

/// <summary>
/// The sender is not capped at one 64 KB buffer per round trip: batches queued while a request is in flight go out
/// together in the next request (up to a size limit), and several requests can be in flight at once.
/// </summary>
public class OtlpRequestCoalescingTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public readonly List<byte[]> Bodies = [];
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan Delay = TimeSpan.Zero;
        public int InFlight, MaxInFlight, Started;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            int now = Interlocked.Increment(ref InFlight);
            int max;
            while (now > (max = Volatile.Read(ref MaxInFlight)) && Interlocked.CompareExchange(ref MaxInFlight, now, max) != max) { }
            Interlocked.Increment(ref Started);
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
                if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken);
                lock (Bodies) Bodies.Add(body);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            finally
            {
                Interlocked.Decrement(ref InFlight);
            }
        }
    }

    private static (ZeroAllocOtlpLoggerProvider Provider, Handler Handler) Create(int workers, int maxRequestBytes = OtlpBatcher.DefaultMaxRequestBytes)
    {
        var handler = new Handler();
        var batcher = new OtlpBatcher(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/v1/logs") },
            queueCapacity: 1024, resource: [], maxConcurrentExports: workers, maxRequestBytes: maxRequestBytes);
        return (new ZeroAllocOtlpLoggerProvider(batcher), handler);
    }

    private static string Payload(int i) => i.ToString("D6") + new string('p', 400);

    // One sequence number per test, across every LogBatches call, so write order can be checked.
    private int _next;

    /// <summary>Logs until at least <paramref name="batches"/> buffers have been handed to the export queue.</summary>
    private int LogBatches(ZeroAllocOtlpLoggerProvider provider, int batches, params ILogger[] loggers)
    {
        int written = 0;
        while (provider.Batcher.EnqueuedBatches < batches)
        {
            string payload = Payload(_next);
            loggers[written % loggers.Length].LogInformation($"record {payload:@P}");
            _next++;
            written++;
        }
        return written;
    }

    private static List<OtlpTestDecoder.Request> Decode(Handler handler)
    {
        lock (handler.Bodies) return handler.Bodies.Select(b => OtlpTestDecoder.Decode(b)).ToList();
    }

    [Fact]
    public async Task BatchesQueuedDuringARequest_AreSentTogether_InOneRequest()
    {
        var (provider, handler) = Create(workers: 1);
        var a = provider.CreateLogger("A");
        var b = provider.CreateLogger("B");

        // The first batch blocks the only worker; the next ones queue up behind it.
        int written = LogBatches(provider, 1, a, b);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref handler.Started) == 1, TimeSpan.FromSeconds(10)));
        written += LogBatches(provider, 9, a, b);
        handler.Release.SetResult();
        await provider.DisposeAsync();

        var requests = Decode(handler);
        Assert.Equal(provider.Batcher.EnqueuedBatches, provider.Batcher.ExportedBatches);
        Assert.True(requests.Count <= 3, $"{requests.Count} requests for {provider.Batcher.EnqueuedBatches} batches");

        // Every record arrives exactly once, and each request has one ScopeLogs per category.
        var bodies = requests.SelectMany(r => r.AllRecords).Select(r => r.Attribute("P")).ToList();
        Assert.Equal(written, bodies.Count);
        Assert.Equal(written, bodies.Distinct().Count());
        Assert.All(requests, r => Assert.Equal(r.AllScopeLogs.Count(), r.AllScopeLogs.Select(s => s.ScopeName).Distinct().Count()));
    }

    [Fact]
    public async Task CoalescedRequest_KeepsEachCategorysRecordsInWriteOrder()
    {
        var (provider, handler) = Create(workers: 1);
        var a = provider.CreateLogger("A");
        var b = provider.CreateLogger("B");
        var c = provider.CreateLogger("C");

        int written = LogBatches(provider, 1, a);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref handler.Started) == 1, TimeSpan.FromSeconds(10)));
        written += LogBatches(provider, 6, b, a, c);
        handler.Release.SetResult();
        await provider.DisposeAsync();

        var coalesced = Decode(handler).OrderByDescending(r => r.AllRecords.Count()).First();
        Assert.Equal(["A", "B", "C"], coalesced.AllScopeLogs.Select(s => s.ScopeName).Order().ToArray()); // one ScopeLogs each
        foreach (var scope in coalesced.AllScopeLogs)
        {
            var order = scope.Records.Select(r => int.Parse(r.Attribute("P")![..6])).ToList();
            Assert.Equal(order.OrderBy(x => x), order);
        }
    }

    [Fact]
    public async Task Backlog_IsSplitIntoRequestsNoLargerThanTheLimit_PlusOneBatch()
    {
        const int limit = 3 * 65536;
        var (provider, handler) = Create(workers: 1, maxRequestBytes: limit);
        var logger = provider.CreateLogger("A");

        int written = LogBatches(provider, 1, logger);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref handler.Started) == 1, TimeSpan.FromSeconds(10)));
        written += LogBatches(provider, 20, logger);
        handler.Release.SetResult();
        await provider.DisposeAsync();

        List<byte[]> bodies;
        lock (handler.Bodies) bodies = handler.Bodies.ToList();
        Assert.True(bodies.Count >= 5, $"{bodies.Count} requests");
        Assert.All(bodies, body => Assert.True(body.Length <= limit + 65536 + 1024, $"{body.Length} bytes"));
        Assert.Equal(written, Decode(handler).Sum(r => r.AllRecords.Count()));
    }

    [Fact]
    public async Task TwoWorkers_SendTwoRequestsAtOnce()
    {
        var (provider, handler) = Create(workers: 2, maxRequestBytes: 65536);
        var logger = provider.CreateLogger("A");

        int written = LogBatches(provider, 4, logger);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref handler.InFlight) == 2, TimeSpan.FromSeconds(10)),
            "The second worker never sent while the first request was in flight.");
        handler.Release.SetResult();
        await provider.DisposeAsync();

        Assert.Equal(2, handler.MaxInFlight);
        Assert.Equal(written, Decode(handler).Sum(r => r.AllRecords.Count()));
    }

    [Fact]
    public async Task SlowCollector_ABacklogNeedsFarFewerRoundTripsThanBatches()
    {
        var (provider, handler) = Create(workers: 1);
        handler.Delay = TimeSpan.FromMilliseconds(40); // a distant collector, or a proxy that delays ACKs
        handler.Release.SetResult();
        var logger = provider.CreateLogger("A");

        int written = LogBatches(provider, 60, logger);
        await provider.DisposeAsync();

        int requests;
        lock (handler.Bodies) requests = handler.Bodies.Count;
        Assert.Equal(0, provider.Batcher.DroppedBatches);
        Assert.True(requests * 4 <= provider.Batcher.EnqueuedBatches, $"{requests} requests for {provider.Batcher.EnqueuedBatches} batches");
        Assert.Equal(written, Decode(handler).Sum(r => r.AllRecords.Count()));
    }
}
