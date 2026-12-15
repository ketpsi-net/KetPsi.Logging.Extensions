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
        public int PendingWriters;
        public volatile bool IsRetired;

        /// <summary>Set atomically when the buffer is handed to the export queue (guards double dispatch).</summary>
        public int Dispatched;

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
            PendingWriters = 0;
            IsRetired = false;
            Dispatched = 0;
            SegmentCount = 0;
        }

        public void Release()
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(Array);
            Array = [];
        }
    }
}
