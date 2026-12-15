using System;
using System.Collections.Generic;
using System.Linq;

using KetPsi.Extensions.Logging.OpenTelemetry;
using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace OpenTelemetry;

public class OtlpEndpointTests
{
    [Theory]
    [InlineData("http://collector:4318", "http://collector:4318/v1/logs")]
    [InlineData("http://collector:4318/", "http://collector:4318/v1/logs")]
    [InlineData("  https://otlp.example.com  ", "https://otlp.example.com/v1/logs")]
    [InlineData("http://collector:4318/v1/logs", "http://collector:4318/v1/logs")]
    [InlineData("https://gateway.example.com/otlp/v1/logs", "https://gateway.example.com/otlp/v1/logs")]
    [InlineData("https://gateway.example.com/ingest", "https://gateway.example.com/ingest")]
    [InlineData("http://collector:4318?tenant=a", "http://collector:4318/v1/logs?tenant=a")]
    public void Resolve_CompletesABaseUrl_AndKeepsAnExplicitPath(string endpoint, string expected)
    {
        Assert.Equal(new Uri(expected), OtlpEndpoint.Resolve(endpoint));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("collector:4318")]      // parses as scheme "collector"
    [InlineData("localhost:4318/v1/logs")]
    [InlineData("/v1/logs")]
    [InlineData("ftp://collector/v1/logs")]
    [InlineData("http//collector:4318")]
    public void Resolve_RejectsAnythingButAnAbsoluteHttpUrl(string endpoint)
    {
        var error = Assert.Throws<InvalidOperationException>(() => OtlpEndpoint.Resolve(endpoint));
        Assert.Contains("http://localhost:4318", error.Message);
    }

    private static ZeroAllocOtlpLoggerProvider Provider(Func<IZeroAllocOtlpOptionsBuilder, IZeroAllocOtlpOptionsBuilder> configure, Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddConfiguration(configuration.GetSection("Logging")).AddZeroAllocOtlp(configure));
        return services.BuildServiceProvider().GetServices<ILoggerProvider>().OfType<ZeroAllocOtlpLoggerProvider>().Single();
    }

    [Fact]
    public void ConfiguredBaseUrl_PostsToTheLogsPath()
    {
        var provider = Provider(o => o, new() { ["Logging:OpenTelemetry:Endpoint"] = "http://collector:4318" });

        Assert.Equal(new Uri("http://collector:4318/v1/logs"), provider.Batcher.HttpClient.BaseAddress);
    }

    [Fact]
    public void DefaultEndpoint_IsTheLocalCollector()
    {
        var provider = Provider(o => o, []);

        Assert.Equal(new Uri("http://localhost:4318/v1/logs"), provider.Batcher.HttpClient.BaseAddress);
    }

    [Fact]
    public void InvalidEndpoint_FailsWhenTheProviderIsCreated()
    {
        Assert.Throws<InvalidOperationException>(() => Provider(o => o.UseEndpoint("collector:4318"), []));
    }
}
