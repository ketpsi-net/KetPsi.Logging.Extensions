using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.Extensions.Logging;

namespace Generator;

/// <summary>
/// Providers that know nothing about KetPsi (Serilog, Application Insights, the OpenTelemetry SDK) read structured
/// values the MEL way: the state as an <c>IReadOnlyList&lt;KeyValuePair&lt;string, object?&gt;&gt;</c>.
/// </summary>
public class ForeignProviderPropertiesTests
{
    private sealed record Entry(string Message, Dictionary<string, object?> Properties, List<Dictionary<string, object?>> Scopes);

    private sealed class MelStyleProvider : ILoggerProvider, ISupportExternalScope
    {
        public readonly List<Entry> Entries = [];
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

        public ILogger CreateLogger(string categoryName) => new MelStyleLogger(this);
        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
        public void Dispose() { }

        private sealed class MelStyleLogger(MelStyleProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => provider._scopes.Push(state);
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var properties = state is IReadOnlyList<KeyValuePair<string, object?>> list
                    ? list.ToDictionary(p => p.Key, p => p.Value)
                    : [];
                var scopes = new List<Dictionary<string, object?>>();
                provider._scopes.ForEachScope((scope, acc) =>
                {
                    if (scope is IEnumerable<KeyValuePair<string, object?>> pairs) acc.Add(pairs.ToDictionary(p => p.Key, p => p.Value));
                }, scopes);
                provider.Entries.Add(new Entry(formatter(state, exception), properties, scopes));
            }
        }
    }

    private sealed record Order(int Id, string Item);

    [Fact]
    public void InterceptedCalls_ExposeNamedValuesAndTheTemplate()
    {
        var provider = new MelStyleProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(provider));
        var logger = factory.CreateLogger("Foreign");

        int orderId = 42;
        decimal amount = 12.5m;
        string card = "4111111111111111";
        var order = new Order(7, "book");
        using (logger.StartScope($"request {orderId:@RequestId}"))
        {
            logger.LogInformation($"order {orderId:@OrderId} amount {amount:@Amount:F2} card {card:@Card:mask} payload {order:@Order:json}");
        }

        var entry = Assert.Single(provider.Entries);
        Assert.Equal("order 42 amount 12.50 card ************1111 payload {\"Id\":7,\"Item\":\"book\"}", entry.Message);
        Assert.Equal(42, entry.Properties["OrderId"]);
        Assert.Equal(12.5m, entry.Properties["Amount"]);
        Assert.Equal("************1111", entry.Properties["Card"]);   // masked text, never the raw value
        Assert.Equal("{\"Id\":7,\"Item\":\"book\"}", entry.Properties["Order"]);
        Assert.Equal("order {OrderId} amount {Amount} card {Card} payload {Order}", entry.Properties["{OriginalFormat}"]);
        Assert.DoesNotContain(entry.Properties.Values, v => v is string s && s.Contains(card));

        var scope = Assert.Single(entry.Scopes);
        Assert.Equal(42, scope["RequestId"]);
    }

    [Fact]
    public void PropertyList_FollowsTheReadOnlyListContract()
    {
        var provider = new MelStyleProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(provider));
        IReadOnlyList<KeyValuePair<string, object?>>? captured = null;
        var logger = new CapturingLogger(s => captured = s);

        int a = 1;
        logger.LogInformation($"a {a:@A}");

        Assert.NotNull(captured);
        Assert.Equal(2, captured!.Count);
        Assert.Equal(["A", "{OriginalFormat}"], captured.Select(p => p.Key));
        Assert.Throws<ArgumentOutOfRangeException>(() => captured[2]);
    }

    private sealed class CapturingLogger(Action<IReadOnlyList<KeyValuePair<string, object?>>> capture) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is IReadOnlyList<KeyValuePair<string, object?>> list) capture(list);
        }
    }
}
