using System.Globalization;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Configuration;
using Microsoft.Extensions.Options;

namespace KetPsi.Extensions.Logging.OpenTelemetry.Internals;

/// <summary>Configuration keys under <c>Logging:OpenTelemetry</c>.</summary>
internal static class KetPsiOtlpConfigurationKeys
{
    public const string Endpoint = "Endpoint";
    public const string QueueCapacity = "QueueCapacity";
    public const string IncludeFormattedMessage = "IncludeFormattedMessage";
    public const string Resources = "Resources";
    public const string Headers = "Headers";
    public const string Timeout = "Timeout";
}

/// <summary>The standard OpenTelemetry exporter environment variables this exporter honours.</summary>
internal static class OtlpEnvironmentVariables
{
    public const string Headers = "OTEL_EXPORTER_OTLP_HEADERS";
    public const string LogsHeaders = "OTEL_EXPORTER_OTLP_LOGS_HEADERS";
    public const string Timeout = "OTEL_EXPORTER_OTLP_TIMEOUT";
    public const string LogsTimeout = "OTEL_EXPORTER_OTLP_LOGS_TIMEOUT";

    /// <summary>
    /// Parses the specification's header list, <c>name1=value1,name2=value2</c>, with URL-encoded values. Entries
    /// without a name or an <c>=</c> are skipped.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string>> ParseHeaders(string? list)
    {
        if (string.IsNullOrWhiteSpace(list)) yield break;

        foreach (string entry in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int separator = entry.IndexOf('=');
            if (separator <= 0) continue;
            string name = entry[..separator].Trim();
            if (name.Length == 0) continue;
            yield return new(name, Uri.UnescapeDataString(entry[(separator + 1)..].Trim()));
        }
    }
}

/// <summary>
/// Reads <see cref="KetPsiOtlpOptions"/> from the provider's configuration section (<c>Logging:OpenTelemetry</c>,
/// or the provider's full type name) explicitly. The reflection-based ConfigurationBinder used before silently
/// bound nothing under NativeAOT, so an endpoint set in appsettings.json was ignored and logs went to the default.
/// </summary>
/// <remarks>
/// Headers and the timeout can also come from the standard <c>OTEL_EXPORTER_OTLP_*</c> environment variables;
/// configuration overrides them, and the code-first builder overrides both.
/// </remarks>
internal sealed class KetPsiOtlpOptionsSetup(
    ILoggerProviderConfiguration<ZeroAllocOtlpLoggerProvider> providerConfiguration,
    Func<string, string?>? environment = null)
    : IConfigureOptions<KetPsiOtlpOptions>
{
    private readonly Func<string, string?> _environment = environment ?? Environment.GetEnvironmentVariable;

    public void Configure(KetPsiOtlpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        IConfiguration section = providerConfiguration.Configuration;

        // Environment first (the generic variable, then the logs-specific one), so configuration can override it.
        foreach (string variable in (string[])[OtlpEnvironmentVariables.Headers, OtlpEnvironmentVariables.LogsHeaders])
            foreach (var header in OtlpEnvironmentVariables.ParseHeaders(_environment(variable)))
                options.Headers[header.Key] = header.Value;

        foreach (string variable in (string[])[OtlpEnvironmentVariables.Timeout, OtlpEnvironmentVariables.LogsTimeout])
            if (int.TryParse(_environment(variable), NumberStyles.Integer, CultureInfo.InvariantCulture, out int milliseconds) && milliseconds > 0)
                options.Timeout = TimeSpan.FromMilliseconds(milliseconds);

        foreach (var header in section.GetSection(KetPsiOtlpConfigurationKeys.Headers).GetChildren())
        {
            if (header.Value is { } value)
                options.Headers[header.Key] = value;
        }

        // Milliseconds like OTEL_EXPORTER_OTLP_TIMEOUT, or a TimeSpan ("00:00:30").
        string? timeout = section[KetPsiOtlpConfigurationKeys.Timeout];
        if (int.TryParse(timeout, NumberStyles.Integer, CultureInfo.InvariantCulture, out int timeoutMilliseconds) && timeoutMilliseconds > 0)
            options.Timeout = TimeSpan.FromMilliseconds(timeoutMilliseconds);
        else if (TimeSpan.TryParse(timeout, CultureInfo.InvariantCulture, out var timeoutSpan) && timeoutSpan > TimeSpan.Zero)
            options.Timeout = timeoutSpan;

        if (section[KetPsiOtlpConfigurationKeys.Endpoint] is { Length: > 0 } endpoint)
            options.Endpoint = endpoint;

        if (int.TryParse(section[KetPsiOtlpConfigurationKeys.QueueCapacity], NumberStyles.Integer, CultureInfo.InvariantCulture, out var queueCapacity)
            && queueCapacity > 0)
            options.QueueCapacity = queueCapacity;

        if (bool.TryParse(section[KetPsiOtlpConfigurationKeys.IncludeFormattedMessage], out var includeFormattedMessage))
            options.IncludeFormattedMessage = includeFormattedMessage;

        foreach (var resource in section.GetSection(KetPsiOtlpConfigurationKeys.Resources).GetChildren())
        {
            if (resource.Value is { } value)
                options.Resources[resource.Key] = value;
        }
    }
}
