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
/// Exactly one thread must own a retired buffer and dispatch it, once per lifetime, even when the buffer is recycled
/// and reused immediately (export queue full).
/// </summary>
public class OtlpBufferLifecycleTests
{
    [Fact]
    public void RetireWithoutWriters_MakesTheRetiringThreadTheOwner()
    {
        var state = new BufferState(64);

        Assert.True(state.Retire());
        Assert.True(state.IsRetired);
    }

    [Fact]
    public void RetireWithWriters_MakesTheLastWriterTheOwner()
    {
        var state = new BufferState(64);
        state.AddWriter();
        state.AddWriter();

        Assert.False(state.Retire());
        Assert.False(state.RemoveWriter());
        Assert.True(state.RemoveWriter());
        Assert.Equal(0, state.PendingWriters);
    }

    [Fact]
    public void WritersOfAnActiveBuffer_NeverOwnIt()
    {
        var state = new BufferState(64);
        state.AddWriter();

        Assert.False(state.RemoveWriter());
        Assert.False(state.IsRetired);
    }

    [Fact]
    public void Reset_StartsANewLifetime()
    {
        var state = new BufferState(64);
        state.AddWriter();
        state.Retire();
        Assert.True(state.RemoveWriter());

        state.Reset();

        Assert.False(state.IsRetired);
        Assert.Equal(0, state.PendingWriters);
        state.AddWriter();
        Assert.False(state.RemoveWriter()); // a writer of the new lifetime does not own the (active) buffer
    }

    [Fact]
    public void RetireRacingTheLastCommit_HasExactlyOneOwner()
    {
        var state = new BufferState(64);
        for (int i = 0; i < 20_000; i++)
        {
            state.Reset();
            state.AddWriter();

            int owners = 0;
            using var start = new Barrier(2);
            var commit = Task.Run(() => { start.SignalAndWait(); if (state.RemoveWriter()) Interlocked.Increment(ref owners); });
            start.SignalAndWait();
            if (state.Retire()) Interlocked.Increment(ref owners);
#pragma warning disable xUnit1031 // a synchronous wait is the point: both sides must have finished
            commit.Wait();
#pragma warning restore xUnit1031

            Assert.Equal(1, owners);
        }
    }

    private sealed class SlowCapturingHandler : HttpMessageHandler
    {
        public readonly List<byte[]> Bodies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            lock (Bodies) Bodies.Add(body);
            await Task.Delay(1, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task ConcurrentWriters_WithAFullQueue_NeverSendACorruptOrDuplicatedRecord()
    {
        // Queue capacity 1 and a slow collector: most batches are dropped and their buffers are rented again at
        // once, which is when a stale owner could dispatch a buffer that is active again.
        var handler = new SlowCapturingHandler();
        var provider = new ZeroAllocOtlpLoggerProvider(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost/v1/logs") }, 1, [], includeFormattedMessage: true);
        var logger = provider.CreateLogger("Stress");
        string padding = new('p', 2000); // about 30 records fill a 64 KB buffer, so buffers retire often

        const int Threads = 8, PerThread = 3000;
        var writers = Enumerable.Range(0, Threads).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < PerThread; i++)
            {
                int id = t * PerThread + i;
                logger.LogInformation($"record {id:@Id} {padding:@Padding}");
            }
        })).ToArray();
        await Task.WhenAll(writers);
        await provider.DisposeAsync();

        // Every request decodes (the strict decoder rejects stale or overlapping bytes) and no record appears twice.
        var ids = handler.Bodies
            .SelectMany(b => OtlpTestDecoder.Decode(b).AllScopeLogs)
            .SelectMany(s => s.Records)
            .Select(r => r.Attribute("Id"))
            .ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.NotEmpty(ids);
    }
}
