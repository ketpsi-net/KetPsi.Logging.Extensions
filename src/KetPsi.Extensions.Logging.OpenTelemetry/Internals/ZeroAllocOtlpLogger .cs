using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;

using KetPsi.Extensions.Logging.Abstractions;

using Microsoft.Extensions.Logging;

namespace KetPsi.Extensions.Logging.OpenTelemetry.Internals;

internal sealed class ZeroAllocOtlpLogger : ILogger
{
    private readonly string _categoryName;
    private readonly ZeroAllocOtlpLoggerProvider _provider;
    private readonly byte[] _scopeBytes;
    private readonly byte[] _categoryUtf8;

    // Per-thread body buffer: allocating a writer per log would break the zero-allocation hot path.
    [ThreadStatic]
    private static PooledByteBufferWriter? t_bodyWriter;
    [ThreadStatic]
    private static PooledByteBufferWriter? t_valueArena;
    [ThreadStatic]
    private static int[]? t_valueRanges;

    // Take-ownership like the writers: a value whose ToString logs on this thread gets its own array
    // instead of overwriting the outer call's ranges.
    private static int[] RentValueRanges(int length)
    {
        var ranges = t_valueRanges;
        t_valueRanges = null;
        return ranges is not null && ranges.Length >= length ? ranges : new int[Math.Max(length, 32)];
    }

    public OtlpBatcher Batcher => _provider.Batcher;
    public string CategoryName => _categoryName;

    public ZeroAllocOtlpLogger(string categoryName, ZeroAllocOtlpLoggerProvider provider)
    {
        _categoryName = categoryName;
        _provider = provider;
        // scope.name = logger category (matches standard OTEL / Microsoft exporter)
        _scopeBytes = provider.Batcher.GetOrCreateScopeBytes(categoryName);
        _categoryUtf8 = System.Text.Encoding.UTF8.GetBytes(categoryName);
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        return _provider.ScopeProvider?.Push(state) ?? NullScope.Instance;
    }

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;

        // Export queue full: anything encoded now would be dropped with its batch, so drop it before paying for it.
        if (Batcher.IsSaturated)
        {
            Batcher.RecordDropped();
            return;
        }

        // Generated KetPsi states: hot path is a cached delegate bound to the concrete state type (no boxing,
        // no reflection, NativeAOT-safe). The visitor double dispatch only runs once per type to populate it.
        var processor = OtlpProcessorCache<TState>.Processor;
        if (processor != null)
        {
            processor(this, logLevel, eventId, ref state, exception);
            return;
        }

        if (!Volatile.Read(ref OtlpProcessorCache<TState>.IsInitialized))
        {
            var populator = new CachePopulatorVisitor();
            StructuredLogStateDispatcher.TryAccept(ref state, ref populator);

            // The visitor only runs for generated states; mark other types too so they are never probed again.
            Volatile.Write(ref OtlpProcessorCache<TState>.IsInitialized, true);
        }

        // Re-read: populated just now, or by another thread since the hot-path check.
        processor = Volatile.Read(ref OtlpProcessorCache<TState>.Processor);
        if (processor != null)
        {
            processor(this, logLevel, eventId, ref state, exception);
            return;
        }

        ProcessFallback(logLevel, eventId, state, exception, formatter);
    }

    /// <summary>Per-state-type cache of the structured processing entry point.</summary>
    private static class OtlpProcessorCache<TState>
    {
        public delegate void ProcessDelegate(ZeroAllocOtlpLogger logger, LogLevel logLevel, EventId eventId, ref TState state, Exception? exception);

        public static ProcessDelegate? Processor;

        /// <summary>True once the type has been probed, so non-KetPsi states skip the probe afterwards.</summary>
        public static bool IsInitialized;
    }

    /// <summary>Captures the concrete state type once and caches a delegate to <see cref="ProcessStructured{TStructuredState}"/>.</summary>
    private readonly struct CachePopulatorVisitor : IStructuredLogStateVisitor
    {
        public void Visit<TActualState>(ref TActualState state) where TActualState : struct, IStructuredLogState, IDeferredUtf8Formatter
        {
            // Static lambda: captures nothing, so it is allocated once per state type and cached.
            Volatile.Write(
                ref OtlpProcessorCache<TActualState>.Processor,
                static (ZeroAllocOtlpLogger l, LogLevel lvl, EventId eid, ref TActualState s, Exception? ex)
                    => l.ProcessStructured(lvl, eid, ref s, ex));
            Volatile.Write(ref OtlpProcessorCache<TActualState>.IsInitialized, true);
        }
    }

    internal unsafe void ProcessStructured<TStructuredState>(
        LogLevel logLevel,
        EventId eventId,
        ref TStructuredState structuredState,
        Exception? exception)
        where TStructuredState : IStructuredLogState, IDeferredUtf8Formatter
    {
        long timeUnixNano = (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) * 100L;
        int severityNumber = MapLogLevelToOtlpSeverity(logLevel);
        ReadOnlySpan<byte> severityText = MapLogLevelToSeverityTextUtf8(logLevel);

        byte[]? pooledIds = null;
        Span<byte> traceId = default;
        Span<byte> spanId = default;

        if (Activity.Current is not null)
        {
            pooledIds = ArrayPool<byte>.Shared.Rent(24);
            traceId = pooledIds.AsSpan(0, 16);
            spanId = pooledIds.AsSpan(16, 8);
            Activity.Current.TraceId.CopyTo(traceId);
            Activity.Current.SpanId.CopyTo(spanId);
        }

        PooledByteBufferWriter? bodyWriter = null;
        PooledByteBufferWriter? scopeAttributes = null;
        int[]? valueRanges = null;
        // Values not taken from the body are formatted to UTF-8 once (size pass) and replayed by the encoder.
        PooledByteBufferWriter valueArena = PooledByteBufferWriter.Rent(ref t_valueArena);
        try
        {
            // Without IncludeFormattedMessage the body is the (pre-encoded) template, like the OpenTelemetry SDK default.
            bool renderBody = _provider.IncludeFormattedMessage;
            ReadOnlySpan<byte> bodyUtf8;
            BodyValues bodyValues = default;
            if (renderBody)
            {
                // Render first, recording where each value lands: attributes reuse those bytes instead of
                // formatting every value a second time.
                bodyWriter = PooledByteBufferWriter.Rent(ref t_bodyWriter);
                valueRanges = RentValueRanges(2 * structuredState.ParameterCount);
                structuredState.FormatTo(bodyWriter, valueRanges);
                bodyUtf8 = bodyWriter.WrittenSpan;
                bodyValues = new BodyValues(bodyWriter, valueRanges);
            }
            else
            {
                bodyUtf8 = structuredState.OriginalFormatUtf8;
            }

            var sizeCalculator = new OtlpParameterSizeCalculator { Arena = valueArena, Body = bodyValues };
            structuredState.WriteParameters(ref sizeCalculator);

            // Standard enrichment attributes (category, event, exception, original format template)
            int enrichmentSize = 0;
            // Constant keys, the category and the generated template are already UTF-8.
            enrichmentSize += OtlpAttributeFormatter.CalculateStringSize("logger"u8, _categoryUtf8, 6);
            // Keep the message template under the conventional .NET key
            if (renderBody)
                enrichmentSize += OtlpAttributeFormatter.CalculateStringSize("{OriginalFormat}"u8, structuredState.OriginalFormatUtf8, 6);
            if (eventId.Id != 0)
                enrichmentSize += OtlpAttributeFormatter.CalculateInt64Size("event.id"u8, eventId.Id, 6);
            if (!string.IsNullOrEmpty(eventId.Name))
                enrichmentSize += OtlpAttributeFormatter.CalculateStringSize("event.name".AsSpan(), eventId.Name.AsSpan(), 6);
            // Read once: Message is virtual and may compute a different string on each call.
            string? exceptionType = null, exceptionMessage = null;
            if (exception is not null)
            {
                exceptionType = exception.GetType().FullName ?? exception.GetType().Name;
                exceptionMessage = exception.Message ?? string.Empty;
                enrichmentSize += OtlpAttributeFormatter.CalculateStringSize("exception.type".AsSpan(), exceptionType.AsSpan(), 6);
                enrichmentSize += OtlpAttributeFormatter.CalculateStringSize("exception.message".AsSpan(), exceptionMessage.AsSpan(), 6);
            }

            // Scope attributes are encoded once, here, and copied into the record below.
            scopeAttributes = EncodeScopeAttributes();
            int scopeSize = scopeAttributes?.WrittenCount ?? 0;
            int attributesSize = sizeCalculator.TotalSize + enrichmentSize + scopeSize;

            string? eventName = eventId.Name;
            int internalSize = OtlpLogRecordFormatter.CalculateLogRecordSizeUtf8Body(
                timeUnixNano, severityNumber, severityText, bodyUtf8.Length, attributesSize, traceId, spanId, eventName);

            int lengthBytes = 1;
            ulong uSize = (ulong)internalSize;
            while (uSize >= 128)
            {
                lengthBytes++;
                uSize >>= 7;
            }
            int recordSize = 1 + lengthBytes + internalSize;

            Span<byte> reservedSpan = Batcher.Reserve(recordSize, _scopeBytes, out BufferState bufferState);

            int end = -1;
            Exception? writeFailure = null;
            try
            {
                var writer = new ZeroAllocProtobufWriter(reservedSpan);

                writer.WriteTag(2, 2);
                writer.WriteVarInt((ulong)internalSize);

                OtlpLogRecordFormatter.WriteLogRecordUtf8Body(
                    ref writer, timeUnixNano, severityNumber, severityText, bodyUtf8, traceId, spanId, eventName);

                // Enrichment attributes first (advances writer.BytesWritten)
                OtlpAttributeFormatter.WriteString(ref writer, "logger"u8, _categoryUtf8, 6);
                // When the body is the template, a {OriginalFormat} attribute would only duplicate it.
                if (renderBody)
                    OtlpAttributeFormatter.WriteString(ref writer, "{OriginalFormat}"u8, structuredState.OriginalFormatUtf8, 6);
                if (eventId.Id != 0)
                    OtlpAttributeFormatter.WriteInt64(ref writer, "event.id"u8, eventId.Id, 6);
                if (!string.IsNullOrEmpty(eventId.Name))
                    OtlpAttributeFormatter.WriteString(ref writer, "event.name".AsSpan(), eventId.Name.AsSpan(), 6);
                if (exception is not null)
                {
                    OtlpAttributeFormatter.WriteString(ref writer, "exception.type".AsSpan(), exceptionType.AsSpan(), 6);
                    OtlpAttributeFormatter.WriteString(ref writer, "exception.message".AsSpan(), exceptionMessage.AsSpan(), 6);
                }

                // Structured parameters (field 6) written directly after enrichment
                int attrOffset = writer.BytesWritten;
                if (sizeCalculator.TotalSize > 0)
                {
                    fixed (byte* ptr = reservedSpan)
                    {
                        var encoder = new OtlpParameterEncoder(ptr, attrOffset, reservedSpan.Length, valueArena, bodyValues);
                        structuredState.WriteParameters(ref encoder);
                        attrOffset = encoder.Offset;
                    }
                }

                // Active scopes (StartScope / BeginScope), encoded by the size pass.
                if (scopeSize > 0)
                {
                    scopeAttributes!.WrittenSpan.CopyTo(reservedSpan.Slice(attrOffset));
                    attrOffset += scopeSize;
                }

                end = attrOffset;
            }
            catch (Exception ex)
            {
                // Never let a failed write escape into the application; the slot is neutralized below.
                writeFailure = ex;
            }

            if (end != reservedSpan.Length)
                DiscardRecord(reservedSpan, internalSize, writeFailure);
            Batcher.Commit(bufferState);
        }
        finally
        {
            if (scopeAttributes != null) PooledByteBufferWriter.Return(ref t_scopeAttributes, scopeAttributes);
            if (bodyWriter != null) PooledByteBufferWriter.Return(ref t_bodyWriter, bodyWriter);
            if (valueRanges != null) t_valueRanges = valueRanges;
            PooledByteBufferWriter.Return(ref t_valueArena, valueArena);
            if (pooledIds != null)
            {
                ArrayPool<byte>.Shared.Return(pooledIds);
            }
        }
    }

    private unsafe void ProcessFallback<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        string? originalFormat = null;
        var stateParams = state as System.Collections.Generic.IReadOnlyList<System.Collections.Generic.KeyValuePair<string, object?>>;

        // Every value is converted to a string once: the size and write passes must see identical text, and a
        // value's ToString may return something different (or log) on a second call.
        int parameterCount = 0;
        System.Collections.Generic.KeyValuePair<string, string>[]? parameters = null;
        PooledByteBufferWriter? scopeAttributes = null;
        byte[]? pooledIds = null;
        try
        {
            int fallbackAttributesSize = 0;

            if (stateParams != null && stateParams.Count > 0)
            {
                parameters = ArrayPool<System.Collections.Generic.KeyValuePair<string, string>>.Shared.Rent(stateParams.Count);
                for (int i = 0; i < stateParams.Count; i++)
                {
                    var kvp = stateParams[i];
                    if (kvp.Key == "{OriginalFormat}")
                    {
                        originalFormat = kvp.Value?.ToString();
                        continue;
                    }

                    string value = kvp.Value?.ToString() ?? string.Empty;
                    parameters[parameterCount++] = new(kvp.Key, value);
                    fallbackAttributesSize += OtlpAttributeFormatter.CalculateStringSize(kvp.Key.AsSpan(), value.AsSpan(), 6);
                }
            }

            // Enrichment attributes
            fallbackAttributesSize += OtlpAttributeFormatter.CalculateStringSize("logger".AsSpan(), _categoryName.AsSpan(), 6);
            if (eventId.Id != 0)
                fallbackAttributesSize += OtlpAttributeFormatter.CalculateInt64Size("event.id".AsSpan(), eventId.Id, 6);
            if (!string.IsNullOrEmpty(eventId.Name))
                fallbackAttributesSize += OtlpAttributeFormatter.CalculateStringSize("event.name".AsSpan(), eventId.Name.AsSpan(), 6);
            string? exceptionType = null, exceptionMessage = null;
            if (exception is not null)
            {
                exceptionType = exception.GetType().FullName ?? exception.GetType().Name;
                exceptionMessage = exception.Message ?? string.Empty;
                fallbackAttributesSize += OtlpAttributeFormatter.CalculateStringSize("exception.type".AsSpan(), exceptionType.AsSpan(), 6);
                fallbackAttributesSize += OtlpAttributeFormatter.CalculateStringSize("exception.message".AsSpan(), exceptionMessage.AsSpan(), 6);
            }

            scopeAttributes = EncodeScopeAttributes();
            int scopeSize = scopeAttributes?.WrittenCount ?? 0;
            fallbackAttributesSize += scopeSize;

            // Prefer the rendered message for body; keep template available via attributes / originalFormat.
            string bodyString = formatter(state, exception);
            if (string.IsNullOrEmpty(bodyString))
                bodyString = originalFormat ?? string.Empty;
            if (string.IsNullOrEmpty(bodyString) && exception is null) return;

            // If we have a template distinct from the rendered body, ensure it is exported as {OriginalFormat}.
            bool writeOriginalFormat = !string.IsNullOrEmpty(originalFormat) && !string.Equals(originalFormat, bodyString, StringComparison.Ordinal);
            if (writeOriginalFormat)
                fallbackAttributesSize += OtlpAttributeFormatter.CalculateStringSize("{OriginalFormat}".AsSpan(), originalFormat.AsSpan(), 6);

            long timeUnixNano = (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) * 100L;
            int severityNumber = MapLogLevelToOtlpSeverity(logLevel);
            string severityText = MapLogLevelToSeverityText(logLevel);

            Span<byte> traceId = default; Span<byte> spanId = default;
            if (Activity.Current is { } activity)
            {
                pooledIds = ArrayPool<byte>.Shared.Rent(24);
                traceId = pooledIds.AsSpan(0, 16);
                spanId = pooledIds.AsSpan(16, 8);
                activity.TraceId.CopyTo(traceId);
                activity.SpanId.CopyTo(spanId);
            }

            ReadOnlySpan<char> body = bodyString.AsSpan();

            string? eventName = eventId.Name;
            int internalSize = OtlpLogRecordFormatter.CalculateLogRecordSize(
                timeUnixNano, severityNumber, severityText, body, fallbackAttributesSize, traceId, spanId, eventName);

            int recordSize = 1 + ProtobufMath.GetVarIntSize((ulong)internalSize) + internalSize;
            Span<byte> reservedSpan = Batcher.Reserve(recordSize, _scopeBytes, out BufferState bufferState);

            int end = -1;
            Exception? writeFailure = null;
            try
            {
                var writer = new ZeroAllocProtobufWriter(reservedSpan);
                writer.WriteTag(2, 2);
                writer.WriteVarInt((ulong)internalSize);

                OtlpLogRecordFormatter.WriteLogRecord(
                    ref writer, timeUnixNano, severityNumber, severityText, body, traceId, spanId, eventName);

                // State attributes
                for (int i = 0; i < parameterCount; i++)
                    OtlpAttributeFormatter.WriteString(ref writer, parameters![i].Key.AsSpan(), parameters[i].Value.AsSpan(), 6);

                // Enrichment attributes
                OtlpAttributeFormatter.WriteString(ref writer, "logger".AsSpan(), _categoryName.AsSpan(), 6);
                if (writeOriginalFormat)
                    OtlpAttributeFormatter.WriteString(ref writer, "{OriginalFormat}".AsSpan(), originalFormat.AsSpan(), 6);
                if (eventId.Id != 0)
                    OtlpAttributeFormatter.WriteInt64(ref writer, "event.id".AsSpan(), eventId.Id, 6);
                if (!string.IsNullOrEmpty(eventId.Name))
                    OtlpAttributeFormatter.WriteString(ref writer, "event.name".AsSpan(), eventId.Name.AsSpan(), 6);
                if (exception is not null)
                {
                    OtlpAttributeFormatter.WriteString(ref writer, "exception.type".AsSpan(), exceptionType.AsSpan(), 6);
                    OtlpAttributeFormatter.WriteString(ref writer, "exception.message".AsSpan(), exceptionMessage.AsSpan(), 6);
                }

                end = writer.BytesWritten;

                // Active scopes (StartScope / BeginScope), encoded by the size pass.
                if (scopeSize > 0)
                {
                    scopeAttributes!.WrittenSpan.CopyTo(reservedSpan.Slice(end));
                    end += scopeSize;
                }
            }
            catch (Exception ex)
            {
                // Never let a failed write escape into the application; the slot is neutralized below.
                writeFailure = ex;
                end = -1;
            }

            if (end != reservedSpan.Length)
                DiscardRecord(reservedSpan, internalSize, writeFailure);
            Batcher.Commit(bufferState);
        }
        finally
        {
            if (pooledIds != null) ArrayPool<byte>.Shared.Return(pooledIds);
            if (parameters != null) ArrayPool<System.Collections.Generic.KeyValuePair<string, string>>.Shared.Return(parameters, clearArray: true);
            if (scopeAttributes != null) PooledByteBufferWriter.Return(ref t_scopeAttributes, scopeAttributes);
        }
    }

    /// <summary>
    /// ScopeLogs field number that a discarded record is rewritten as. ScopeLogs defines fields 1-3, and protobuf
    /// parsers (the collector included) skip unknown fields. Like log_records (field 2), its tag is one byte, so
    /// tag + length + payload fill the reserved slot exactly.
    /// </summary>
    internal const int DiscardedRecordFieldNumber = 15;

    /// <summary>
    /// Neutralizes a reserved slot whose write failed or did not match the size pass: the slot is committed (other
    /// writers may already have reserved space after it) but holds an unknown, zero-filled field instead of a
    /// partially written record, so the rest of the batch stays valid.
    /// </summary>
    private void DiscardRecord(Span<byte> slot, int internalSize, Exception? failure)
    {
        var writer = new ZeroAllocProtobufWriter(slot);
        writer.WriteTag(DiscardedRecordFieldNumber, 2);
        writer.WriteVarInt((ulong)internalSize);
        slot.Slice(writer.BytesWritten).Clear();

        Batcher.RecordDiscarded();
        KetPsiOtlpEventSource.Log.RecordDiscarded(
            _categoryName,
            failure is null ? "The encoded record did not match its computed size." : $"{failure.GetType().FullName}: {failure.Message}");
    }

    /// <summary>
    /// Encodes every active scope (StartScope / BeginScope) as OTLP attributes, once per record. Returns
    /// <see langword="null"/> when no scope provider is set; the caller returns the writer to <see cref="t_scopeAttributes"/>.
    /// </summary>
    private PooledByteBufferWriter? EncodeScopeAttributes()
    {
        var scopeProvider = _provider.ScopeProvider;
        if (scopeProvider is null) return null;

        // Take-ownership: a scope value whose ToString logs on this thread gets its own writers.
        var target = PooledByteBufferWriter.Rent(ref t_scopeAttributes);
        var arena = PooledByteBufferWriter.Rent(ref t_scopeArena);
        try
        {
            scopeProvider.ForEachScope(static (scope, s) => AppendScope(scope, s.Target, s.Arena), new ScopeWriters(target, arena));
            return target;
        }
        catch
        {
            PooledByteBufferWriter.Return(ref t_scopeAttributes, target);
            throw;
        }
        finally
        {
            PooledByteBufferWriter.Return(ref t_scopeArena, arena);
        }
    }

    private static unsafe void AppendScope(object? scope, PooledByteBufferWriter target, PooledByteBufferWriter arena)
    {
        if (scope is null) return;

        if (scope is IStructuredLogState structured)
        {
            // Values are formatted once into the arena by the size pass and replayed by the encoder.
            arena.Reset();
            var calc = new OtlpParameterSizeCalculator { Arena = arena };
            structured.WriteParameters(ref calc);
            if (calc.TotalSize == 0) return;

            Span<byte> span = target.GetSpan(calc.TotalSize);
            fixed (byte* ptr = span)
            {
                var encoder = new OtlpParameterEncoder(ptr, 0, calc.TotalSize, arena);
                structured.WriteParameters(ref encoder);
                target.Advance(encoder.Offset);
            }
            return;
        }

        if (scope is System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string, object?>> kvs)
        {
            foreach (var kvp in kvs)
            {
                if (kvp.Key == "{OriginalFormat}") continue;
                AppendStringAttribute(target, kvp.Key, kvp.Value?.ToString() ?? string.Empty);
            }
            return;
        }

        string text = scope as string ?? scope.ToString() ?? string.Empty;
        if (text.Length > 0 || scope is string)
            AppendStringAttribute(target, "scope", text);
    }

    private static void AppendStringAttribute(PooledByteBufferWriter target, string key, string value)
    {
        int size = OtlpAttributeFormatter.CalculateStringSize(key.AsSpan(), value.AsSpan(), 6);
        var writer = new ZeroAllocProtobufWriter(target.GetSpan(size));
        OtlpAttributeFormatter.WriteString(ref writer, key.AsSpan(), value.AsSpan(), 6);
        target.Advance(writer.BytesWritten);
    }

    // Per-thread scope buffers with take-ownership semantics (see PooledByteBufferWriter.Rent).
    [ThreadStatic]
    private static PooledByteBufferWriter? t_scopeAttributes;
    [ThreadStatic]
    private static PooledByteBufferWriter? t_scopeArena;

    private readonly struct ScopeWriters(PooledByteBufferWriter target, PooledByteBufferWriter arena)
    {
        public PooledByteBufferWriter Target { get; } = target;
        public PooledByteBufferWriter Arena { get; } = arena;
    }

    internal static int MapLogLevelToOtlpSeverity(LogLevel logLevel) => logLevel switch
    {
        LogLevel.Trace => 1,
        LogLevel.Debug => 5,
        LogLevel.Information => 9,
        LogLevel.Warning => 13,
        LogLevel.Error => 17,
        LogLevel.Critical => 21,
        _ => 0
    };

    private static ReadOnlySpan<byte> MapLogLevelToSeverityTextUtf8(LogLevel logLevel) => logLevel switch
    {
        LogLevel.Trace => "Trace"u8,
        LogLevel.Debug => "Debug"u8,
        LogLevel.Information => "Information"u8,
        LogLevel.Warning => "Warning"u8,
        LogLevel.Error => "Error"u8,
        LogLevel.Critical => "Fatal"u8,
        _ => "Information"u8
    };

    private static string MapLogLevelToSeverityText(LogLevel logLevel) => logLevel switch
    {
        LogLevel.Trace => "Trace",
        LogLevel.Debug => "Debug",
        LogLevel.Information => "Information",
        LogLevel.Warning => "Warning",
        LogLevel.Error => "Error",
        LogLevel.Critical => "Fatal",
        _ => "Information"
    };

    private sealed class NullScope : IDisposable
    {
        public static NullScope Instance { get; } = new NullScope();
        public void Dispose() { }
    }
}
