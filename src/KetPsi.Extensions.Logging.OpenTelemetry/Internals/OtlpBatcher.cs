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
    private readonly Thread[] _workers;

    // Export threads block on these kernel events (no spinning): _dataReady is signalled for every queued batch,
    // _shutdown once on dispose. The SDK's batch processor waits the same way.
    private readonly AutoResetEvent _dataReady = new(false);
    private readonly ManualResetEvent _shutdown = new(false);
    private readonly TaskCompletionSource _workersDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _runningWorkers;

    // Set once a synchronous HttpClient.Send turned out to be unsupported (a custom handler, HTTP/2).
    private volatile bool _sendSynchronouslyUnsupported;

    /// <summary>False once the handler turned out not to support synchronous sends (tests).</summary>
    internal bool SendsSynchronously => !_sendSynchronouslyUnsupported;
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

    /// <summary>Concurrent export requests by default. One slow request (a distant collector, TLS, a proxy) no
    /// longer holds up everything queued behind it.</summary>
    internal const int DefaultMaxConcurrentExports = 2;

    /// <summary>Default upper bound, approximately, of one request: queued batches are coalesced up to this size.
    /// Well below the OpenTelemetry Collector's default 20 MiB request limit.</summary>
    internal const int DefaultMaxRequestBytes = 1024 * 1024;

    private readonly int _maxRequestBytes;

    /// <summary>Number of concurrent export loops (tests).</summary>
    internal int ExportWorkers { get; }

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

    public OtlpBatcher(HttpClient httpClient, int queueCapacity, byte[] resource,
        int maxConcurrentExports = DefaultMaxConcurrentExports, int maxRequestBytes = DefaultMaxRequestBytes)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _spinLock = new SpinLock(enableThreadOwnerTracking: false);
        ExportWorkers = Math.Max(1, maxConcurrentExports);
        _maxRequestBytes = Math.Max(maxRequestBytes, BufferCapacity);

        // Every buffer is either active, queued, in a request being sent, or free; this bounds the free list.
        _queueCapacity = queueCapacity;
        int inFlight = ExportWorkers * (_maxRequestBytes / BufferCapacity + 1);
        _maxFreeBuffers = queueCapacity + inFlight + 4;
        _freeBuffers = new Stack<BufferState>(Math.Min(_maxFreeBuffers, 64));
        _active = RentBuffer(BufferCapacity);

        _cachedResourceBytes = resource ?? [];

        var channelOptions = new BoundedChannelOptions(queueCapacity)
        {
            SingleWriter = false,
            SingleReader = ExportWorkers == 1,
            FullMode = BoundedChannelFullMode.Wait
        };
        _channel = Channel.CreateBounded<BatchPayload>(channelOptions);
        _cts = new CancellationTokenSource();
        // Dedicated background threads, not thread-pool work: an async loop wakes thread-pool threads for every
        // batch and every response, and each of them spins before it sleeps again. Measured against a collector,
        // that spinning cost about a third of the exporter's CPU.
        _runningWorkers = ExportWorkers;
        _workers = new Thread[ExportWorkers];
        for (int i = 0; i < _workers.Length; i++)
        {
            _workers[i] = new Thread(ExportLoop) { IsBackground = true, Name = "KetPsi OTLP export" };
            _workers[i].Start();
        }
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
            _dataReady.Set();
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
    // A request carries one or more batches, and a batch is a list of segments (consecutive records of one
    // category). The request has one ScopeLogs per distinct category, in order of first appearance across its
    // batches, holding that category's segments back to back in write order. Scope bytes are cached per category,
    // so the same category has the same array in every batch. A payload without a segmented owner (tests) is one
    // segment with the payload's ScopeBytes.
    // ------------------------------------------------------------------

    private static bool IsSegmented(in BatchPayload batch) => batch.Owner is { SegmentCount: > 0 };

    private static int SegmentCount(in BatchPayload batch) => IsSegmented(batch) ? batch.Owner!.SegmentCount : 1;

    private static byte[] SegmentScope(in BatchPayload batch, int i)
        => IsSegmented(batch) ? batch.Owner!.SegmentScopes[i]! : batch.ScopeBytes;

    private static int SegmentStart(in BatchPayload batch, int i) => IsSegmented(batch) ? batch.Owner!.SegmentStarts[i] : 0;

    private static int SegmentEnd(in BatchPayload batch, int i)
        => IsSegmented(batch) && i + 1 < batch.Owner!.SegmentCount ? batch.Owner.SegmentStarts[i + 1] : batch.Length;

    /// <summary>
    /// One export worker's reusable state: the batches of the request being sent, its distinct categories with
    /// their total record bytes, and the network buffer the request is stitched into. Allocated once per worker.
    /// </summary>
    internal sealed class RequestScratch(int batchCapacity)
    {
        public readonly List<BatchPayload> Batches = new(batchCapacity);
        public byte[][] Scopes = new byte[8][];
        public int[] RecordBytes = new int[8];
        public int ScopeCount;
        public byte[] Network = [];

        public void Clear()
        {
            Batches.Clear();
            Array.Clear(Scopes, 0, ScopeCount);
            ScopeCount = 0;
        }
    }

    /// <summary>Finds the request's distinct categories, in order of first appearance, and their record bytes.</summary>
    private static void CollectScopes(RequestScratch request)
    {
        request.ScopeCount = 0;
        for (int b = 0; b < request.Batches.Count; b++)
        {
            var batch = request.Batches[b];
            for (int i = 0; i < SegmentCount(batch); i++)
            {
                byte[] scope = SegmentScope(batch, i);
                int k = 0;
                while (k < request.ScopeCount && !ReferenceEquals(request.Scopes[k], scope)) k++;
                if (k == request.ScopeCount)
                {
                    if (k == request.Scopes.Length)
                    {
                        Array.Resize(ref request.Scopes, k * 2);
                        Array.Resize(ref request.RecordBytes, k * 2);
                    }
                    request.Scopes[k] = scope;
                    request.RecordBytes[k] = 0;
                    request.ScopeCount++;
                }
                request.RecordBytes[k] += SegmentEnd(batch, i) - SegmentStart(batch, i);
            }
        }
    }

    private int ResourceLogsPayloadSize(RequestScratch request)
    {
        int resourceSize = _cachedResourceBytes.Length;
        int total = 1 + ProtobufMath.GetVarIntSize((ulong)resourceSize) + resourceSize;
        for (int k = 0; k < request.ScopeCount; k++)
        {
            int payload = request.Scopes[k].Length + request.RecordBytes[k];
            total += 1 + ProtobufMath.GetVarIntSize((ulong)payload) + payload;
        }
        return total;
    }

    /// <summary>Exact size of the stitched request. <see cref="CollectScopes"/> must have run.</summary>
    private int RequestSize(RequestScratch request)
    {
        int payload = ResourceLogsPayloadSize(request);
        return 1 + ProtobufMath.GetVarIntSize((ulong)payload) + payload;
    }

    /// <summary>Writes the ExportLogsServiceRequest. <see cref="CollectScopes"/> must have run.</summary>
    private int Stitch(RequestScratch request, byte[] networkBuffer)
    {
        int resourceSize = _cachedResourceBytes.Length;
        var writer = new ZeroAllocProtobufWriter(networkBuffer);

        // ExportLogsServiceRequest.resource_logs = 1
        writer.WriteTag(1, 2);
        writer.WriteVarInt((ulong)ResourceLogsPayloadSize(request));

        // ResourceLogs.resource = 1
        writer.WriteTag(1, 2);
        writer.WriteVarInt((ulong)resourceSize);
        writer.WriteRawBytes(_cachedResourceBytes);

        for (int k = 0; k < request.ScopeCount; k++)
        {
            byte[] scope = request.Scopes[k];

            // ResourceLogs.scope_logs = 2
            writer.WriteTag(2, 2);
            writer.WriteVarInt((ulong)(scope.Length + request.RecordBytes[k]));

            // ScopeLogs.scope (InstrumentationScope.name = logger category)
            writer.WriteRawBytes(scope);

            // ScopeLogs.log_records: every segment of this category, in write order across the batches
            for (int b = 0; b < request.Batches.Count; b++)
            {
                var batch = request.Batches[b];
                for (int i = 0; i < SegmentCount(batch); i++)
                {
                    if (!ReferenceEquals(SegmentScope(batch, i), scope)) continue;
                    int start = SegmentStart(batch, i);
                    writer.WriteRawBytes(batch.Buffer.AsSpan(start, SegmentEnd(batch, i) - start));
                }
            }
        }

        return writer.BytesWritten;
    }

    /// <summary>Size of a request carrying only <paramref name="batch"/> (tests).</summary>
    internal int CalculateTotalRequestSize(in BatchPayload batch)
    {
        var request = new RequestScratch(1);
        request.Batches.Add(batch);
        CollectScopes(request);
        return RequestSize(request);
    }

    /// <summary>Stitches a request carrying only <paramref name="batch"/> (tests).</summary>
    internal int StitchNetworkPayload(BatchPayload batch, byte[] networkBuffer)
    {
        var request = new RequestScratch(1);
        request.Batches.Add(batch);
        CollectScopes(request);
        return Stitch(request, networkBuffer);
    }

    /// <summary>Stitches a request carrying <paramref name="batches"/>, in order (tests).</summary>
    internal int StitchNetworkPayload(IReadOnlyList<BatchPayload> batches, byte[] networkBuffer)
    {
        var request = new RequestScratch(batches.Count);
        request.Batches.AddRange(batches);
        CollectScopes(request);
        return Stitch(request, networkBuffer);
    }

    /// <summary>
    /// One of <see cref="ExportWorkers"/> export threads. Each request carries the next queued batch plus whatever
    /// else is already queued, up to about <see cref="_maxRequestBytes"/>: under backlog one round trip carries many
    /// batches, so throughput is not capped at one 64 KB buffer per round trip, and a lone batch is still sent at
    /// once (nothing waits for a request to fill up). With the queue empty the thread blocks on a kernel event.
    /// On dispose the channel is completed; the threads drain what is queued and then exit.
    /// </summary>
    private void ExportLoop()
    {
        var reader = _channel.Reader;
        var request = new RequestScratch(_maxRequestBytes / BufferCapacity + 2);
        WaitHandle[] wakeUp = [_dataReady, _shutdown];

        try
        {
            while (true)
            {
                if (TakeRequest(reader, request))
                {
                    SendRequest(request);
                    continue;
                }

                // Completed and drained: shutting down. The writer is completed before _shutdown is set.
                if (reader.Completion.IsCompleted) return;
                WaitHandle.WaitAny(wakeUp);
            }
        }
        catch (Exception)
        {
            // An exception escaping a dedicated thread would take the process down.
        }
        finally
        {
            if (Interlocked.Decrement(ref _runningWorkers) == 0) _workersDone.TrySetResult();
        }
    }

    private void SendRequest(RequestScratch request)
    {
        int batches = request.Batches.Count;
        try
        {
            CollectScopes(request);
            int size = RequestSize(request);
            if (request.Network.Length < size)
                request.Network = new byte[Math.Max(size, Math.Max(BufferCapacity * 2, request.Network.Length * 2))];
            int written = Stitch(request, request.Network);

            if (SendWithRetries(request.Network, written))
                Interlocked.Add(ref _exportedBatches, batches);
            else
                Interlocked.Add(ref _failedBatches, batches);
        }
        catch (Exception ex)
        {
            Interlocked.Add(ref _failedBatches, batches);
            KetPsiOtlpEventSource.Log.ExportFailed(ex.GetType().Name + ": " + ex.Message, 0, 1);
        }
        finally
        {
            for (int b = 0; b < request.Batches.Count; b++)
            {
                var batch = request.Batches[b];
                if (batch.Owner != null) ReturnBuffer(batch.Owner);
                else ArrayPool<byte>.Shared.Return(batch.Buffer);
            }
            request.Clear();
        }
    }

    /// <summary>
    /// Posts on the calling export thread. A synchronous send blocks this thread in the socket call instead of
    /// handing the response to thread-pool continuations. Handlers that cannot send synchronously (a custom
    /// HttpMessageHandler, HTTP/2) throw NotSupportedException; from then on the batcher waits on SendAsync.
    /// </summary>
    private HttpResponseMessage Post(byte[] buffer, int length)
    {
        if (!_sendSynchronouslyUnsupported)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, (Uri?)null) { Content = new PooledArrayHttpContent(buffer, length) };
            try
            {
                return _httpClient.Send(request, _cts.Token);
            }
            catch (NotSupportedException)
            {
                _sendSynchronouslyUnsupported = true;
            }
        }

        using var asyncRequest = new HttpRequestMessage(HttpMethod.Post, (Uri?)null) { Content = new PooledArrayHttpContent(buffer, length) };
        return _httpClient.SendAsync(asyncRequest, _cts.Token).GetAwaiter().GetResult();
    }

    /// <summary>Takes queued batches into <paramref name="request"/> until about the request size limit. Never waits.</summary>
    private bool TakeRequest(ChannelReader<BatchPayload> reader, RequestScratch request)
    {
        int bytes = 0;
        while (bytes < _maxRequestBytes && reader.TryRead(out var batch))
        {
            Interlocked.Decrement(ref _queuedBatches);
            request.Batches.Add(batch);
            bytes += batch.Length;
        }
        return request.Batches.Count > 0;
    }

    /// <summary>
    /// Posts a stitched request. Following the OTLP/HTTP specification, 429, 502, 503 and 504 responses and
    /// transport errors are retried with exponential backoff (honouring Retry-After, at most
    /// <see cref="MaxRetryDelay"/>); any other non-2xx status is final. Shutdown cancels pending retries.
    /// Returns whether the collector accepted the request.
    /// </summary>
    private bool SendWithRetries(byte[] buffer, int length)
    {
        for (int attempt = 1; ; attempt++)
        {
            int statusCode = 0;
            string reason;
            TimeSpan? retryAfter = null;
            bool retryable;

            try
            {
                using var response = Post(buffer, length);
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

            // Signalled (true) when shutdown cancels the token.
            if (_cts.Token.WaitHandle.WaitOne(delay))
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
        _shutdown.Set();
        // Bound the drain: an unreachable collector must not stall shutdown on HTTP timeouts.
        _cts.CancelAfter(DrainTimeout);

        await _workersDone.Task.ConfigureAwait(false);

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _timerTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        _cts.Dispose();
        // _dataReady and _shutdown are left to their finalizers: a logging thread that queued a batch just before
        // the channel was completed may still signal _dataReady, and must not hit a disposed handle.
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
