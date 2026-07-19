using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// Tier-0 escape analysis (docs/memory.md): does a pointer-typed local bound to
/// a `new`-site leave the body that allocates it? The answer is intra-body and
/// syntactic - a use is a borrow that dies in place (a field read/write on the
/// receiver, a null guard) or it is an escape. Any flow into a call (receiver or
/// argument), a return, an alias store, a cast, or a capture is an escape:
/// proving those safe needs the cross-body ownership summaries the spec
/// sequences into Tier 1, so Tier 0 defers them rather than guess. Sound by
/// over-approximation - an unrecognized use counts as an escape - so
/// materialization fires only when every use is a proven borrow.
/// </summary>
static class TacEscape
{
    /// <summary>The first escaping use of <paramref name="local"/>, or null when
    /// the object never escapes and is safe to materialize in place. The scope is
    /// the callable that declares the local, so a use captured by a nested lambda
    /// is seen (and, being unrecognized, escapes).</summary>
    public static SyntaxNode? FirstEscape(ILocalSymbol local, SemanticModel model)
    {
        if (local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not { } decl)
            return null;
        var scope = decl.Ancestors().FirstOrDefault(a =>
            a is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax)
            ?? decl.SyntaxTree.GetRoot();

        foreach (var id in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
            if (SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, local) && Escapes(id, model))
                return id;
        return null;
    }

    static bool Escapes(IdentifierNameSyntax use, SemanticModel model) => use.Parent switch
    {
        // `n.member`: reading or writing a field borrows the receiver for the
        // access and drops it; a property or method access is a call that may
        // stash the receiver, so it escapes until a Tier-1 summary proves it does
        // not.
        MemberAccessExpressionSyntax ma when ma.Expression == use
            => model.GetSymbolInfo(ma).Symbol is not IFieldSymbol,

        // `n == null` / `n != null`: a guard reads the pointer, never keeps it.
        BinaryExpressionSyntax b when (b.IsKind(SyntaxKind.EqualsExpression) || b.IsKind(SyntaxKind.NotEqualsExpression))
            && (b.Right is LiteralExpressionSyntax || b.Left is LiteralExpressionSyntax)
            => false,

        // An argument, a return, an alias store, a cast, a capture - every other
        // shape is a potential escape.
        _ => true,
    };
}
