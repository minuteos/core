using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// Tier-0 escape analysis (docs/memory.md): does a pointer-typed local bound to
/// a `new`-site leave the body that allocates it? A use is a borrow that dies in
/// place - a field read/write on the receiver, a null guard, or a method call on
/// the pointer whose callee keeps its own receiver caged - or it is an escape. A
/// return, an alias store, a cast, a capture, or passing the pointer as an
/// argument is an escape: proving those safe needs the full ownership summaries
/// the spec sequences into Tier 1. The method-call case consults a cross-body
/// receiver-escape summary (<see cref="MiddleEnd.ReceiverEscapes"/>) so an owned
/// object can be used through its own methods. Sound by over-approximation - an
/// unrecognized use escapes - so materialization fires only when every use is a
/// proven borrow.
/// </summary>
static class TacEscape
{
    /// <summary>The first escaping use of <paramref name="local"/>, or null when
    /// the object never escapes and is safe to materialize in place. The scope is
    /// the callable that declares the local, so a use captured by a nested lambda
    /// is seen (and, being unrecognized, escapes).</summary>
    public static SyntaxNode? FirstEscape(ILocalSymbol local, SemanticModel model,
        Func<IMethodSymbol, bool> receiverEscapes)
    {
        if (local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not { } decl)
            return null;
        var scope = decl.Ancestors().FirstOrDefault(a =>
            a is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax)
            ?? decl.SyntaxTree.GetRoot();

        foreach (var id in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
            if (SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, local)
                && LocalUseEscapes(id, model, receiverEscapes))
                return id;
        return null;
    }

    // A use of the owned pointer itself.
    static bool LocalUseEscapes(IdentifierNameSyntax use, SemanticModel model,
        Func<IMethodSymbol, bool> receiverEscapes) => use.Parent switch
    {
        // `n.member`: a field access borrows; a method call on the pointer borrows
        // when the callee keeps its receiver caged; a property/method-group access
        // escapes.
        MemberAccessExpressionSyntax ma when ma.Expression == use
            => MemberUseEscapes(ma, model, receiverEscapes),
        // `n == null` / `n != null`: a guard reads the pointer, never keeps it.
        BinaryExpressionSyntax b when NullGuard(b) => false,
        // An argument, a return, an alias store, a cast, a capture - every other
        // shape is a potential escape.
        _ => true,
    };

    static bool NullGuard(BinaryExpressionSyntax b)
        => (b.IsKind(SyntaxKind.EqualsExpression) || b.IsKind(SyntaxKind.NotEqualsExpression))
        && (b.Right is LiteralExpressionSyntax || b.Left is LiteralExpressionSyntax);

    /// <summary>Whether an instance method's body lets its receiver (`this`)
    /// escape: reading or writing a field of the receiver is a borrow, a method
    /// call on the receiver recurses through <paramref name="receiverEscapes"/>,
    /// and a property/method-group access, a `this` used as a whole value
    /// (returned, stored, passed, captured), or any receiver reference inside a
    /// closure that may outlive the call, escapes.</summary>
    public static bool ReceiverEscapesBody(SyntaxNode body, SemanticModel model,
        Func<IMethodSymbol, bool> receiverEscapes)
    {
        foreach (var node in body.DescendantNodes())
        {
            ISymbol? member = null;
            bool isReceiverRef = node is ThisExpressionSyntax or BaseExpressionSyntax
                || (node is IdentifierNameSyntax id && (member = BareInstanceMember(id, model)) != null);
            if (!isReceiverRef)
                continue;
            // A receiver reference inside a lambda/local function may outlive the
            // call, so a closure that touches the receiver escapes it - conservative.
            if (InClosure(node, body))
                return true;
            bool escaped = node is ThisExpressionSyntax or BaseExpressionSyntax
                ? node.Parent is MemberAccessExpressionSyntax ema && ema.Expression == node
                    ? MemberUseEscapes(ema, model, receiverEscapes)
                    : true   // `this`/`base` used as a whole value
                : BareUseEscapes((IdentifierNameSyntax)node, member!, model, receiverEscapes);
            if (escaped)
                return true;
        }
        return false;
    }

    // `<receiver>.member`: the shared shape of an owned-pointer use and an
    // explicit-receiver use.
    static bool MemberUseEscapes(MemberAccessExpressionSyntax ma, SemanticModel model,
        Func<IMethodSymbol, bool> receiverEscapes)
    {
        var sym = model.GetSymbolInfo(ma).Symbol;
        if (sym is IFieldSymbol) return false;
        if (sym is IMethodSymbol m && ma.Parent is InvocationExpressionSyntax inv && inv.Expression == ma)
            return receiverEscapes(m);
        return true;
    }

    // A bare instance member reference (implicit `this` receiver).
    static bool BareUseEscapes(IdentifierNameSyntax id, ISymbol sym, SemanticModel model,
        Func<IMethodSymbol, bool> receiverEscapes)
    {
        if (sym is IFieldSymbol) return false;
        if (sym is IMethodSymbol m && id.Parent is InvocationExpressionSyntax inv && inv.Expression == id)
            return receiverEscapes(m);
        return true;
    }

    // A bare identifier binding to an instance member of the enclosing type (the
    // implicit-`this` receiver) - not the `.Name` of an explicit `x.member`, which
    // reads x's member, not this.
    static ISymbol? BareInstanceMember(IdentifierNameSyntax id, SemanticModel model)
    {
        if (id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id) return null;
        var sym = model.GetSymbolInfo(id).Symbol;
        return sym is IFieldSymbol or IPropertySymbol or IMethodSymbol or IEventSymbol && !sym.IsStatic ? sym : null;
    }

    static bool InClosure(SyntaxNode node, SyntaxNode body)
    {
        for (var a = node.Parent; a != null && a != body; a = a.Parent)
            if (a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                return true;
        return false;
    }
}
