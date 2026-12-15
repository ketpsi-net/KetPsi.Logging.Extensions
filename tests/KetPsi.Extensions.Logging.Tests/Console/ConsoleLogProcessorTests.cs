using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using KetPsi.Extensions.Logging.Console.Internals;

namespace Console;

public class ConsoleLogProcessorTests
{
    /// <summary>An output that takes a while per write, like a slow terminal or a busy pipe.</summary>
    private sealed class SlowStream(int delayMilliseconds) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delayMilliseconds, cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    /// <summary>An output whose writes never complete, like a console paused by a text selection.</summary>
    private sealed class StuckStream : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private static void Enqueue(ConsoleLogProcessor processor, string text, bool error = false)
        => processor.Enqueue(Encoding.UTF8.GetBytes(text), error);

    private static string[] Lines(MemoryStream stream)
        => Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void Dispose_WritesEveryQueuedLine_InOrder()
    {
        var stdout = new MemoryStream();
        var processor = new ConsoleLogProcessor(stdout, new MemoryStream());

        for (int i = 0; i < 10_000; i++) Enqueue(processor, $"line {i}\n");
        processor.Dispose();

        Assert.Equal(Enumerable.Range(0, 10_000).Select(i => $"line {i}"), Lines(stdout));
    }

    [Fact]
    public void Dispose_WaitsForASlowOutput()
    {
        var stdout = new SlowStream(2);
        var processor = new ConsoleLogProcessor(stdout, new MemoryStream());

        for (int i = 0; i < 100; i++) Enqueue(processor, $"line {i}\n");
        processor.Dispose();

        Assert.Equal(100, Lines(stdout).Length);
    }

    [Fact]
    public void Dispose_DoesNotHang_WhenTheOutputIsStuck()
    {
        var processor = new ConsoleLogProcessor(new StuckStream(), new MemoryStream());
        Enqueue(processor, "never written\n");

        var watch = Stopwatch.StartNew();
        processor.Dispose();

        Assert.True(watch.Elapsed < ConsoleLogProcessor.DrainTimeout + TimeSpan.FromSeconds(2), $"Dispose took {watch.Elapsed}.");
    }

    [Fact]
    public void ErrorLines_GoToTheErrorStream()
    {
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        var processor = new ConsoleLogProcessor(stdout, stderr);

        Enqueue(processor, "info\n");
        Enqueue(processor, "fail\n", error: true);
        processor.Dispose();

        Assert.Equal(["info"], Lines(stdout));
        Assert.Equal(["fail"], Lines(stderr));
    }

    [Fact]
    public void Dispose_IsIdempotent_AndLaterLinesAreIgnored()
    {
        var stdout = new MemoryStream();
        var processor = new ConsoleLogProcessor(stdout, new MemoryStream());

        Enqueue(processor, "before\n");
        processor.Dispose();
        processor.Dispose();
        Enqueue(processor, "after\n");

        Assert.Equal(["before"], Lines(stdout));
    }
}
