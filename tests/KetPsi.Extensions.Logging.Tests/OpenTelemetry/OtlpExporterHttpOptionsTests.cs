using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;

using KetPsi.Extensions.Logging.OpenTelemetry;
using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Configuration;

namespace OpenTelemetry;

/// <summary>Headers (authentication), the request timeout and the HTTP handler of the exporter can be configured.</summary>
public class OtlpExporterHttpOptionsTests
{
    private static ServiceProvider Build(
        Func<IZeroAllocOtlpOptionsBuilder, IZeroAllocOtlpOptionsBuilder> configure, Dictionary<string, string?>? settings = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddConfiguration(configuration.GetSection("Logging")).AddZeroAllocOtlp(configure));
        return services.BuildServiceProvider();
    }

    private static ZeroAllocOtlpLoggerProvider Provider(ServiceProvider services)
        => services.GetServices<ILoggerProvider>().OfType<ZeroAllocOtlpLoggerProvider>().Single();

    private static KetPsiOtlpOptions Configure(Dictionary<string, string?> settings, Dictionary<string, string> environment)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddConfiguration(configuration.GetSection("Logging")).AddZeroAllocOtlp());
        using var provider = services.BuildServiceProvider();

        var setup = new KetPsiOtlpOptionsSetup(
            provider.GetRequiredService<ILoggerProviderConfiguration<ZeroAllocOtlpLoggerProvider>>(),
            name => environment.TryGetValue(name, out var value) ? value : null);
        var options = new KetPsiOtlpOptions();
        setup.Configure(options);
        return options;
    }

    [Fact]
    public void Timeout_DefaultsToTenSeconds()
    {
        using var services = Build(o => o);

        Assert.Equal(TimeSpan.FromSeconds(10), Provider(services).Batcher.HttpClient.Timeout);
    }

    [Fact]
    public void Timeout_FromCode_OverridesConfiguration()
    {
        using var services = Build(o => o.SetTimeout(TimeSpan.FromSeconds(3)), new() { ["Logging:OpenTelemetry:Timeout"] = "20000" });

        Assert.Equal(TimeSpan.FromSeconds(3), Provider(services).Batcher.HttpClient.Timeout);
    }

    [Theory]
    [InlineData("2500", 2500)]
    [InlineData("00:00:30", 30_000)]
    public void Timeout_FromConfiguration_AcceptsMillisecondsOrATimeSpan(string value, int expectedMilliseconds)
    {
        var options = Configure(new() { ["Logging:OpenTelemetry:Timeout"] = value }, []);

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds), options.Timeout);
    }

    [Fact]
    public void TimeoutAndHeaders_FromTheEnvironment_AreOverriddenByConfiguration()
    {
        var options = Configure(
            new()
            {
                ["Logging:OpenTelemetry:Headers:x-tenant"] = "from-config",
            },
            new()
            {
                ["OTEL_EXPORTER_OTLP_HEADERS"] = "Authorization=Bearer%20abc, x-tenant = from-env ,broken,=novalue",
                ["OTEL_EXPORTER_OTLP_LOGS_HEADERS"] = "x-logs=1",
                ["OTEL_EXPORTER_OTLP_TIMEOUT"] = "1500",
            });

        Assert.Equal("Bearer abc", options.Headers["authorization"]);
        Assert.Equal("from-config", options.Headers["x-tenant"]);
        Assert.Equal("1", options.Headers["x-logs"]);
        Assert.Equal(3, options.Headers.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), options.Timeout);
    }

    [Fact]
    public void LogsSpecificEnvironmentVariables_WinOverTheGenericOnes()
    {
        var options = Configure([], new()
        {
            ["OTEL_EXPORTER_OTLP_HEADERS"] = "x-key=generic",
            ["OTEL_EXPORTER_OTLP_LOGS_HEADERS"] = "x-key=logs",
            ["OTEL_EXPORTER_OTLP_TIMEOUT"] = "1000",
            ["OTEL_EXPORTER_OTLP_LOGS_TIMEOUT"] = "2000",
        });

        Assert.Equal("logs", options.Headers["x-key"]);
        Assert.Equal(TimeSpan.FromSeconds(2), options.Timeout);
    }

    [Fact]
    public void ConfigureHttpHandler_RunsOnceWithTheExportersHandler()
    {
        int calls = 0;
        using var services = Build(o => o.ConfigureHttpHandler(h =>
        {
            calls++;
            h.MaxConnectionsPerServer = 3;
        }));

        _ = Provider(services);
        _ = Provider(services);

        Assert.Equal(1, calls);
    }

    [Fact]
    public void InvalidOptions_AreRejected()
    {
        var builder = (IZeroAllocOtlpOptionsBuilder)new ZeroAllocOtlpOptionsBuilder();

        Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetTimeout(TimeSpan.Zero));
        Assert.ThrowsAny<ArgumentException>(() => builder.AddHeader(" ", "value"));

        using var services = Build(o => o.AddHeader("Content-Type", "text/plain"));
        var error = Assert.Throws<InvalidOperationException>(() => Provider(services));
        Assert.Contains("Content-Type", error.Message);
    }

    [Fact]
    public async Task Headers_ReachTheCollector_WithCodeOverridingConfiguration()
    {
        int port;
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }
        string url = $"http://127.0.0.1:{port}/v1/logs/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(url);
        listener.Start();

        var received = new ConcurrentQueue<WebHeaderCollection>();
        var serve = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            received.Enqueue((WebHeaderCollection)context.Request.Headers);
            context.Response.StatusCode = 200;
            context.Response.Close();
        });

        using (var services = Build(
            o => o.UseEndpoint(url.TrimEnd('/')).AddHeader("Authorization", "Bearer from-code").AddHeader("x-api-key", "k1"),
            new()
            {
                ["Logging:OpenTelemetry:Headers:Authorization"] = "Bearer from-config",
                ["Logging:OpenTelemetry:Headers:x-tenant"] = "t1",
            }))
        {
            int id = 1;
            services.GetRequiredService<ILoggerFactory>().CreateLogger("Auth").LogInformation($"authenticated {id:@Id}");
        }

        await serve.WaitAsync(TimeSpan.FromSeconds(10));
        var headers = Assert.Single(received);
        Assert.Equal("Bearer from-code", headers["Authorization"]);
        Assert.Equal("k1", headers["x-api-key"]);
        Assert.Equal("t1", headers["x-tenant"]);
        Assert.Equal("application/x-protobuf", headers["Content-Type"]);
    }
}
