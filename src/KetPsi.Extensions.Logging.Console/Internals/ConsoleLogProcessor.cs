using System.Buffers;
using System.Threading.Channels;

namespace KetPsi.Extensions.Logging.Console.Internals;

public sealed class ConsoleLogProcessor : IDisposable
{
    private readonly Channel<LogPayload> _messageQueue;
    private readonly Task _processTask;
    private readonly Stream _stdout;
    private readonly Stream _stderr;
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;

    /// <summary>How long <see cref="Dispose"/> waits for queued lines to be written before giving up.</summary>
    internal static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);


    public ConsoleLogProcessor(Stream? stdout = null, Stream? stderr = null)
    {
        // Unbounded channel ensures the main thread NEVER blocks on logging.
        // We can use CreateBounded if you prefer to drop logs under extreme backpressure.
        _messageQueue = Channel.CreateUnbounded<LogPayload>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        _stdout = stdout ?? System.Console.OpenStandardOutput();
        _stderr = stderr ?? System.Console.OpenStandardError();
        // Task.Run unwraps the async loop, so _processTask completes when the loop does (StartNew would complete at
        // the loop's first await, and Dispose would stop waiting before anything was written).
        _processTask = Task.Run(ProcessQueueAsync);
    }

    public void Enqueue(ReadOnlySpan<byte> payload, bool isErrorStream)
    {
        // Rent an exact-fit array to transit the channel
        byte[] transitBuffer = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(transitBuffer);

        var message = new LogPayload(transitBuffer, payload.Length, isErrorStream);

        if (!_messageQueue.Writer.TryWrite(message))
        {
            ArrayPool<byte>.Shared.Return(transitBuffer);
        }
    }

    private async Task ProcessQueueAsync()
    {
        var reader = _messageQueue.Reader;

        // Not cancelled by the token: Dispose completes the channel, and the loop writes every queued line before it
        // ends. The token only aborts a write that is stuck after the drain timeout.
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out LogPayload log))
            {
                try
                {
                    var stream = log.IsErrorStream ? _stderr : _stdout;
                    await stream.WriteAsync(log.RentedBuffer.AsMemory(0, log.Length), _cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Suppress console write failures (e.g., container pipe closed, or the drain timed out)
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(log.RentedBuffer);
                }
            }
        }

        try
        {
            await _stdout.FlushAsync(_cts.Token).ConfigureAwait(false);
            await _stderr.FlushAsync(_cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Nothing left to do on shutdown.
        }
    }

    /// <summary>
    /// Writes every queued line, waiting at most <see cref="DrainTimeout"/>, then closes the streams. If the output is
    /// stuck (a blocked pipe, a paused console), the pending write is cancelled so shutdown does not hang.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _messageQueue.Writer.TryComplete();
        bool drained = WaitQuietly(DrainTimeout);
        if (!drained)
        {
            _cts.Cancel();
            drained = WaitQuietly(TimeSpan.FromMilliseconds(250));
        }

        // Disposing the streams under a write that is still running could fault it in odd ways; leave them to the
        // process exit in that case.
        if (drained)
        {
            _stdout.Dispose();
            _stderr.Dispose();
            _cts.Dispose();
        }
    }

    private bool WaitQuietly(TimeSpan timeout)
    {
        try
        {
            return _processTask.Wait(timeout);
        }
        catch (AggregateException)
        {
            return true; // the loop ended (with a fault it already suppressed per line)
        }
    }
}