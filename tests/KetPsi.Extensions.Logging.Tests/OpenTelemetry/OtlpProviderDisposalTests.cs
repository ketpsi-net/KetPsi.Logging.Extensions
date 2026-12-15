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

/// <summary>Disposing the provider, synchronously or not, sends what was logged before it returns.</summary>
public class OtlpProviderDisposalTests
{
    /// <summary>A collector that takes a moment to answer, like a real one.</summary>
    private sealed class SlowCapturingHandler : HttpMessageHandler
    {
        public readonly List<byte[]> Bodies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(100, cancellationToken);
            byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            lock (Bodies) Bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static (ZeroAllocOtlpLoggerProvider Provider, SlowCapturingHandler Handler) Create()
    {
        var handler = new SlowCapturingHandler();
        var provider = new ZeroAllocOtlpLoggerProvider(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost/v1/logs") }, 16, [], includeFormattedMessage: true);
        return (provider, handler);
    }

    private static List<string?> Bodies(SlowCapturingHandler handler)
    {
        lock (handler.Bodies)
            return handler.Bodies.SelectMany(b => OtlpTestDecoder.Decode(b).AllScopeLogs).SelectMany(s => s.Records).Select(r => r.Body).ToList();
    }

    [Fact]
    public void SynchronousDispose_ThroughALoggerFactory_SendsTheLastRecords()
    {
        var (provider, handler) = Create();
        using (var factory = new LoggerFactory())
        {
            factory.AddProvider(provider); // owned: the factory disposes it
            int id = 7;
            factory.CreateLogger("ShortLivedTool").LogInformation($"last words {id:@Id}");
        }

        Assert.Equal(["last words 7"], Bodies(handler));
    }

    [Fact]
    public async Task Dispose_IsIdempotent_AcrossBothForms()
    {
        var (provider, handler) = Create();
        int id = 1;
        provider.CreateLogger("Twice").LogInformation($"once {id:@Id}");

        provider.Dispose();
        provider.Dispose();
        await provider.DisposeAsync();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => provider.DisposeAsync().AsTask()));

        Assert.Equal(["once 1"], Bodies(handler));
    }

    [Fact]
    public void Dispose_UnderASingleThreadedSynchronizationContext_DoesNotDeadlock()
    {
        var (provider, handler) = Create();
        int id = 2;
        provider.CreateLogger("Ui").LogInformation($"ui {id:@Id}");

        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new BlockingContext());
            var dispose = Task.Run(() =>
            {
                SynchronizationContext.SetSynchronizationContext(new BlockingContext());
                provider.Dispose();
            });
#pragma warning disable xUnit1031 // a bounded synchronous wait is how this test detects a deadlock
            Assert.True(dispose.Wait(TimeSpan.FromSeconds(10)), "Dispose deadlocked.");
#pragma warning restore xUnit1031
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.Equal(["ui 2"], Bodies(handler));
    }

    /// <summary>A context that never runs posted continuations, so any await that captured it would hang.</summary>
    private sealed class BlockingContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }
}
