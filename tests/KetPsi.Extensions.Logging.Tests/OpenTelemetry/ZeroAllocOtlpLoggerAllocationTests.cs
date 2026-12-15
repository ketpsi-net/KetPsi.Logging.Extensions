using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.Logging;

namespace OpenTelemetry;

[Collection(AllocationMeasurementCollection.Name)]
public class ZeroAllocOtlpLoggerAllocationTests
{
    private sealed class NoOpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    // Each iteration writes two records of roughly 230 bytes, so the measured run (~23 KB) fits in one
    // 64 KB batch buffer with a wide margin.
    private const int MeasuredIterations = 50;

    /// <summary>
    /// Measures the logging thread's allocations for <see cref="MeasuredIterations"/> iterations.
    /// </summary>
    /// <remarks>
    /// The warm-up JITs and fills every per-thread cache. The flush then starts the measured run on a fresh,
    /// empty batch buffer, so no buffer is retired or rented on this thread while measuring. Otherwise the
    /// result would depend on whether the HTTP worker had recycled earlier buffers in time, which made the
    /// test fail on slow CI runners although nothing allocated per log.
    /// </remarks>
    private static long AllocatedPerRun(OtlpBatcher batcher, Action log)
    {
        for (int i = 0; i < 2000; i++) log();
        batcher.Flush();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredIterations; i++) log();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Fact]
    public void InterceptedCalls_ThroughLoggerFactory_DoNotAllocatePerLog()
    {
        using var provider = new ZeroAllocOtlpLoggerProvider(
            new HttpClient(new NoOpHandler()) { BaseAddress = new Uri("http://localhost/v1/logs") }, 1024, []);
        using var factory = LoggerFactory.Create(b => b.AddProvider(provider));
        var logger = factory.CreateLogger("Alloc");

        int count = 5;
        var id = Guid.Parse("12345678-1234-1234-1234-123456789abc");
        decimal amount = 1.5m;
        string user = "u";

        long allocated;
        using (logger.StartScope($"Tenant {user:@Tenant}"))
        {
            allocated = AllocatedPerRun(provider.Batcher, () =>
            {
                logger.LogInformation($"{count:@Count} {id:@Id} {amount:@A} {user:@U}");
                logger.LogWarning(new EventId(3, "evt"), $"{id:@Masked:mask:4..8}");
            });
        }

        // 100 records: any per-log allocation (24 bytes at the smallest) would exceed this allowance.
        Assert.InRange(allocated, 0, 1024);
    }
}
