using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using KetPsi.Extensions.Logging.Abstractions;
using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.Logging;

namespace OpenTelemetry;

/// <summary>
/// A record is encoded in two passes (size, then write). Values must be evaluated once so both passes agree, and a
/// record that still fails to encode must not corrupt its batch or throw into the application.
/// </summary>
public class OtlpRecordIntegrityTests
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
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost/v1/logs") }, 16, [], includeFormattedMessage: true);
        provider.SetScopeProvider(new LoggerExternalScopeProvider());
        return (provider, handler);
    }

    private static async Task<List<OtlpTestDecoder.ScopeLogs>> Flush(ZeroAllocOtlpLoggerProvider provider, CapturingHandler handler)
    {
        await provider.DisposeAsync();
        return handler.Bodies.SelectMany(b => OtlpTestDecoder.Decode(b).AllScopeLogs).ToList();
    }

    /// <summary>Renders a longer string on every call, like a value with a counter or a timestamp in ToString.</summary>
    private sealed class Growing
    {
        public int Calls;
        public override string ToString() => new('x', ++Calls);
    }

    private sealed class GrowingMessageException : Exception
    {
        private int _calls;
        public override string Message => new('m', ++_calls);
    }

    [Fact]
    public async Task PlainMelValues_AreEvaluatedOncePerPass_AndTheRecordStaysValid()
    {
        var (provider, handler) = Create();
        var value = new Growing();

        provider.CreateLogger("Integrity").LogInformation("value {Value}", value);
        var scopes = await Flush(provider, handler);

        var record = Assert.Single(scopes.SelectMany(s => s.Records));
        string? attribute = record.Attribute("Value");
        Assert.NotNull(attribute);
        Assert.Matches("^x+$", attribute);
        Assert.Equal(2, value.Calls); // once for the attributes, once by MEL's formatter for the body
        Assert.Equal(0, provider.Batcher.DiscardedRecords);
    }

    [Fact]
    public async Task ScopeValues_AreEvaluatedOnce()
    {
        var (provider, handler) = Create();
        var logger = provider.CreateLogger("Integrity");
        var plain = new Growing();
        var structured = new Growing();

        using (logger.BeginScope(plain))
        using (logger.BeginScope("request {Request}", structured))
        {
            int id = 1;
            logger.LogInformation($"structured {id:@Id}");
            logger.LogInformation("plain {Id}", id);
        }
        var scopes = await Flush(provider, handler);

        var records = scopes.SelectMany(s => s.Records).ToList();
        Assert.Equal(2, records.Count);
        Assert.Equal(["x", "xx"], records.Select(r => r.Attribute("scope")));
        Assert.Equal(["x", "xx"], records.Select(r => r.Attribute("Request")));
        Assert.Equal(2, plain.Calls);
        Assert.Equal(2, structured.Calls);
    }

    [Fact]
    public async Task ExceptionMessage_IsReadOnce()
    {
        var (provider, handler) = Create();
        var logger = provider.CreateLogger("Integrity");
        int id = 1;

        logger.LogError(new GrowingMessageException(), $"structured {id:@Id}");
        logger.LogError(new GrowingMessageException(), "plain {Id}", id);
        var scopes = await Flush(provider, handler);

        var records = scopes.SelectMany(s => s.Records).ToList();
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.Matches("^m+$", r.Attribute("exception.message")!));
        Assert.Equal(0, provider.Batcher.DiscardedRecords);
    }

    /// <summary>
    /// A state whose parameters change between the size pass and the write pass: the write pass then disagrees with
    /// the reserved size, which is what a buggy formatter or a throwing value would cause.
    /// </summary>
    private sealed class InconsistentState(int extraParametersOnWrite) : IStructuredLogState, IDeferredUtf8Formatter
    {
        private int _calls;

        public ReadOnlySpan<char> OriginalFormat => "inconsistent";
        public ReadOnlySpan<byte> OriginalFormatUtf8 => "inconsistent"u8;
        public int ParameterCount => 1;

        public void WriteParameters<TWriter>(ref TWriter writer) where TWriter : struct, ILogParameterWriter
        {
            bool writePass = ++_calls > 1;
            if (writePass && extraParametersOnWrite < 0) return; // the write pass skips the parameter
            writer.Write(new LogParameter<int>("Id", 1));
            if (writePass)
                for (int i = 0; i < extraParametersOnWrite; i++)
                    writer.Write(new LogParameter<int>("Extra", i));
        }

        public void FormatTo(IPositionedBufferWriter writer, int[] valueRanges)
        {
            FormatTo((IBufferWriter<byte>)writer);
            valueRanges[0] = -1;
            valueRanges[1] = 0;
        }

        public void FormatTo(IBufferWriter<byte> writer)
        {
            var span = writer.GetSpan(12);
            Encoding.UTF8.GetBytes("inconsistent", span);
            writer.Advance(12);
        }
    }

    [Theory]
    [InlineData(1)]  // the write pass overruns the reserved slot (the writer throws)
    [InlineData(-1)] // the write pass stops short of it (stale bytes would remain)
    public async Task RecordThatDoesNotMatchItsSize_IsDiscarded_AndTheBatchStaysValid(int extraParametersOnWrite)
    {
        using var listener = new DiscardListener();
        var (provider, handler) = Create();
        var logger = (ZeroAllocOtlpLogger)provider.CreateLogger("Integrity");
        int before = 1, after = 2;

        logger.LogInformation($"before {before:@N}");
        var state = new InconsistentState(extraParametersOnWrite);
        logger.ProcessStructured(LogLevel.Information, default, ref state, null); // must not throw
        logger.LogInformation($"after {after:@N}");
        var scopes = await Flush(provider, handler);

        var scope = Assert.Single(scopes);
        Assert.Equal(["before 1", "after 2"], scope.Records.Select(r => r.Body));
        Assert.Equal(1, scope.DiscardedRecords);
        Assert.Equal(1, provider.Batcher.DiscardedRecords);
        Assert.Contains(listener.Categories, c => c == "Integrity");
    }

    private sealed class DiscardListener : System.Diagnostics.Tracing.EventListener
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Categories = new();

        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == KetPsiOtlpEventSource.SourceName)
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Error);
        }

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            if (e.EventName == "RecordDiscarded") Categories.Enqueue((string)e.Payload![0]!);
        }
    }
}
