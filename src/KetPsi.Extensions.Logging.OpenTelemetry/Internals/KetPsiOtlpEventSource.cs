using System.Diagnostics.Tracing;

namespace KetPsi.Extensions.Logging.OpenTelemetry.Internals;

/// <summary>
/// Self-diagnostics of the OTLP exporter. The exporter cannot report its own failures through <c>ILogger</c>
/// (that would log into itself), so, like the OpenTelemetry SDK, it writes them to an <see cref="EventSource"/>.
/// Collect them with <c>dotnet-trace collect --providers KetPsi-Extensions-Logging-OpenTelemetry</c>,
/// <c>dotnet-counters</c>-style tools or an in-process <see cref="EventListener"/>.
/// </summary>
[EventSource(Name = SourceName)]
internal sealed class KetPsiOtlpEventSource : EventSource
{
    public const string SourceName = "KetPsi-Extensions-Logging-OpenTelemetry";

    public static readonly KetPsiOtlpEventSource Log = new();

    private KetPsiOtlpEventSource()
    {
    }

    /// <summary>A batch was not delivered. <paramref name="statusCode"/> is 0 when no HTTP response was received.</summary>
    [Event(1, Level = EventLevel.Error, Message = "OTLP export failed after {2} attempt(s): HTTP {1}. {0}")]
    public void ExportFailed(string reason, int statusCode, int attempts)
    {
        // (string, int, int) has a typed WriteEvent overload, so this does not box or need reflection.
        if (IsEnabled()) WriteEvent(1, reason, statusCode, attempts);
    }

    /// <summary>A send failed with a retryable outcome and will be retried after a delay.</summary>
    [Event(2, Level = EventLevel.Warning, Message = "OTLP export attempt {1} failed (HTTP {0}); retrying in {2} ms.")]
    public void ExportRetrying(int statusCode, int attempt, int delayMilliseconds)
    {
        if (IsEnabled()) WriteEvent(2, statusCode, attempt, delayMilliseconds);
    }

    /// <summary>The export queue was full, so a batch was dropped before it was sent.</summary>
    [Event(3, Level = EventLevel.Warning, Message = "OTLP export queue is full; a batch was dropped.")]
    public void BatchDropped()
    {
        if (IsEnabled()) WriteEvent(3);
    }

    /// <summary>
    /// A record could not be encoded after its space in the batch was reserved (a value threw, or rendered
    /// differently on the second pass). The record is left out; the rest of the batch is still sent.
    /// </summary>
    [Event(4, Level = EventLevel.Error, Message = "An OTLP log record from '{0}' was discarded: {1}")]
    public void RecordDiscarded(string category, string reason)
    {
        if (IsEnabled()) WriteEvent(4, category, reason);
    }
}
