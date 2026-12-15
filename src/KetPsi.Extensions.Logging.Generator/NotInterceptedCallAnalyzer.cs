using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace KetPsi.Extensions.Logging.Generator;

/// <summary>
/// Fails the build for any call to KetPsi's <c>LoggerExtensions</c> that ends up without an interceptor. Such a call
/// binds to the fallback overload, which logs nothing. The generator reports the cases it can see (KPL001, KPL003), but
/// a generator never sees another generator's output: a <c>logger.LogWarning($"...")</c> in a Razor <c>@code</c> block,
/// or in any other generated source, would otherwise vanish without a trace. Analyzers run on the final compilation,
/// generated sources and interceptors included, so this one sees them all.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NotInterceptedCallAnalyzer : DiagnosticAnalyzer
{
    private const string AbstractionsAssembly = "KetPsi.Extensions.Logging.Abstractions";

#pragma warning disable RS2008 // Analyzer release tracking
    internal static readonly DiagnosticDescriptor NotIntercepted = new(
        id: "KPL005",
        title: "Log call is not intercepted",
        messageFormat: "This KetPsi log call is not intercepted, so it logs nothing at runtime. It is probably in code the KetPsi generator cannot see (Razor, or another source generator's output). Use a message template instead, for example logger.Log{0}(\"Order {{OrderId}}\", orderId).",
        category: "KetPsi.Logging",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);
#pragma warning restore RS2008

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [NotIntercepted];

    public override void Initialize(AnalysisContext context)
    {
        // Generated code is exactly where the generator cannot reach, so it must be analyzed too.
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        var operation = (IInvocationOperation)context.Operation;
        var method = operation.TargetMethod.ReducedFrom ?? operation.TargetMethod;
        if (method.ContainingAssembly?.Name != AbstractionsAssembly || method.ContainingType?.Name != "LoggerExtensions") return;
        if (method.Parameters.LastOrDefault() is not { RefKind: RefKind.Ref }) return; // UseSerializationContext etc.
        if (operation.Syntax is not InvocationExpressionSyntax invocation) return;

        // Calls the generator sees but cannot intercept already get KPL003 (argument is not an interpolated string)
        // from the generator; report those here only in generated code, which the generator never sees.
        if (!HasInterpolatedArgument(invocation) && !context.IsGeneratedCode) return;

#pragma warning disable RSEXPERIMENTAL002 // Interceptors API
        if (context.Operation.SemanticModel?.GetInterceptorMethod(invocation, context.CancellationToken) is not null) return;
#pragma warning restore RSEXPERIMENTAL002

        string level = method.Name.StartsWith("Log", StringComparison.Ordinal) ? method.Name.Substring(3) : "Information";
        context.ReportDiagnostic(Diagnostic.Create(NotIntercepted, invocation.GetLocation(), level));
    }

    private static bool HasInterpolatedArgument(InvocationExpressionSyntax invocation)
        => invocation.ArgumentList.Arguments.LastOrDefault()?.Expression is { } expression && IsInterpolated(expression);

    private static bool IsInterpolated(ExpressionSyntax expression) => expression switch
    {
        InterpolatedStringExpressionSyntax => true,
        ParenthesizedExpressionSyntax p => IsInterpolated(p.Expression),
        BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AddExpression) => IsInterpolated(b.Left) && IsInterpolated(b.Right),
        _ => false,
    };
}
