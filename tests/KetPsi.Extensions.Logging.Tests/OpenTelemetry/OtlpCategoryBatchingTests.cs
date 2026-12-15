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

/// <summary>Records from several logger categories share batches; each request groups them per category.</summary>
public class OtlpCategoryBatchingTests
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public readonly List<byte[]> Bodies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            lock (Bodies) Bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static (ZeroAllocOtlpLoggerProvider Provider, CapturingHandler Handler) Create()
    {
        var handler = new CapturingHandler();
        var provider = new ZeroAllocOtlpLoggerProvider(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost/v1/logs") }, 1024, [], includeFormattedMessage: true);
        return (provider, handler);
    }

    [Fact]
    public async Task InterleavedCategories_ShareOneRequest_GroupedPerCategory()
    {
        var (provider, handler) = Create();
        var a = provider.CreateLogger("Category.A");
        var b = provider.CreateLogger("Category.B");

        for (int i = 0; i < 50; i++) // 100 category switches, within one buffer's 128 segments
        {
            a.LogInformation($"a {i:@I}");
            b.LogInformation($"b {i:@I}");
        }
        await provider.DisposeAsync();

        byte[] body = Assert.Single(handler.Bodies);
        var scopes = OtlpTestDecoder.Decode(body).AllScopeLogs.ToList();

        Assert.Equal(["Category.A", "Category.B"], scopes.Select(s => s.ScopeName));
        Assert.Equal(Enumerable.Range(0, 50).Select(i => $"a {i}"), scopes[0].Records.Select(r => r.Body));
        Assert.Equal(Enumerable.Range(0, 50).Select(i => $"b {i}"), scopes[1].Records.Select(r => r.Body));
    }

    [Fact]
    public async Task Categories_AreGroupedInOrderOfFirstAppearance()
    {
        var (provider, handler) = Create();
        var a = provider.CreateLogger("A");
        var b = provider.CreateLogger("B");
        var c = provider.CreateLogger("C");

        a.LogInformation($"a1");
        b.LogInformation($"b1");
        a.LogInformation($"a2");
        c.LogInformation($"c1");
        b.LogInformation($"b2");
        await provider.DisposeAsync();

        var scopes = OtlpTestDecoder.Decode(Assert.Single(handler.Bodies)).AllScopeLogs.ToList();
        Assert.Equal(["A: a1,a2", "B: b1,b2", "C: c1"],
            scopes.Select(s => $"{s.ScopeName}: {string.Join(",", s.Records.Select(r => r.Body))}"));
    }

    [Fact]
    public async Task MoreCategorySwitchesThanSegmentSlots_SpillIntoAnotherBatch_WithoutLosingRecords()
    {
        var (provider, handler) = Create();
        var a = provider.CreateLogger("A");
        var b = provider.CreateLogger("B");

        int switches = BufferState.MaxSegments * 2 + 10;
        for (int i = 0; i < switches; i++)
        {
            if (i % 2 == 0) a.LogInformation($"r {i:@I}");
            else b.LogInformation($"r {i:@I}");
        }
        await provider.DisposeAsync();

        Assert.Equal(3, provider.Batcher.EnqueuedBatches); // 128 + 128 + 10 segments
        // Queued batches may share a request; either way there is one ScopeLogs per category in each request.
        var requests = handler.Bodies.Select(body => OtlpTestDecoder.Decode(body)).ToList();
        Assert.All(requests, r => Assert.True(r.AllScopeLogs.Count() <= 2));

        var bodies = requests.SelectMany(r => r.AllRecords).Select(r => r.Body).ToHashSet();
        Assert.Equal(switches, bodies.Count);
    }
}
