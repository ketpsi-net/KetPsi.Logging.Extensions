using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using Console.Formatters;

using KetPsi.Extensions.Logging.Console.Internals;
using KetPsi.Extensions.Logging.Console.Internals.Formatters;
using KetPsi.Extensions.Logging.Console.Internals.ZeroAllocLogger;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

namespace Console;

public sealed class ConsoleScopeTests : IDisposable
{
    private readonly ConsoleLogProcessor _processor = new(Stream.Null, Stream.Null);
    private readonly SimpleConsoleFormatter _simple = new(new TestOptionsMonitor(new ZeroAllocConsoleFormatterOptions
    {
        IncludeScopes = true,
        SingleLine = true,
        ColorBehavior = LoggerColorBehavior.Disabled,
        TimestampFormat = null,
    }));

    private readonly ZeroAllocationConsoleLogger _logger;

    public ConsoleScopeTests()
    {
        ScopeContext.Current = null;
        _logger = new ZeroAllocationConsoleLogger("Cat", _processor, _simple, null);
    }

    public void Dispose()
    {
        ScopeContext.Current = null;
        _processor.Dispose();
    }

    private string Render()
    {
        var buffer = new ArrayBufferWriter<byte>();
        _simple.Format(buffer, "Cat", LogLevel.Information, default, "msg", null, static (s, _) => s);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>The current chain, innermost first; fails instead of looping forever when there is a cycle.</summary>
    private static string[] Chain()
    {
        var texts = new System.Collections.Generic.List<string>();
        for (var node = ScopeContext.Current; node != null; node = node.Parent)
        {
            Assert.True(texts.Count < 1000, "The scope chain has a cycle.");
            texts.Add(Encoding.UTF8.GetString(node.Text));
        }
        return [.. texts];
    }

    [Fact]
    public void NestedScopes_RenderOutermostFirst()
    {
        using (_logger.BeginScope("outer"))
        using (_logger.BeginScope("inner"))
        {
            Assert.Equal("info: => outer => inner  msg\n", Render());
        }

        Assert.Null(ScopeContext.Current);
    }

    [Fact]
    public void OutOfOrderDispose_NeverMakesAScopeItsOwnAncestor()
    {
        var a = _logger.BeginScope("a")!;
        var b = _logger.BeginScope("b")!;
        a.Dispose();
        b.Dispose(); // restores b's parent, the already-disposed "a", as Microsoft's scope provider does

        using (_logger.BeginScope("c"))
        {
            Assert.Equal(["c", "a"], Chain());
            Assert.Equal("info: => a => c  msg\n", Render());
        }
    }

    [Fact]
    public void DoubleDispose_DoesNotCorruptTheScopeChain()
    {
        using (_logger.BeginScope("outer"))
        {
            var inner = _logger.BeginScope("inner")!;
            inner.Dispose();
            inner.Dispose();

            using (_logger.BeginScope("next"))
            {
                Assert.Equal(["next", "outer"], Chain());
            }
        }
    }

    [Fact]
    public async Task BackgroundWork_KeepsItsOwnScope_AfterTheScopeIsDisposed()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> background;

        using (_logger.BeginScope("request-A"))
        {
            background = Task.Run(async () =>
            {
                await gate.Task;
                return Render();
            });
        }

        string seen;
        using (_logger.BeginScope("request-B"))
        {
            gate.SetResult();
            seen = await background;
        }

        Assert.Equal("info: => request-A  msg\n", seen);
    }

    [Fact]
    public void DeepNesting_RendersTheInnermostScopes_WithoutRecursion()
    {
        var scopes = Enumerable.Range(0, ScopeContext.MaxRenderedDepth + 44)
            .Select(i => _logger.BeginScope($"s{i}")!)
            .ToList();

        string line = Render();

        Assert.Equal(ScopeContext.MaxRenderedDepth, line.Split("=> ").Length - 1);
        Assert.DoesNotContain("=> s43 ", line);
        Assert.Contains("=> s44 ", line);
        Assert.EndsWith($"=> s{ScopeContext.MaxRenderedDepth + 43}  msg\n", line);

        for (int i = scopes.Count - 1; i >= 0; i--) scopes[i].Dispose();
        Assert.Null(ScopeContext.Current);
    }

    [Fact]
    public void JsonFormatter_WritesScopesOutermostFirst()
    {
        using (_logger.BeginScope("outer"))
        using (_logger.BeginScope("inner"))
        {
            var buffer = new ArrayBufferWriter<byte>();
            new JsonConsoleFormatter().Format(buffer, "Cat", LogLevel.Information, default, "msg", null, static (s, _) => s);

            using var json = JsonDocument.Parse(buffer.WrittenMemory);
            var scopes = json.RootElement.GetProperty("Scopes").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Equal(["outer", "inner"], scopes);
        }
    }

    [Fact]
    public void StructuredScope_IsRenderedOnce_AtBeginScope()
    {
        int orderId = 42;
        using (_logger.StartScope($"Order {orderId:@OrderId}"))
        {
            Assert.Equal("info: => Order 42  msg\n", Render());
        }
    }
}
