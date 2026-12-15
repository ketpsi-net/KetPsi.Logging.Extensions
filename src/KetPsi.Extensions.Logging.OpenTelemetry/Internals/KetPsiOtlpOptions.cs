namespace KetPsi.Extensions.Logging.OpenTelemetry.Internals
{
    internal sealed class KetPsiOtlpOptions
    {
        /// <summary>
        /// The destination endpoint for the OpenTelemetry Collector.
        /// Defaults to the standard local gRPC/HTTP port.
        /// </summary>
        public string Endpoint { get; set; } = "http://localhost:4318/v1/logs";

        /// <summary>
        /// The maximum number of 64KB buffers that can be queued before the lock-free channel blocks.
        /// </summary>
        public int QueueCapacity { get; set; } = 1024;

        public Dictionary<string, string> Resources { get; set; } = [];

        /// <summary>Rendered message (true) or message template (false) as the log body.</summary>
        public bool IncludeFormattedMessage { get; set; } = true;

        /// <summary>HTTP headers sent with every export request (from the environment, then configuration).</summary>
        public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>How long one export request may take. The OpenTelemetry specification's default is 10 seconds.</summary>
        public TimeSpan Timeout { get; set; } = DefaultTimeout;

        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    }
}
