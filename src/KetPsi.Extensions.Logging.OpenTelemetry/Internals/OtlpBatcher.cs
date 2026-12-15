using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace KetPsi.Extensions.Logging.OpenTelemetry.Internals;

internal sealed class OtlpBatcher : IAsyncDisposable
{
    private readonly HttpClient _httpClient;
    private readonly Channel<BatchPayload> _channel;
    private readonly CancellationTokenSource _cts;
    private readonly Task _workerTask;
    private readonly Task _timerTask;

    private BufferState _active;
    private SpinLock _spinLock;
    private const int BufferCapacity = 65536;
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    // Recycled batch buffers. Once warm, the logging threads never allocate a buffer: the HTTP worker
    // hands each sent (or dropped) buffer back here instead of releasing it.
    private readonly object _freeLock = new();
    private readonly Stack<BufferState> _freeBuffers;
    private readonly int _maxFreeBuffers;

    // Single-reader worker: one reusable request buffer instead of renting ~64 KB per POST.
    private byte[] _networkBuffer = [];

    private long _enqueuedBatches;
    private long _exportedBatches;
    private long _failedBatches;
    private long _droppedBatches;
    private long _droppedRecords;
    private long _discardedRecords;

    // Batches waiting in the export queue (tracked here: BoundedChannel.Reader.Count takes a lock).
    private readonly int _queueCapacity;
    private int _queuedBatches;

    private readonly byte[] _cachedResourceBytes = [];
    private readonly ConcurrentDictionary<string, byte[]> _scopeBytesCache = new(StringComparer.Ordinal);

    /// <summary>The client the worker sends with (tests).</summary>
    internal HttpClient HttpClient => _httpClient;

    /// <summary>Batches handed to the HTTP worker (diagnostics).</summary>
    internal long EnqueuedBatches => Interlocked.Read(ref _enqueuedBatches);

    /// <summary>Batches the collector accepted with a 2xx response (diagnostics).</summary>
    internal long ExportedBatches => Interlocked.Read(ref _exportedBatches);

    /// <summary>Batches that were sent but not delivered: a non-retryable status, or retries exhausted (diagnostics).</summary>
    internal long FailedBatches => Interlocked.Read(ref _failedBatches);

    /// <summary>Delay before the first retry; doubled for each further attempt (settable by tests).</summary>
    internal TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    private const int MaxSendAttempts = 4;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>Batches dropped because the export queue was full (diagnostics).</summary>
    internal long DroppedBatches => Interlocked.Read(ref _droppedBatches);

    /// <summary>Records dropped before encoding because the export queue was full (diagnostics).</summary>
    internal long DroppedRecords => Interlocked.Read(ref _droppedRecords);

    /// <summary>
    /// True while the export queue is full. Loggers then drop records before encoding them, as the
    /// OpenTelemetry SDK's batch processor does, instead of encoding batches that would be dropped anyway.
    /// </summary>
    public bool IsSaturated
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Volatile.Read(ref _queuedBatches) >= _queueCapacity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RecordDropped() => Interlocked.Increment(ref _droppedRecords);

    /// <summary>Records whose encoding failed after their space was reserved, so their slot was neutralized (diagnostics).</summary>
    internal long DiscardedRecords => Interlocked.Read(ref _discardedRecords);

    public void RecordDiscarded() => Interlocked.Increment(ref _discardedRecords);

    public OtlpBatcher(HttpClient httpClient, int queueCapacity, byte[] resource)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _spinLock = new SpinLock(enableThreadOwnerTracking: false);

        // Every buffer is either active, queued, being sent, or free; this bounds the free list.
        _queueCapacity = queueCapacity;
        _maxFreeBuffers = queueCapacity + 4;
        _freeBuffers = new Stack<BufferState>(Math.Min(_maxFreeBuffers, 64));
        _active = RentBuffer(BufferCapacity);

        _cachedResourceBytes = resource ?? [];

        var channelOptions = new BoundedChannelOptions(queueCapacity)
        {
            SingleWriter = false,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        };
        _channel = Channel.CreateBounded<BatchPayload>(channelOptions);
        _cts = new CancellationTokenSource();
        _workerTask = Task.Run(ProcessQueueAsync);
        _timerTask = Task.Run(TimerLoopAsync);
    }

    /// <summary>
    /// Returns cached ScopeLogs.scope bytes for the logger category.
    /// Zero-alloc after the first call per distinct category.
    /// </summary>
    public byte[] GetOrCreateScopeBytes(string categoryName)
    {
        if (string.IsNullOrEmpty(categoryName))
            categoryName = "KetPsi";

        return _scopeBytesCache.GetOrAdd(categoryName, static name => BuildScopeBytes(name, "1.0.0"));
    }

    private static byte[] BuildScopeBytes(string name, string version)
    {
        int nameBytes = System.Text.Encoding.UTF8.GetByteCount(name);
        int versionBytes = System.Text.Encoding.UTF8.GetByteCount(version);

        int scopePayloadSize =
            (1 + ProtobufMath.GetVarIntSize((ulong)nameBytes) + nameBytes) +
            (1 + ProtobufMath.GetVarIntSize((ulong)versionBytes) + versionBytes);

        int totalSize = 1 + ProtobufMath.GetVarIntSize((ulong)scopePayloadSize) + scopePayloadSize;
        byte[] buffer = new byte[totalSize];
        var writer = new ZeroAllocProtobufWriter(buffer);

        // ScopeLogs.scope = 1 (InstrumentationScope)
        writer.WriteTag(1, 2);
        writer.WriteVarInt((ulong)scopePayloadSize);
        writer.WriteString(1, name.AsSpan());    // InstrumentationScope.name
        writer.WriteString(2, version.AsSpan()); // InstrumentationScope.version

        return buffer;
    }

    private async Task TimerLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                Flush();
            }
        }
        catch (OperationCanceledException) { }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> Reserve(int requiredSize, byte[] scopeBytes, out BufferState stateRef)
    {
        bool lockTaken = false;
        try
        {
            _spinLock.Enter(ref lockTaken);

            // A category change starts a new segment in the same buffer (one ScopeLogs per category is built
            // when the buffer is sent). Retire only when the buffer or its segment table is full.
            bool newSegment = !ReferenceEquals(_active.CurrentScope, scopeBytes);
            if (_active.BytesWritten + requiredSize > _active.Array.Length
                || (newSegment && _active.SegmentCount == BufferState.MaxSegments))
            {
                RetireActive();
                // A record larger than a standard buffer gets a dedicated (non-pooled) one.
                _active = RentBuffer(Math.Max(BufferCapacity, requiredSize));
                newSegment = true;
            }

            if (newSegment) _active.StartSegment(scopeBytes);

            stateRef = _active;
            stateRef.AddWriter();

            var slice = stateRef.Array.AsSpan(stateRef.BytesWritten, requiredSize);
            stateRef.BytesWritten += requiredSize;
            return slice;
        }
        finally
        {
            if (lockTaken) _spinLock.Exit(useMemoryBarrier: false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Commit(BufferState stateRef)
    {
        if (stateRef.RemoveWriter())
        {
            Dispatch(stateRef);
        }
    }

    public void Flush()
    {
        bool lockTaken = false;
        try
        {
            _spinLock.Enter(ref lockTaken);
            if (_active.BytesWritten == 0) return;

            RetireActive();
            _active = RentBuffer(BufferCapacity);
        }
        finally
        {
            if (lockTaken) _spinLock.Exit(useMemoryBarrier: false);
        }
    }

    /// <summary>Retires the active buffer (caller holds the spin lock); it is dispatched once its last writer commits.</summary>
    private void RetireActive()
    {
        var retired = _active;
        if (retired.Retire())
        {
            Dispatch(retired);
        }
    }

    /// <summary>
    /// Queues a retired buffer for export. Called exactly once per buffer lifetime, by the one thread that
    /// <see cref="BufferState.Retire"/> or <see cref="BufferState.RemoveWriter"/> made its owner.
    /// </summary>
    private void Dispatch(BufferState state)
    {

        if (state.BytesWritten == 0)
        {
            ReturnBuffer(state);
            return;
        }

        Interlocked.Increment(ref _queuedBatches);
        if (_channel.Writer.TryWrite(new BatchPayload(state.Array, state.BytesWritten, [], state)))
        {
            Interlocked.Increment(ref _enqueuedBatches);
        }
        else
        {
            // Export queue full (collector slower than the producers): drop the batch but keep the buffer.
            Interlocked.Decrement(ref _queuedBatches);
            Interlocked.Increment(ref _droppedBatches);
            KetPsiOtlpEventSource.Log.BatchDropped();
            ReturnBuffer(state);
        }
    }

    private BufferState RentBuffer(int minimumCapacity)
    {
        if (minimumCapacity <= BufferCapacity)
        {
            lock (_freeLock)
            {
                if (_freeBuffers.TryPop(out var recycled))
                {
                    recycled.Reset();
                    return recycled;
                }
            }
            return new BufferState(BufferCapacity, pooled: true);
        }
        return new BufferState(minimumCapacity, pooled: false);
    }

    internal void ReturnBuffer(BufferState state)
    {
        if (state.Pooled)
        {
            lock (_freeLock)
            {
                if (_freeBuffers.Count < _maxFreeBuffers)
                {
                    _freeBuffers.Push(state);
                    return;
                }
            }
        }
        state.Release();
    }

    /// <summary>Request size for a single-category batch (one ScopeLogs).</summary>
    internal int CalculateTotalRequestSize(int batchLength, int scopeSize)
    {
        int resourceSize = _cachedResourceBytes.Length;

        int scopeLogsPayload = scopeSize + batchLength;
        int scopeLogsSize = 1 + ProtobufMath.GetVarIntSize((ulong)scopeLogsPayload) + scopeLogsPayload;

        int resourceEnvelope = 1 + ProtobufMath.GetVarIntSize((ulong)resourceSize) + resourceSize;
        int resourceLogsPayload = resourceEnvelope + scopeLogsSize;

        return 1 + ProtobufMath.GetVarIntSize((ulong)resourceLogsPayload) + resourceLogsPayload;
    }

    // ------------------------------------------------------------------
    // A batch is a list of segments (consecutive records of one category). The request carries one ScopeLogs per
    // distinct category, in order of first appearance, holding that category's segments back to back.
    // A payload without a segmented owner (tests) is one segment with the payload's ScopeBytes.
    // ------------------------------------------------------------------

    private static bool IsSegmented(in BatchPayload batch) => batch.Owner is { SegmentCount: > 0 };

    private static int SegmentCount(in BatchPayload batch) => IsSegmented(batch) ? batch.Owner!.SegmentCount : 1;

    private static byte[] SegmentScope(in BatchPayload batch, int i)
        => IsSegmented(batch) ? batch.Owner!.SegmentScopes[i]! : batch.ScopeBytes;

    private static int SegmentStart(in BatchPayload batch, int i) => IsSegmented(batch) ? batch.Owner!.SegmentStarts[i] : 0;

    private static int SegmentEnd(in BatchPayload batch, int i)
        => IsSegmented(batch) && i + 1 < batch.Owner!.SegmentCount ? batch.Owner.SegmentStarts[i + 1] : batch.Length;

    /// <summary>True when segment <paramref name="i"/> is the first of its category (it opens a ScopeLogs).</summary>
    private static bool OpensScopeLogs(in BatchPayload batch, int i)
    {
        byte[] scope = SegmentScope(batch, i);
        for (int j = 0; j < i; j++)
        {
            if (ReferenceEquals(SegmentScope(batch, j), scope)) return false;
        }
        return true;
    }

    /// <summary>Total record bytes of the category of segment <paramref name="first"/>, from that segment on.</summary>
    private static int CategoryRecordsLength(in BatchPayload batch, int first)
    {
        byte[] scope = SegmentScope(batch, first);
        int total = 0;
        for (int k = first; k < SegmentCount(batch); k++)
        {
            if (ReferenceEquals(SegmentScope(batch, k), scope)) total += SegmentEnd(batch, k) - SegmentStart(batch, k);
        }
        return total;
    }

    private static int ScopeLogsSize(in BatchPayload batch)
    {
        int total = 0;
        for (int i = 0; i < SegmentCount(batch); i++)
        {
            if (!OpensScopeLogs(batch, i)) continue;
            int payload = SegmentScope(batch, i).Length + CategoryRecordsLength(batch, i);
            total += 1 + ProtobufMath.GetVarIntSize((ulong)payload) + payload;
        }
        return total;
    }

    internal int CalculateTotalRequestSize(in BatchPayload batch)
    {
        int resourceSize = _cachedResourceBytes.Length;
        int resourceEnvelope = 1 + ProtobufMath.GetVarIntSize((ulong)resourceSize) + resourceSize;
        int resourceLogsPayload = resourceEnvelope + ScopeLogsSize(batch);

        return 1 + ProtobufMath.GetVarIntSize((ulong)resourceLogsPayload) + resourceLogsPayload;
    }

    internal int StitchNetworkPayload(BatchPayload batch, byte[] networkBuffer)
    {
        int resourceSize = _cachedResourceBytes.Length;
        int resourceEnvelopeSize = 1 + ProtobufMath.GetVarIntSize((ulong)resourceSize) + resourceSize;
        int resourceLogsPayloadSize = resourceEnvelopeSize + ScopeLogsSize(batch);

        var writer = new ZeroAllocProtobufWriter(networkBuffer);

        // ExportLogsServiceRequest.resource_logs = 1
        writer.WriteTag(1, 2);
        writer.WriteVarInt((ulong)resourceLogsPayloadSize);

        // ResourceLogs.resource = 1
        writer.WriteTag(1, 2);
        writer.WriteVarInt((ulong)resourceSize);
        writer.WriteRawBytes(_cachedResourceBytes);

        int segments = SegmentCount(batch);
        for (int i = 0; i < segments; i++)
        {
            if (!OpensScopeLogs(batch, i)) continue;
            byte[] scope = SegmentScope(batch, i);

            // ResourceLogs.scope_logs = 2
            writer.WriteTag(2, 2);
            writer.WriteVarInt((ulong)(scope.Length + CategoryRecordsLength(batch, i)));

            // ScopeLogs.scope (InstrumentationScope.name = logger category)
            writer.WriteRawBytes(scope);

            // ScopeLogs.log_records: every segment of this category, in write order
            for (int k = i; k < segments; k++)
            {
                if (!ReferenceEquals(SegmentScope(batch, k), scope)) continue;
                int start = SegmentStart(batch, k);
                writer.WriteRawBytes(batch.Buffer.AsSpan(start, SegmentEnd(batch, k) - start));
            }
        }

        return writer.BytesWritten;
    }

    private async Task ProcessQueueAsync()
    {
        var reader = _channel.Reader;

        try
        {
            // Not cancelled by the token: on dispose the channel is completed and the queue drained.
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out var batch))
                {
                    Interlocked.Decrement(ref _queuedBatches);
                    try
                    {
                        int totalRequestSize = CalculateTotalRequestSize(batch);
                        if (_networkBuffer.Length < totalRequestSize)
                            _networkBuffer = new byte[Math.Max(totalRequestSize, BufferCapacity * 2)];
                        int bytesWritten = StitchNetworkPayload(batch, _networkBuffer);

                        if (await SendWithRetriesAsync(bytesWritten).ConfigureAwait(false))
                            Interlocked.Increment(ref _exportedBatches);
                        else
                            Interlocked.Increment(ref _failedBatches);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _failedBatches);
                        KetPsiOtlpEventSource.Log.ExportFailed(ex.GetType().Name + ": " + ex.Message, 0, 1);
                    }
                    finally
                    {
                        if (batch.Owner != null) ReturnBuffer(batch.Owner);
                        else ArrayPool<byte>.Shared.Return(batch.Buffer);
                    }
                }
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Posts the stitched request in <see cref="_networkBuffer"/>. Following the OTLP/HTTP specification, 429, 502,
    /// 503 and 504 responses and transport errors are retried with exponential backoff (honouring Retry-After, at
    /// most <see cref="MaxRetryDelay"/>); any other non-2xx status is final. Shutdown cancels pending retries.
    /// Returns whether the collector accepted the batch.
    /// </summary>
    private async Task<bool> SendWithRetriesAsync(int length)
    {
        for (int attempt = 1; ; attempt++)
        {
            int statusCode = 0;
            string reason;
            TimeSpan? retryAfter = null;
            bool retryable;

            try
            {
                using var content = new PooledArrayHttpContent(_networkBuffer, length);
                using var response = await _httpClient.PostAsync(string.Empty, content, _cts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return true;

                statusCode = (int)response.StatusCode;
                reason = response.ReasonPhrase ?? "Non-success status code.";
                retryable = statusCode is 429 or 502 or 503 or 504;
                retryAfter = GetRetryAfter(response);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                KetPsiOtlpEventSource.Log.ExportFailed("Exporter shut down before the batch was sent.", 0, attempt);
                return false;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                // Connection failures, and HttpClient.Timeout (an OperationCanceledException not caused by shutdown).
                reason = ex.GetType().Name + ": " + ex.Message;
                retryable = true;
            }

            if (!retryable || attempt == MaxSendAttempts)
            {
                KetPsiOtlpEventSource.Log.ExportFailed(reason, statusCode, attempt);
                return false;
            }

            TimeSpan delay = retryAfter ?? TimeSpan.FromTicks(RetryBaseDelay.Ticks << (attempt - 1));
            if (delay > MaxRetryDelay) delay = MaxRetryDelay;
            KetPsiOtlpEventSource.Log.ExportRetrying(statusCode, attempt, (int)delay.TotalMilliseconds);

            try
            {
                await Task.Delay(delay, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                KetPsiOtlpEventSource.Log.ExportFailed("Exporter shut down while waiting to retry.", statusCode, attempt);
                return false;
            }
        }
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null) return null;
        if (retryAfter.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (retryAfter.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }
        return null;
    }

    private readonly Lock _disposeLock = new();
    private Task? _disposal;

    /// <summary>
    /// Sends what is buffered and waits (at most <see cref="DrainTimeout"/> for the HTTP work) until the queue is
    /// drained. Safe to call more than once and from several threads: every call awaits the same shutdown.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            _disposal ??= DisposeCoreAsync();
            return new ValueTask(_disposal);
        }
    }

    private async Task DisposeCoreAsync()
    {
        // Send what is buffered, then let the worker drain the queue before stopping.
        Flush();
        _channel.Writer.TryComplete();
        // Bound the drain: an unreachable collector must not stall shutdown on HTTP timeouts.
        _cts.CancelAfter(DrainTimeout);

        try
        {
            await _workerTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _timerTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        _cts.Dispose();
    }

    internal readonly struct BatchPayload(byte[] buffer, int length, byte[] scopeBytes, BufferState? owner = null)
    {
        public readonly byte[] Buffer = buffer;
        public readonly int Length = length;
        public readonly byte[] ScopeBytes = scopeBytes;

        /// <summary>The recycled buffer this batch lives in; returned to the batcher after sending.</summary>
        public readonly BufferState? Owner = owner;
    }
}
