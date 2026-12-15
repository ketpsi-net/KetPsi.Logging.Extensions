using Microsoft.Extensions.Logging;

namespace KetPsi.Extensions.Logging.OpenTelemetry.Internals;

// CRITICAL: This exact alias tells the .NET ILoggerFactory to read the 
// "Logging:OpenTelemetry:LogLevel" section from appsettings.json.
[ProviderAlias("OpenTelemetry")]
internal sealed class ZeroAllocOtlpLoggerProvider : ILoggerProvider, ISupportExternalScope, IAsyncDisposable
{
    private readonly OtlpBatcher _batcher;
    private IExternalScopeProvider? _scopeProvider;

    public OtlpBatcher Batcher => _batcher;

    public ZeroAllocOtlpLoggerProvider(HttpClient httpClient, int queueCapacity, byte[] resources, bool includeFormattedMessage = true)
        : this(new OtlpBatcher(httpClient, queueCapacity, resources), includeFormattedMessage)
    {
    }

    /// <summary>Uses a batcher built by the caller (tests: export concurrency and request size).</summary>
    internal ZeroAllocOtlpLoggerProvider(OtlpBatcher batcher, bool includeFormattedMessage = true)
    {
        _batcher = batcher;
        IncludeFormattedMessage = includeFormattedMessage;
    }

    /// <summary>Rendered message (true) or message template (false) as the log body.</summary>
    public bool IncludeFormattedMessage { get; }

    public ILogger CreateLogger(string categoryName)
    {
        return new ZeroAllocOtlpLogger(categoryName, this);
    }

    public void SetScopeProvider(IExternalScopeProvider scopeProvider)
    {
        _scopeProvider = scopeProvider;
    }

    internal IExternalScopeProvider? ScopeProvider => _scopeProvider;

    /// <summary>
    /// Sends the buffered records and waits for the export queue to drain, bounded by the batcher's drain timeout.
    /// Synchronous disposal (<c>using var factory = LoggerFactory.Create(...)</c>, <c>ServiceProvider.Dispose()</c>)
    /// is how short-lived apps shut down, so returning before the last request was sent would lose their last logs.
    /// </summary>
    public void Dispose()
    {
        // The batcher's awaits use ConfigureAwait(false), so blocking here cannot deadlock on a SynchronizationContext.
        _batcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public ValueTask DisposeAsync() => _batcher.DisposeAsync();
}