using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// Tier-0 read-before-write rider (docs/memory.md): the dialect does not
/// zero-init fields (docs/dialect.md - `new T()` leaves them raw), so reading a
/// field of a freshly materialized owned object that construction never sets and
/// the body never assigns is an uninitialized read. This flags the sound,
/// order-free subset - a field neither initialized by construction nor written
/// anywhere - which needs no dataflow. The path-sensitive case (a field written
/// on some paths but read before them) is a recorded debt; it never
/// false-positives, only misses.
/// </summary>
static class TacInit
{
    /// <summary>The first read of a never-initialized field of <paramref name="owned"/>
    /// (with the field name), or null when every field read is backed by an
    /// initialization.</summary>
    public static (SyntaxNode Read, string Field)? FirstUninitRead(
        ILocalSymbol owned, ObjectCreationExpressionSyntax created, SemanticModel model)
    {
        if (model.GetTypeInfo(created).Type is not INamedTypeSymbol type)
            return null;
        var initialized = ConstructionInitializes(created, type, model);

        // Every field the body ever assigns (order-insensitive: a field written on
        // any path counts as backed - the sound subset, so a real read-before-write
        // on a partially-written field is missed, never mis-flagged).
        var written = new HashSet<IFieldSymbol>(SymbolEqualityComparer.Default);
        foreach (var ma in FieldAccesses(owned, model))
            if (IsWrite(ma) && Field(ma, model) is { } f)
                written.Add(f);

        foreach (var ma in FieldAccesses(owned, model))
            if (!IsWrite(ma) && Field(ma, model) is { IsStatic: false } f
                && SymbolEqualityComparer.Default.Equals(f.ContainingType, type)
                && !initialized.Contains(f) && !written.Contains(f))
                return (ma, f.Name);
        return null;
    }

    // Field accesses `<owned>.member` over the callable that declares the local.
    static IEnumerable<MemberAccessExpressionSyntax> FieldAccesses(ILocalSymbol owned, SemanticModel model)
    {
        if (owned.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not { } decl)
            yield break;
        var scope = decl.Ancestors().FirstOrDefault(a =>
            a is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax)
            ?? decl.SyntaxTree.GetRoot();
        foreach (var ma in scope.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
            if (ma.Expression is IdentifierNameSyntax id
                && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, owned))
                yield return ma;
    }

    static IFieldSymbol? Field(MemberAccessExpressionSyntax ma, SemanticModel model)
        => model.GetSymbolInfo(ma).Symbol as IFieldSymbol;

    // A member access that may store into the field: `n.F = …`, `n.F op= …`,
    // `n.F++`, `&n.F`, or a by-ref/out/in argument (the callee may initialize it).
    // Over-inclusive on purpose - counting a maybe-write as a write only misses a
    // real uninitialized read, never invents one.
    static bool IsWrite(MemberAccessExpressionSyntax ma)
        => (ma.Parent is AssignmentExpressionSyntax a && a.Left == ma)
        || ma.Parent is PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax
        || (ma.Parent is ArgumentSyntax arg && !arg.RefKindKeyword.IsKind(SyntaxKind.None));

    // Fields the construction sets: type field initializers, the object
    // initializer, and any assignment in the invoked constructor and its
    // `this(...)` chain (over-approximate - a conditional assign still counts, so
    // a maybe-initialized field is never flagged).
    static HashSet<IFieldSymbol> ConstructionInitializes(
        ObjectCreationExpressionSyntax created, INamedTypeSymbol type, SemanticModel model)
    {
        var init = new HashSet<IFieldSymbol>(SymbolEqualityComparer.Default);
        foreach (var f in type.GetMembers().OfType<IFieldSymbol>())
            if (f.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax()
                is VariableDeclaratorSyntax { Initializer: not null })
                init.Add(f);
        if (created.Initializer != null)
            foreach (var e in created.Initializer.Expressions)
                if (e is AssignmentExpressionSyntax { Left: { } l } && model.GetSymbolInfo(l).Symbol is IFieldSymbol of)
                    init.Add(of);
        CollectCtor(model.GetSymbolInfo(created).Symbol as IMethodSymbol, init, model,
            new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
        return init;
    }

    static void CollectCtor(IMethodSymbol? ctor, HashSet<IFieldSymbol> init, SemanticModel model,
        HashSet<IMethodSymbol> seen)
    {
        if (ctor == null || !seen.Add(ctor)
            || ctor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not ConstructorDeclarationSyntax decl)
            return;
        foreach (var a in decl.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            if (AssignedField(a.Left, model) is { } f)
                init.Add(f);
        // `: this(...)` chains into another constructor of the same type.
        if (decl.Initializer is { ThisOrBaseKeyword.RawKind: (int)SyntaxKind.ThisKeyword })
            CollectCtor(model.GetSymbolInfo(decl.Initializer).Symbol as IMethodSymbol, init, model, seen);
    }

    // An instance field of the object assigned as `F` or `this.F`.
    static IFieldSymbol? AssignedField(ExpressionSyntax target, SemanticModel model)
        => target is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }
            && model.GetSymbolInfo(target).Symbol is IFieldSymbol { IsStatic: false } f ? f : null;
}
