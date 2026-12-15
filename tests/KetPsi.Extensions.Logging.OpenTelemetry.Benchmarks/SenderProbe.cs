using System;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Threading.Tasks;

using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

/// <summary>
/// Checks the link to a collector, independently of either exporter. <c>probe</c> sends the same valid ~64 KB OTLP
/// request sequentially with several HttpClient variants and reports requests/s and new TCP connections; <c>sizes</c>
/// reports latency by request size. On Docker Desktop for Windows, requests of about 7.5-65 KB stalled ~44 ms each
/// (a delayed-ACK stall) while smaller and larger ones took under 1 ms: run this before trusting delivery numbers.
/// </summary>
public static class SenderProbe
{
    public static async Task SizesAsync(string endpoint, int requests)
    {
        Console.WriteLine("Default HttpClient, ByteArrayContent, body read; request size vs latency:");
        using var http = new HttpClient();
        foreach (int records in new[] { 1, 20, 60, 100, 200, 250, 300, 350, 400, 450, 500, 520, 600, 1000 })
        {
            byte[] body = BuildRequest(records, new string('x', 120));
            var c0 = new ByteArrayContent(body); c0.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
            using (var warm = await http.PostAsync(endpoint, c0)) await warm.Content.ReadAsByteArrayAsync();
            var lat = new double[requests];
            for (int i = 0; i < requests; i++)
            {
                var c = new ByteArrayContent(body); c.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                long t = Stopwatch.GetTimestamp();
                using var r = await http.PostAsync(endpoint, c);
                await r.Content.ReadAsByteArrayAsync();
                lat[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            }
            Array.Sort(lat);
            Console.WriteLine($"    {body.Length,8:N0} bytes   p50 {lat[requests / 2],6:F2} ms   p95 {lat[requests * 95 / 100],6:F2} ms");
        }
    }

    public static async Task RunAsync(string endpoint, int requests)
    {
        byte[] body = BuildRequest(records: 400, bodyText: new string('x', 120));
        Console.WriteLine($"Endpoint {endpoint}, {requests} sequential requests of {body.Length:N0} bytes each.");

        await Variant("A KetPsi 3.0.2 (handler as shipped, PooledArrayHttpContent, body not read)", endpoint, requests,
            () => new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2), EnableMultipleHttp2Connections = true }, true),
            () => new PooledArrayHttpContent(body, body.Length), readBody: false);
        await Variant("B same, response body read", endpoint, requests,
            () => new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2), EnableMultipleHttp2Connections = true }, true),
            () => new PooledArrayHttpContent(body, body.Length), readBody: true);
        await Variant("C ByteArrayContent, body not read", endpoint, requests,
            () => new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2), EnableMultipleHttp2Connections = true }, true),
            () => { var c = new ByteArrayContent(body); c.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf"); return c; }, readBody: false);
        await Variant("D default HttpClient, ByteArrayContent, body read (SDK-like)", endpoint, requests,
            () => new HttpClient(),
            () => { var c = new ByteArrayContent(body); c.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf"); return c; }, readBody: true);
    }

    private static async Task Variant(string name, string endpoint, int requests, Func<HttpClient> client, Func<HttpContent> content, bool readBody)
    {
        using var http = client();
        int port = new Uri(endpoint).Port;
        // warm one connection
        using (var warm = await http.PostAsync(endpoint, content())) await warm.Content.ReadAsByteArrayAsync();
        int before = OpenedConnections(port);
        var latencies = new double[requests];
        int failures = 0;
        var total = Stopwatch.StartNew();
        for (int i = 0; i < requests; i++)
        {
            long start = Stopwatch.GetTimestamp();
            using var response = await http.PostAsync(endpoint, content());
            if (readBody) await response.Content.ReadAsByteArrayAsync();
            if (!response.IsSuccessStatusCode) failures++;
            latencies[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        total.Stop();
        int opened = OpenedConnections(port) - before;
        Array.Sort(latencies);
        Console.WriteLine($"{name}\n    {requests / total.Elapsed.TotalSeconds,7:F0} req/s   p50 {latencies[requests / 2],6:F2} ms   p95 {latencies[requests * 95 / 100],6:F2} ms   max {latencies[^1],7:F2} ms   new connections ~{opened}   failures {failures}");
    }

    // Client-side TCP connections to the port in any state (TIME_WAIT included): growth means connections are not reused.
    private static int OpenedConnections(int port)
        => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Count(c => c.RemoteEndPoint.Port == port);

    // ExportLogsServiceRequest { resource_logs { scope_logs { log_records * N { body { string_value } } } } }
    private static byte[] BuildRequest(int records, string bodyText)
    {
        byte[] text = System.Text.Encoding.UTF8.GetBytes(bodyText);
        byte[] anyValue = Len(1, text);                 // AnyValue.string_value
        byte[] record = Len(5, anyValue);               // LogRecord.body
        byte[] scopeLogs = Enumerable.Range(0, records).SelectMany(_ => Len(2, record)).ToArray(); // ScopeLogs.log_records
        byte[] resourceLogs = Len(2, scopeLogs);        // ResourceLogs.scope_logs
        return Len(1, resourceLogs);                    // ExportLogsServiceRequest.resource_logs
    }

    private static byte[] Len(int field, byte[] payload)
    {
        var bytes = new System.Collections.Generic.List<byte>();
        Varint(bytes, (ulong)(field << 3 | 2));
        Varint(bytes, (ulong)payload.Length);
        bytes.AddRange(payload);
        return bytes.ToArray();
    }

    private static void Varint(System.Collections.Generic.List<byte> bytes, ulong value)
    {
        while (value >= 0x80) { bytes.Add((byte)(value | 0x80)); value >>= 7; }
        bytes.Add((byte)value);
    }
}
