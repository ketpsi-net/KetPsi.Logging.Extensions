using System.Buffers;

using KetPsi.Extensions.Logging.Abstractions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace KetPsi.Extensions.Logging.Console.Internals.ZeroAllocLogger;

internal sealed class ZeroAllocationConsoleLogger(
    string categoryName,
    ConsoleLogProcessor processor,
    IZeroAllocConsoleFormatter formatter,
    IOptionsMonitor<ConsoleLoggerOptions>? consoleOptions) : ILogger
{
    private readonly string _categoryName = categoryName;
    private readonly ConsoleLogProcessor _processor = processor;
    private readonly IZeroAllocConsoleFormatter _formatter = formatter;
    private readonly IOptionsMonitor<ConsoleLoggerOptions>? _consoleOptions = consoleOptions;
    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _tsBuffer;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;

        var buffer = _tsBuffer ??= new ArrayBufferWriter<byte>(1024);
        buffer.Clear();

        _formatter.Format(buffer, _categoryName, logLevel, eventId, state, exception, formatter);

        var errorThreshold = _consoleOptions?.CurrentValue.LogToStandardErrorThreshold ?? LogLevel.None;
        bool isErrorStream = logLevel >= errorThreshold;

        _processor.Enqueue(buffer.WrittenSpan, isErrorStream);
    }

    // Always returns true (unless None), relying on the outer Microsoft wrapper for appsettings.json rule filtering
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _tsScopeBuffer;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        // Take ownership: rendering the state can log or open a scope on this thread.
        var scratch = _tsScopeBuffer ?? new ArrayBufferWriter<byte>(256);
        _tsScopeBuffer = null;
        byte[] text;
        try
        {
            scratch.ResetWrittenCount();

            // Generated states render through the AOT-safe dispatcher (no reflection, no boxing).
            if (!StructuredLogStateDispatcher.TryFormatTo(ref state, scratch))
            {
                if (typeof(TState) == typeof(string))
                {
                    string str = System.Runtime.CompilerServices.Unsafe.As<TState, string>(ref System.Runtime.CompilerServices.Unsafe.AsRef(in state));
                    WriteString(scratch, str);
                }
                else
                {
                    WriteString(scratch, state.ToString() ?? string.Empty);
                }
            }

            text = scratch.WrittenSpan.ToArray();
        }
        finally
        {
            _tsScopeBuffer = scratch;
        }

        // One immutable node per scope, never pooled: a disposed scope can still be referenced (see ScopeNode).
        var node = new ScopeNode(ScopeContext.Current, text);
        ScopeContext.Current = node;
        return node;
    }

    private static void WriteString(ArrayBufferWriter<byte> buffer, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        int maxBytes = System.Text.Encoding.UTF8.GetMaxByteCount(value.Length);
        int written = System.Text.Encoding.UTF8.GetBytes(value, buffer.GetSpan(maxBytes));
        buffer.Advance(written);
    }
}
