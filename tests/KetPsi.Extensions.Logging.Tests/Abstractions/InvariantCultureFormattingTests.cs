using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using KetPsi.Extensions.Logging.Abstractions;
using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.Logging;

using OpenTelemetry;

namespace Abstractions;

/// <summary>Values are formatted with the invariant culture, like MEL, whatever the current (request) culture is.</summary>
public class InvariantCultureFormattingTests
{
    private static T InCulture<T>(string culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return action();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static string Format<T>(T value, string? format = null)
    {
        var writer = new ArrayBufferWriter<byte>();
        LogValueFormatter.FormatTo(in value, writer, format);
        return Encoding.UTF8.GetString(writer.WrittenSpan);
    }

    private static string TryFormatChars<T>(T value, string? format = null)
    {
        Span<char> buffer = stackalloc char[128];
        Assert.True(LogValueFormatter.TryFormat(in value, buffer, out int written, format));
        return buffer[..written].ToString();
    }

    /// <summary>A reference type that is IFormattable but not span-formattable, so it takes the ToString fallback.</summary>
    private sealed class Money(decimal amount) : IFormattable
    {
        public string ToString(string? format, IFormatProvider? provider) => amount.ToString(format, provider);
        public override string ToString() => amount.ToString(CultureInfo.CurrentCulture);
    }

    private readonly struct UnregisteredAmount(double value) : ISpanFormattable
    {
        public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
            => value.TryFormat(destination, out charsWritten, format, provider);
        public string ToString(string? format, IFormatProvider? provider) => value.ToString(format, provider);
    }

    [Fact]
    public void BuiltInAndFallbackFormatters_IgnoreTheCurrentCulture()
    {
        var results = InCulture("de-DE", () => new[]
        {
            Format(1234.5),
            Format(1234.5m, "N2"),
            Format((double?)0.25),
            Format(new DateTime(2026, 3, 4, 5, 6, 7)),
            Format(new Money(9.75m)),
            Format(new UnregisteredAmount(1.5)),
            TryFormatChars(1234.5),
            TryFormatChars(new Money(9.75m)),
            TryFormatChars(new UnregisteredAmount(1.5)),
        });

        Assert.Equal(
            ["1234.5", "1,234.50", "0.25", "03/04/2026 05:06:07", "9.75", "1.5", "1234.5", "9.75", "1.5"],
            results);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public readonly List<byte[]> Bodies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            lock (Bodies) Bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task InterceptedCalls_RenderTheSameUnderAnyCulture()
    {
        var handler = new CapturingHandler();
        var provider = new ZeroAllocOtlpLoggerProvider(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost/v1/logs") }, 16, [], includeFormattedMessage: true);
        var logger = provider.CreateLogger("Culture");

        foreach (string culture in (string[])["de-DE", "fr-FR", "en-US"])
        {
            InCulture(culture, () =>
            {
                decimal amount = 1234.5m;
                double ratio = 0.125;
                decimal secret = 9876.54m;
                logger.LogInformation($"amount {amount:@Amount:F2} ratio {ratio:@Ratio} secret {secret:@Secret:F2:mask:..2}");
                return 0;
            });
        }
        await provider.DisposeAsync();

        var records = handler.Bodies.SelectMany(b => OtlpTestDecoder.Decode(b).AllScopeLogs).SelectMany(s => s.Records).ToList();
        Assert.Equal(3, records.Count);
        Assert.All(records, r =>
        {
            Assert.Equal("amount 1234.50 ratio 0.125 secret **76.54", r.Body);
            Assert.Equal("1234.5", r.Attribute("Amount")); // attributes carry the raw value; the format applies to the body
            Assert.Equal("d:0.125", r.Attribute("Ratio"));  // a double attribute
            Assert.Equal("**76.54", r.Attribute("Secret"));
        });
    }
}
