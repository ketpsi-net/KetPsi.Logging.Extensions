using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

using KetPsi.Extensions.Logging.Abstractions;
using KetPsi.Extensions.Logging.Generator;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Generator;

/// <summary>
/// Runs <see cref="ZeroAllocLoggerGenerator"/> in-process over a source snippet and returns its diagnostics plus the
/// compilation errors of the result, so generator diagnostics and uncompilable generated code can be asserted.
/// </summary>
internal static class GeneratorHarness
{
    internal sealed record Result(ImmutableArray<Diagnostic> GeneratorDiagnostics, ImmutableArray<Diagnostic> CompilationErrors, IReadOnlyList<string> GeneratedSources)
    {
        public IEnumerable<string> GeneratorIds => GeneratorDiagnostics.Select(d => d.Id);
    }

    private static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        // The running runtime's assemblies, plus MEL and KetPsi.Abstractions.
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).ToHashSet(StringComparer.OrdinalIgnoreCase);
        paths.Add(typeof(ILogger).Assembly.Location);
        paths.Add(typeof(IStructuredLogState).Assembly.Location);
        return paths.Where(File.Exists).Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();
    });

    /// <summary>
    /// Stands in for Razor or any other generator: adds a source the KetPsi generator never sees. (A post-initialization
    /// output would not do: those are added before generators run, so every generator sees them.)
    /// </summary>
    private sealed class OtherGenerator(string source) : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
            => context.RegisterSourceOutput(context.CompilationProvider, (c, _) => c.AddSource("Other.g.cs", source));
    }

    /// <summary>
    /// Runs the generator (plus, optionally, another generator producing <paramref name="otherGeneratedSource"/>) and
    /// then <see cref="NotInterceptedCallAnalyzer"/> on the result, like a real build. Returns the analyzer's diagnostics.
    /// </summary>
    public static ImmutableArray<Diagnostic> RunAnalyzer(string source, string? otherGeneratedSource = null)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview)
            .WithFeatures([new("InterceptorsNamespaces", "KetPsi.Extensions.Logging")]);
        var compilation = CSharpCompilation.Create(
            "AnalyzerHarness",
            [CSharpSyntaxTree.ParseText(source, parseOptions, path: "Test.cs")],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var generators = new List<ISourceGenerator> { new ZeroAllocLoggerGenerator().AsSourceGenerator() };
        if (otherGeneratedSource != null) generators.Add(new OtherGenerator(otherGeneratedSource).AsSourceGenerator());
        CSharpGeneratorDriver.Create(generators, parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        return output.WithAnalyzers([new NotInterceptedCallAnalyzer()]).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
    }

    public static Result Run(string source)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview)
            .WithFeatures([new("InterceptorsNamespaces", "KetPsi.Extensions.Logging")]);
        var compilation = CSharpCompilation.Create(
            "GeneratorHarness",
            [CSharpSyntaxTree.ParseText(source, parseOptions, path: "Test.cs")],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create([new ZeroAllocLoggerGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        var generated = driver.GetRunResult().GeneratedTrees.Select(t => t.ToString()).ToList();
        return new Result(generatorDiagnostics, errors, generated);
    }

    /// <summary>Wraps statements in a method with an <c>ILogger logger</c> parameter.</summary>
    public static Result RunStatements(string statements, string members = "") => Run($$"""
        using System;
        using Microsoft.Extensions.Logging;

        public static class Calls
        {
            {{members}}

            public static void Run(ILogger logger)
            {
                {{statements}}
            }
        }
        """);
}
