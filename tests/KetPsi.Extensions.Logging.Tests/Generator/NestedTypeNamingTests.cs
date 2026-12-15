using System.Linq;

namespace Generator;

/// <summary>Generated code names value types from namespace scope, so it must not name types it cannot reach.</summary>
public class NestedTypeNamingTests
{
    [Fact]
    public void EnumNestedInAGenericType_DoesNotProduceUncompilableCode()
    {
        var result = GeneratorHarness.Run("""
            using Microsoft.Extensions.Logging;

            public class Cache<T>
            {
                public enum State { Cold, Warm }

                public void Report(ILogger logger)
                {
                    var state = State.Warm;
                    logger.LogInformation($"cache is {state:@State}");
                }
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.NotEmpty(result.GeneratorDiagnostics); // reported instead of generated
    }

    [Fact]
    public void ClassNestedInAGenericType_IsLoggedAsObject()
    {
        var result = GeneratorHarness.Run("""
            using Microsoft.Extensions.Logging;

            public class Cache<T>
            {
                public sealed class Entry { }

                public void Report(ILogger logger)
                {
                    var entry = new Entry();
                    logger.LogInformation($"entry {entry:@Entry}");
                }
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Contains(result.GeneratedSources, s => s.Contains("LogParameter<object>"));
    }

    [Fact]
    public void StructNestedInAFileLocalType_DoesNotProduceUncompilableCode()
    {
        var result = GeneratorHarness.Run("""
            using Microsoft.Extensions.Logging;

            file class Outer
            {
                public struct Point { public int X; }

                public static void Report(ILogger logger)
                {
                    var point = new Point();
                    logger.LogInformation($"point {point:@Point}");
                }
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.NotEmpty(result.GeneratorDiagnostics);
    }

    [Fact]
    public void ClosedGenericNestedType_IsStillNamedExactly()
    {
        var result = GeneratorHarness.Run("""
            using Microsoft.Extensions.Logging;

            public class Cache<T>
            {
                public enum State { Cold, Warm }
            }

            public static class Reporter
            {
                public static void Report(ILogger logger)
                {
                    var state = Cache<int>.State.Warm;
                    logger.LogInformation($"cache is {state:@State}");
                }
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Contains(result.GeneratedSources, s => s.Contains("global::Cache<int>.State"));
    }
}
