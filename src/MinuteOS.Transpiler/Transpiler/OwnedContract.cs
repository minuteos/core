using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// The [Owned] producer contract (docs/memory.md Tier 1): the consumer releases
/// through the pool named by the producer's declared return type, so every
/// return of an [Owned] member must hand out a block from exactly that pool - a
/// fresh `new` of the exact return type (pool-allocated at emission), or a
/// pass-through of another [Owned] call with the same return type. Anything
/// else - null, a borrowed pointer, a covariant `new Derived()` - would have
/// the consumer free through the wrong pool (or free memory that was never
/// pool-allocated), corrupting the freelists. Validated once, syntactically,
/// before any emission.
/// </summary>
static class OwnedContract
{
    public static void ValidateProducers(SemanticModel model, SyntaxNode root)
    {
        foreach (var node in root.DescendantNodes())
        {
            if (node is not (MethodDeclarationSyntax or LocalFunctionStatementSyntax))
                continue;
            if (model.GetDeclaredSymbol(node) is not IMethodSymbol m || !MemberMarkers.IsOwnedReturn(m))
                continue;
            if (m.ReturnType is not { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated })
                throw new TranspileException(
                    $"[Owned] on `{m.Name}` at {node.GetLocation().GetLineSpan()} requires a pointer (T?) return "
                    + $"type - `{m.ReturnType.ToDisplayString()}` carries no ownership (docs/memory.md)");
            var (body, arrow) = node switch
            {
                MethodDeclarationSyntax md => ((SyntaxNode?)md.Body, md.ExpressionBody?.Expression),
                LocalFunctionStatementSyntax lf => (lf.Body, lf.ExpressionBody?.Expression),
                _ => (null, null),
            };
            if (arrow != null)
                ValidateReturnValue(arrow, m, model);
            if (body != null)
                foreach (var r in body.DescendantNodes().OfType<ReturnStatementSyntax>())
                    if (OwnReturn(r, body) && r.Expression is { } e)
                        ValidateReturnValue(e, m, model);
        }
    }

    static void ValidateReturnValue(ExpressionSyntax e, IMethodSymbol m, SemanticModel model)
    {
        switch (e)
        {
            case BaseObjectCreationExpressionSyntax oc
                when SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(oc).Type, m.ReturnType):
                return;
            case InvocationExpressionSyntax inv
                when model.GetSymbolInfo(inv).Symbol is IMethodSymbol callee && MemberMarkers.IsOwnedReturn(callee)
                    && SymbolEqualityComparer.Default.Equals(callee.ReturnType, m.ReturnType):
                return;
        }
        throw new TranspileException(
            $"[Owned] `{m.Name}` returns `{e}` at {e.GetLocation().GetLineSpan()} - an [Owned] member must "
            + $"return a fresh `new {m.ReturnType.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString()}` "
            + "or forward an [Owned] call of the same return type; the caller's release names the pool by this "
            + "type (docs/memory.md)");
    }

    // A return belonging to the member itself, not to a lambda or local
    // function nested in its body.
    static bool OwnReturn(ReturnStatementSyntax r, SyntaxNode body)
    {
        for (SyntaxNode? a = r.Parent; a != null && a != body; a = a.Parent)
            if (a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                return false;
        return true;
    }
}
