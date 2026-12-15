namespace KetPsi.Extensions.Logging.OpenTelemetry.Internals
{
    /// <summary>
    /// One batch buffer. Standard-size buffers are recycled by <see cref="OtlpBatcher"/> (reset and reused),
    /// so neither this object nor its array is allocated per batch once the batcher is warm.
    /// </summary>
    internal sealed class BufferState(int capacity, bool pooled = false)
    {
        public byte[] Array = System.Buffers.ArrayPool<byte>.Shared.Rent(capacity);
        public int BytesWritten;

        // Writers that reserved space but have not committed (low bits) plus the retired flag, in one word. Changing
        // both with one atomic operation means exactly one thread sees the buffer become "retired with no writers"
        // and dispatches it. With separate fields, a committer could read "retired" for one lifetime of a recycled
        // buffer and then claim it in the next, dispatching a buffer that was active again.
        private const int RetiredFlag = 1 << 30;
        private const int WriterMask = RetiredFlag - 1;
        private int _state;

        /// <summary>Writers that reserved space in this buffer and have not committed yet (diagnostics and tests).</summary>
        public int PendingWriters => Volatile.Read(ref _state) & WriterMask;

        /// <summary>Whether the buffer stopped taking new records (diagnostics and tests).</summary>
        public bool IsRetired => (Volatile.Read(ref _state) & RetiredFlag) != 0;

        /// <summary>Registers a writer (caller holds the batcher's lock, and the buffer is active).</summary>
        public void AddWriter() => Interlocked.Increment(ref _state);

        /// <summary>
        /// Unregisters a writer. Returns true when this was the last writer of a retired buffer: the caller then owns
        /// the buffer and must dispatch it.
        /// </summary>
        public bool RemoveWriter() => Interlocked.Decrement(ref _state) == RetiredFlag;

        /// <summary>
        /// Marks the buffer retired. Returns true when it had no pending writers: the caller then owns the buffer and
        /// must dispatch it. Otherwise the last <see cref="RemoveWriter"/> does.
        /// </summary>
        public bool Retire() => Interlocked.Or(ref _state, RetiredFlag) == 0;

        /// <summary>Whether the batcher keeps this buffer for reuse (standard capacity) or releases it after use.</summary>
        public bool Pooled { get; } = pooled;

        /// <summary>Segments one buffer can hold before a category change has to retire it.</summary>
        public const int MaxSegments = 128;

        /// <summary>
        /// Runs of consecutive records from one logger category. Each segment starts at
        /// <see cref="SegmentStarts"/>[i] and ends where the next one starts (the last one at
        /// <see cref="BytesWritten"/>); <see cref="SegmentScopes"/>[i] is its cached InstrumentationScope envelope
        /// (scope.name = category). Records from several categories share a buffer, and the batcher groups the
        /// segments into one ScopeLogs per category when it sends the buffer. The arrays are allocated once per
        /// buffer, so starting a segment never allocates.
        /// </summary>
        public readonly int[] SegmentStarts = new int[MaxSegments];

        /// <inheritdoc cref="SegmentStarts"/>
        public readonly byte[]?[] SegmentScopes = new byte[]?[MaxSegments];

        public int SegmentCount;

        /// <summary>The scope envelope of the segment being written, or null before the first record.</summary>
        public byte[]? CurrentScope => SegmentCount == 0 ? null : SegmentScopes[SegmentCount - 1];

        /// <summary>Starts a segment at the current write position (caller holds the batcher's lock).</summary>
        public void StartSegment(byte[] scopeBytes)
        {
            SegmentStarts[SegmentCount] = BytesWritten;
            SegmentScopes[SegmentCount] = scopeBytes;
            SegmentCount++;
        }

        public void Reset()
        {
            BytesWritten = 0;
            Volatile.Write(ref _state, 0);
            SegmentCount = 0;
        }

        public void Release()
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(Array);
            Array = [];
        }
    }
}
