namespace KetPsi.Extensions.Logging.OpenTelemetry.Internals;

/// <summary>Validates the configured OTLP/HTTP endpoint and completes a base URL with the logs path.</summary>
internal static class OtlpEndpoint
{
    /// <summary>The OTLP/HTTP logs path, appended to a base URL as the OpenTelemetry specification describes.</summary>
    public const string LogsPath = "/v1/logs";

    /// <summary>
    /// Returns the URL export requests are posted to. A URL without a path (<c>http://collector:4318</c>) gets
    /// <see cref="LogsPath"/>; a URL with a path is used as given, for collectors behind a custom route.
    /// </summary>
    /// <exception cref="InvalidOperationException">The endpoint is not an absolute http or https URL.</exception>
    public static Uri Resolve(string? endpoint)
    {
        string value = endpoint?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.Host.Length == 0)
        {
            throw new InvalidOperationException(
                $"The OTLP endpoint '{value}' is not an absolute http or https URL. Use a URL such as http://localhost:4318 or http://localhost:4318/v1/logs (UseEndpoint, or Logging:OpenTelemetry:Endpoint).");
        }

        if (uri.AbsolutePath is "" or "/")
            uri = new UriBuilder(uri) { Path = LogsPath }.Uri;

        return uri;
    }
}
