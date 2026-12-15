using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.Logging;

namespace OpenTelemetry;

/// <summary>
/// Export runs on dedicated threads that send synchronously over a real socket handler, and falls back to waiting
/// on SendAsync for handlers that cannot send synchronously.
/// </summary>
public class OtlpExportThreadTests
{
    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task RealSocketsHandler_DeliversRecords_OnTheSynchronousPath()
    {
        int port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();

        var bodies = new List<byte[]>();
        var serve = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch { return; }
                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body);
                lock (bodies) bodies.Add(body.ToArray());
                context.Response.StatusCode = 200;
                context.Response.Close();
            }
        });

        var batcher = new OtlpBatcher(new HttpClient(new SocketsHttpHandler()) { BaseAddress = new Uri($"http://localhost:{port}/v1/logs") }, 64, []);
        var provider = new ZeroAllocOtlpLoggerProvider(batcher);
        var logger = provider.CreateLogger("Sync");
        for (int i = 0; i < 500; i++) logger.LogInformation($"record {i:@I}");
        await provider.DisposeAsync();
        listener.Stop();

        Assert.True(batcher.SendsSynchronously);
        Assert.Equal(0, batcher.FailedBatches);
        List<byte[]> received;
        lock (bodies) received = bodies.ToList();
        Assert.Equal(500, received.Sum(b => OtlpTestDecoder.Decode(b).AllRecords.Count()));
    }

    private sealed class AsyncOnlyHandler : HttpMessageHandler
    {
        public int Records;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            Interlocked.Add(ref Records, OtlpTestDecoder.Decode(body).AllRecords.Count());
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task HandlerWithoutSynchronousSend_FallsBackToSendAsync()
    {
        var handler = new AsyncOnlyHandler();
        var batcher = new OtlpBatcher(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/v1/logs") }, 64, []);
        var provider = new ZeroAllocOtlpLoggerProvider(batcher);
        var logger = provider.CreateLogger("Fallback");
        for (int i = 0; i < 300; i++) logger.LogInformation($"record {i:@I}");
        await provider.DisposeAsync();

        Assert.False(batcher.SendsSynchronously);
        Assert.Equal(0, batcher.FailedBatches);
        Assert.Equal(300, handler.Records);
    }
}
