namespace KetPsi.Extensions.Logging.OpenTelemetry
{
    public interface IZeroAllocOtlpOptionsBuilder
    {
        IZeroAllocOtlpOptionsBuilder UseEndpoint(string endpoint);

        IZeroAllocOtlpOptionsBuilder SetBatchSizeLimit(int batchSizeLimit);

        IZeroAllocOtlpOptionsBuilder ConfigureResource(Dictionary<string, string> resources);

        /// <summary>
        /// When <see langword="true"/> (default) the log body is the rendered message. When <see langword="false"/>
        /// the body is the message template, as the OpenTelemetry .NET SDK sends by default, which skips rendering
        /// the message on the calling thread (attributes still carry every value).
        /// </summary>
        IZeroAllocOtlpOptionsBuilder IncludeFormattedMessage(bool include = true);

        /// <summary>
        /// Adds an HTTP header to every export request, for example <c>Authorization</c> or a vendor API key. A header
        /// set here replaces one with the same name from configuration or <c>OTEL_EXPORTER_OTLP_HEADERS</c>.
        /// </summary>
        IZeroAllocOtlpOptionsBuilder AddHeader(string name, string value)
            => throw new NotSupportedException($"{GetType().Name} does not support {nameof(AddHeader)}.");

        /// <summary>
        /// How long one export request may take before it is abandoned and retried. Defaults to 10 seconds, as the
        /// OpenTelemetry specification recommends.
        /// </summary>
        IZeroAllocOtlpOptionsBuilder SetTimeout(TimeSpan timeout)
            => throw new NotSupportedException($"{GetType().Name} does not support {nameof(SetTimeout)}.");

        /// <summary>
        /// Configures the exporter's own <see cref="System.Net.Http.SocketsHttpHandler"/>: TLS options and client
        /// certificates (<c>SslOptions</c>), a proxy, connection limits. Called once, when the provider is created.
        /// </summary>
        IZeroAllocOtlpOptionsBuilder ConfigureHttpHandler(Action<System.Net.Http.SocketsHttpHandler> configure)
            => throw new NotSupportedException($"{GetType().Name} does not support {nameof(ConfigureHttpHandler)}.");
    }
    internal class ZeroAllocOtlpOptionsBuilder : IZeroAllocOtlpOptionsBuilder
    {
        private ZeroAllocOtlpOptions _options = new();
        private Dictionary<string, string> _resources = new();

        private void AddResource(string key, string? value)
        {
            // Empty keys become resource.attributes[""] which Elasticsearch rejects.
            if (string.IsNullOrWhiteSpace(key))
                return;

            if (_resources.ContainsKey(key))
                return;

            _resources.Add(key, value ?? string.Empty);
        }

        private void AddDefaultResources()
        {
            AddResource("telemetry.sdk.name", "opentelemetry");
            AddResource("telemetry.sdk.language", "dotnet");
            AddResource("telemetry.sdk.version", "1.0.0");
            AddResource("data_stream.type", "logs");
        }

        public IZeroAllocOtlpOptionsBuilder ConfigureResource(Dictionary<string, string> resources)
        {
            if (resources is null)
                return this;

            foreach (var kv in resources)
            {
                AddResource(kv.Key, kv.Value);
            }
            return this;
        }

        public IZeroAllocOtlpOptionsBuilder SetBatchSizeLimit(int batchSizeLimit)
        {
            _options.BatchSizeLimit = batchSizeLimit;
            return this;
        }

        public IZeroAllocOtlpOptionsBuilder IncludeFormattedMessage(bool include = true)
        {
            _options.IncludeFormattedMessage = include;
            return this;
        }

        public IZeroAllocOtlpOptionsBuilder UseEndpoint(string endpoint)
        {
            _options.Endpoint = endpoint;
            return this;
        }

        public IZeroAllocOtlpOptionsBuilder AddHeader(string name, string value)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(value);
            _options.Headers[name] = value;
            return this;
        }

        public IZeroAllocOtlpOptionsBuilder SetTimeout(TimeSpan timeout)
        {
            if (timeout <= TimeSpan.Zero && timeout != System.Threading.Timeout.InfiniteTimeSpan)
                throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The export timeout must be positive.");
            _options.Timeout = timeout;
            return this;
        }

        public IZeroAllocOtlpOptionsBuilder ConfigureHttpHandler(Action<System.Net.Http.SocketsHttpHandler> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            _options.ConfigureHttpHandler += configure;
            return this;
        }

        internal ZeroAllocOtlpOptions Build()
        {
            AddDefaultResources();
            var otlpResourceBuilder = new OtlpResourceBuilder(Math.Max(4096, _resources.Count * 64));
            foreach (var item in _resources)
            {
                otlpResourceBuilder.AddAttribute(item.Key, item.Value);
            }
            otlpResourceBuilder.Build();

            _options.Resources = otlpResourceBuilder.ResourceBytes;
            return _options;
        }
    }
    internal class ZeroAllocOtlpOptions()
    {
        public string? Endpoint { get; set; }
        public int BatchSizeLimit { get; set; }

        /// <summary>Null when not set in code (the appsettings value, or the default, applies).</summary>
        public bool? IncludeFormattedMessage { get; set; }

        public byte[] Resources { get; set; } = [];

        /// <summary>Headers set in code; they override headers from configuration and the environment.</summary>
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Null when not set in code.</summary>
        public TimeSpan? Timeout { get; set; }

        public Action<System.Net.Http.SocketsHttpHandler>? ConfigureHttpHandler { get; set; }
    }
}
