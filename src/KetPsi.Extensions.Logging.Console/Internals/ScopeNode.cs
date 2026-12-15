﻿namespace KetPsi.Extensions.Logging.Console.Internals;

/// <summary>
/// One active logging scope: its text, rendered to UTF-8 once, and a link to the enclosing scope.
/// </summary>
/// <remarks>
/// Nodes are immutable and never reused. A disposed node can still be reachable: an <see cref="ExecutionContext"/>
/// captured inside the scope (<c>Task.Run</c>, timers) or a child scope keeps pointing at it. Reusing it would show
/// another request's scope text there, and could make a node its own ancestor. This matches
/// Microsoft.Extensions.Logging's own scope provider.
/// </remarks>
internal sealed class ScopeNode : IDisposable
{
    private int _isDisposed;

    public ScopeNode(ScopeNode? parent, byte[] text)
    {
        Parent = parent;
        Text = text;
        Depth = parent is null ? 1 : parent.Depth + 1;
    }

    public ScopeNode? Parent { get; }

    /// <summary>The rendered scope text (UTF-8).</summary>
    public byte[] Text { get; }

    /// <summary>Number of scopes in the chain ending at this node, this one included.</summary>
    public int Depth { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) == 0)
        {
            ScopeContext.Current = Parent;
        }
    }
}

internal static class ScopeContext
{
    /// <summary>Scopes nested deeper than this are left out of the output, outermost first.</summary>
    internal const int MaxRenderedDepth = 256;

    // Preserves scope hierarchy across async/await boundaries
    private static readonly AsyncLocal<ScopeNode?> s_current = new();

    [ThreadStatic]
    private static ScopeNode?[]? t_chain;

    public static ScopeNode? Current
    {
        get => s_current.Value;
        set => s_current.Value = value;
    }

    /// <summary>
    /// Fills a per-thread array with the current scopes, outermost first (at most <see cref="MaxRenderedDepth"/>,
    /// keeping the innermost), and returns it, or null when there is no scope. Walking the chain iteratively keeps
    /// deep nesting from overflowing the stack. Pass the array to <see cref="ReturnChain"/> once written.
    /// </summary>
    public static ScopeNode?[]? RentChain(out int count)
    {
        var node = Current;
        if (node is null)
        {
            count = 0;
            return null;
        }

        count = Math.Min(node.Depth, MaxRenderedDepth);

        // Take ownership, so a log written while the chain is in use cannot overwrite it.
        var chain = t_chain;
        t_chain = null;
        if (chain is null || chain.Length < count)
            chain = new ScopeNode?[Math.Max(count, 16)];

        for (int i = count - 1; i >= 0; i--)
        {
            chain[i] = node;
            node = node!.Parent;
        }
        return chain;
    }

    /// <summary>Clears the references, so disposed scopes are not kept alive, and keeps the array for reuse.</summary>
    public static void ReturnChain(ScopeNode?[] chain, int count)
    {
        Array.Clear(chain, 0, count);
        t_chain = chain;
    }
}
