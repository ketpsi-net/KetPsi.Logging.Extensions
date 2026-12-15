using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using KetPsi.Extensions.Logging.Abstractions;
using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.Logging;

using OpenTelemetry;

namespace Abstractions;

/// <summary>A value that cannot be serialized is logged as a placeholder; the log call never throws.</summary>
public class JsonLogValueFailureTests
{
    public sealed class ThrowingGetter
    {
        public int Id => 7;
        public string Secret => throw new InvalidOperationException("getter failed");
    }

    public sealed class Node
    {
        public string Name { get; set; } = "loop";
        public Node? Next { get; set; }
    }

    private static Node Cycle()
    {
        var node = new Node();
        node.Next = node;
        return node;
    }

    [Fact]
    public void ThrowingGetter_WritesAPlaceholder()
    {
        string json = TestHelpers.FormatToString(new JsonLogValue<ThrowingGetter>(new ThrowingGetter()));

        Assert.Equal("\"<json error: InvalidOperationException: getter failed>\"", json);
        Assert.Equal(JsonValueKind.String, JsonDocument.Parse(json).RootElement.ValueKind);
    }

    [Fact]
    public void ReferenceCycle_WritesAPlaceholder()
    {
        var value = new JsonLogValue<Node>(Cycle());

        string json = TestHelpers.FormatToString(value);

        Assert.StartsWith("\"<json error: JsonException:", json);
        Assert.Equal(JsonValueKind.String, JsonDocument.Parse(json).RootElement.ValueKind);
        Assert.StartsWith("\"<json error: JsonException:", value.ToString()); // ToString returns the JSON text
    }

    [Fact]
    public void Placeholder_IsRenderedOncePerLog_ForTheBodyAndTheAttributes()
    {
        var value = new JsonLogValue<ThrowingGetter>(new ThrowingGetter());

        string first = TestHelpers.FormatToString(value);
        Span<char> chars = stackalloc char[256];
        Assert.True(value.TryFormat(chars, out int written, default, null));

        Assert.Equal(first, chars[..written].ToString());
    }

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

    [Fact]
    public async Task LogCalls_WithUnserializableValues_DoNotThrow_AndStillExport()
    {
        var handler = new CapturingHandler();
        var provider = new ZeroAllocOtlpLoggerProvider(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost/v1/logs") }, 16, [], includeFormattedMessage: true);
        var logger = provider.CreateLogger("Json");
        var broken = new ThrowingGetter();
        var loop = Cycle();

        logger.LogInformation($"broken {broken:@Broken:json}");
        logger.LogInformation($"loop {loop:@Loop:json:indexed}");
        await provider.DisposeAsync();

        var records = handler.Bodies.SelectMany(b => OtlpTestDecoder.Decode(b).AllScopeLogs).SelectMany(s => s.Records).ToList();
        Assert.Equal(2, records.Count);
        Assert.Contains("<json error: InvalidOperationException: getter failed>", records[0].Body);
        Assert.Contains("<json error: JsonException:", records[1].Body);
    }
}
