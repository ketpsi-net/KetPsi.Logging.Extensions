using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Configuration;
using Microsoft.Extensions.Options;

namespace KetPsi.Extensions.Logging.OpenTelemetry
{
    public static class OpenTelemetryLoggerExtensions
    {
        public static ILoggingBuilder AddZeroAllocOtlp(this ILoggingBuilder builder)
        {
            return builder.AddZeroAllocOtlp(opt => opt);
        }
        public static ILoggingBuilder AddZeroAllocOtlp(this ILoggingBuilder builder, Func<IZeroAllocOtlpOptionsBuilder, IZeroAllocOtlpOptionsBuilder> options)
        {
            // 1. Ensure the logging configuration system is active. The options setup below needs
            //    ILoggerProviderConfiguration; hosts add it already, but a bare ServiceCollection/LoggerFactory does not.
            builder.AddConfiguration();

            // 2. Read the "Logging:OpenTelemetry" section explicitly (NativeAOT-safe; the reflection binder
            //    used by RegisterProviderOptions bound nothing under AOT).
            builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<KetPsiOtlpOptions>, KetPsiOtlpOptionsSetup>());

            // 4. Register the Logger Provider itself
            builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, ZeroAllocOtlpLoggerProvider>(sp =>
            {
                // Retrieve the bound configuration
                var optionsMonitor = sp.GetRequiredService<IOptionsMonitor<KetPsiOtlpOptions>>();
                var opt = optionsMonitor.CurrentValue;

                var otlpOptions = new ZeroAllocOtlpOptionsBuilder();
                options?.Invoke(otlpOptions);

                // Merge resources bound from Logging:OpenTelemetry:Resources (appsettings)
                if (opt.Resources is { Count: > 0 })
                    otlpOptions.ConfigureResource(opt.Resources);

                var otlp = otlpOptions.Build();

                // Spin up an isolated HTTP pipeline. 
                // We bypass IHttpClientFactory to avoid circular DI dependencies 
                // and to guarantee this client emits zero internal logs.
                var handler = new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                    EnableMultipleHttp2Connections = true
                };
                otlp.ConfigureHttpHandler?.Invoke(handler);

                // disposeHandler: true ensures the SocketsHttpHandler is destroyed 
                // when the ZeroAllocOtlpLoggerProvider is disposed on app shutdown.
                var client = new HttpClient(handler, disposeHandler: true)
                {
                    BaseAddress = OtlpEndpoint.Resolve(string.IsNullOrEmpty(otlp.Endpoint) ? opt.Endpoint : otlp.Endpoint),
                    Timeout = otlp.Timeout ?? opt.Timeout,
                };

                // Configuration and environment headers first; headers set in code replace them by name.
                var headers = new Dictionary<string, string>(opt.Headers, StringComparer.OrdinalIgnoreCase);
                foreach (var header in otlp.Headers)
                    headers[header.Key] = header.Value;
                foreach (var header in headers)
                {
                    if (!client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value))
                        throw new InvalidOperationException(
                            $"The OTLP exporter header '{header.Key}' cannot be set on a request (content headers such as Content-Type are set by the exporter).");
                }

                return new ZeroAllocOtlpLoggerProvider(client, opt.QueueCapacity, otlp.Resources,
                    otlp.IncludeFormattedMessage ?? opt.IncludeFormattedMessage);
            }));

            return builder;
        }
    }
}
