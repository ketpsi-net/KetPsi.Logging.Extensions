using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.Logging;

namespace OpenTelemetry;

/// <summary>The exporter checks responses, retries what the OTLP spec calls retryable, and reports failures.</summary>
public class OtlpExportFailureTests
{
    /// <summary>Answers each request with the next scripted outcome: an HTTP status code, or an exception to throw.</summary>
    private sealed class ScriptedHandler(params object[] outcomes) : HttpMessageHandler
    {
        private readonly Queue<object> _outcomes = new(outcomes);
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            object outcome;
            lock (_outcomes) outcome = _outcomes.Count > 1 ? _outcomes.Dequeue() : _outcomes.Peek();

            if (outcome is Exception ex) throw ex;
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)(int)outcome));
        }
    }

    private static async Task<(OtlpBatcher Batcher, ScriptedHandler Handler)> ExportOneRecord(params object[] outcomes)
    {
        var handler = new ScriptedHandler(outcomes);
        var provider = new ZeroAllocOtlpLoggerProvider(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost/v1/logs") }, 16, [], includeFormattedMessage: true);
        provider.Batcher.RetryBaseDelay = TimeSpan.FromMilliseconds(1);

        int id = 1;
        provider.CreateLogger("Export").LogInformation($"record {id:@Id}");
        await provider.DisposeAsync(); // flushes and drains, retries included

        return (provider.Batcher, handler);
    }

    [Fact]
    public async Task AcceptedBatch_CountsAsExported()
    {
        var (batcher, handler) = await ExportOneRecord(200);

        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, batcher.EnqueuedBatches);
        Assert.Equal(1, batcher.ExportedBatches);
        Assert.Equal(0, batcher.FailedBatches);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(413)]
    [InlineData(500)]
    public async Task NonRetryableStatus_IsNotRetried_AndCountsAsFailed(int status)
    {
        var (batcher, handler) = await ExportOneRecord(status);

        Assert.Equal(1, handler.Calls);
        Assert.Equal(0, batcher.ExportedBatches);
        Assert.Equal(1, batcher.FailedBatches);
    }

    [Fact]
    public async Task RetryableStatuses_AreRetried_UntilAccepted()
    {
        var (batcher, handler) = await ExportOneRecord(503, 429, 502, 200);

        Assert.Equal(4, handler.Calls);
        Assert.Equal(1, batcher.ExportedBatches);
        Assert.Equal(0, batcher.FailedBatches);
    }

    [Fact]
    public async Task TransportErrors_AreRetried()
    {
        var (batcher, handler) = await ExportOneRecord(
            new HttpRequestException("connection refused"), new HttpRequestException("connection reset"), 200);

        Assert.Equal(3, handler.Calls);
        Assert.Equal(1, batcher.ExportedBatches);
    }

    [Fact]
    public async Task Retries_AreBounded()
    {
        var (batcher, handler) = await ExportOneRecord(503);

        Assert.Equal(4, handler.Calls);
        Assert.Equal(0, batcher.ExportedBatches);
        Assert.Equal(1, batcher.FailedBatches);
    }

    private sealed class FailureListener : EventListener
    {
        public readonly ConcurrentQueue<EventWrittenEventArgs> Events = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == KetPsiOtlpEventSource.SourceName) EnableEvents(source, EventLevel.Warning);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e) => Events.Enqueue(e);
    }

    [Fact]
    public async Task Failures_AreReportedThroughTheEventSource()
    {
        using var listener = new FailureListener();

        await ExportOneRecord(503, 418); // one retry, then a final failure (418 is unique to this test)

        var failed = listener.Events.Where(e => e.EventName == "ExportFailed" && (int)e.Payload![1]! == 418).ToList();
        var single = Assert.Single(failed);
        Assert.Equal(2, (int)single.Payload![2]!); // attempts
        Assert.Contains(listener.Events, e => e.EventName == "ExportRetrying" && (int)e.Payload![0]! == 503);
    }
}
