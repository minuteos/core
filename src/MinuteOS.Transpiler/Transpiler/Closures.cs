using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>A lambda is a function, not a closure (docs/dialect.md): what one captures would need storage and a lifetime, and nothing here gives it either.</summary>
static class Closures
{
    public static void Validate(SemanticModel model, SyntaxNode root)
    {
        // innermost first, so that the lambda named is the one that captures
        foreach (var lambda in root.DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>().Reverse())
        {
            var at = lambda.GetLocation().GetLineSpan();
            if (model.AnalyzeDataFlow(lambda) is not { Succeeded: true } flow)
                throw new TranspileException($"internal: no data flow for the lambda at {at}");
            bool Outer(ISymbol? s) => s != null && !s.DeclaringSyntaxReferences.Any(r => lambda.Span.Contains(r.Span));
            // a constant local is no capture to C#, and a local of the C++ function all the same
            var captured = flow.CapturedInside.FirstOrDefault(Outer)
                ?? lambda.DescendantNodes().OfType<IdentifierNameSyntax>().Select(id => model.GetSymbolInfo(id).Symbol)
                    .FirstOrDefault(s => s is ILocalSymbol { IsConst: true } && Outer(s));
            if (captured != null)
                throw new TranspileException(
                    $"the lambda at {at} captures `{(captured is IParameterSymbol { IsThis: true } ? "this" : captured.Name)}`: "
                    + "a lambda is a function here, not a closure - nothing holds what it captures. "
                    + "Hand it what it needs as an argument, or write a static method (docs/dialect.md)");
        }
    }
}
