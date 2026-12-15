// Native AOT smoke test: logs through both sinks, receives the OTLP request on an in-process listener and checks it.
// Exit code 0 when every expected value arrived, 1 otherwise.
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization;

using KetPsi.Extensions.Logging.Console;
using KetPsi.Extensions.Logging.OpenTelemetry;

using Microsoft.Extensions.Logging;

const string Card = "4111111111111111";
string url = $"http://127.0.0.1:{FreePort()}/v1/logs/";
using var listener = new HttpListener();
listener.Prefixes.Add(url);
listener.Start();

var requests = new List<byte[]>();
_ = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        HttpListenerContext context;
        try { context = await listener.GetContextAsync(); }
        catch { return; }

        using var body = new MemoryStream();
        await context.Request.InputStream.CopyToAsync(body);
        lock (requests) requests.Add(body.ToArray());
        context.Response.StatusCode = 200;
        context.Response.Close();
    }
});

using (var factory = LoggerFactory.Create(builder => builder
    .SetMinimumLevel(LogLevel.Information)
    .AddZeroAllocConsole(console => console.UseSerializationContext(SmokeJson.Default))
    .AddZeroAllocOtlp(otlp => otlp.UseEndpoint(url.TrimEnd('/')))))
{
    var logger = factory.CreateLogger("AotSmoke");
    int orderId = 42;
    decimal amount = 12.5m;
    string card = Card;
    var order = new Order(7, "book");

    using (logger.StartScope($"Request {orderId:@RequestId}"))
    {
        logger.LogInformation($"Order {orderId:@OrderId} amount {amount:@Amount:F2} card {card:@Card:mask:4} payload {order:@Order:json}");
        try
        {
            throw new InvalidOperationException("smoke failure");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, $"Failed order {orderId:@OrderId}");
        }
    }

    logger.LogInformation("Plain MEL call {Value}", 5);
}

// Wait for the exporter's final request.
string payload = "";
for (int i = 0; i < 100; i++)
{
    lock (requests) payload = string.Concat(requests.Select(r => Encoding.UTF8.GetString(r)));
    if (payload.Contains("Plain MEL call 5")) break;
    await Task.Delay(100);
}

string[] expected =
[
    "Order 42 amount 12.50 card",
    "{\"Id\":7,\"Name\":\"book\"}",
    "RequestId", // the structured scope, exported as attributes
    "smoke failure",
    "InvalidOperationException",
    "Plain MEL call 5",
];

var missing = expected.Where(e => !payload.Contains(e)).ToList();
if (payload.Contains(Card)) missing.Add("(the card number was not masked)");

if (missing.Count > 0)
{
    Console.Error.WriteLine("AOT smoke test FAILED. Missing from the OTLP request: " + string.Join(", ", missing));
    return 1;
}

Console.WriteLine("AOT smoke test passed.");
return 0;

static int FreePort()
{
    var probe = new TcpListener(IPAddress.Loopback, 0);
    probe.Start();
    int port = ((IPEndPoint)probe.LocalEndpoint).Port;
    probe.Stop();
    return port;
}

internal sealed record Order(int Id, string Name);

[JsonSerializable(typeof(Order))]
internal sealed partial class SmokeJson : JsonSerializerContext;
