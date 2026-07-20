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
/// anywhere - which needs no dataflow. "Written anywhere" is over-approximate
/// on purpose: a method invoked on the owner counts every field its body (and
/// the instance methods it calls) assigns, an opaque callee or the owner passed
/// to any callee counts every field, and a field embedded by value is
/// constructed by its own type. The path-sensitive case (a field written on
/// some paths but read before them) is a recorded debt; the subset never
/// false-positives, only misses.
/// </summary>
static class TacInit
{
    /// <summary>The first read of a never-initialized field of <paramref name="owned"/>
    /// (with the field name), or null when every field read is backed by an
    /// initialization.</summary>
    public static (SyntaxNode Read, string Field)? FirstUninitRead(
        ILocalSymbol owned, BaseObjectCreationExpressionSyntax created, SemanticModel model)
    {
        if (model.GetTypeInfo(created).Type is not INamedTypeSymbol type)
            return null;
        var initialized = ConstructionInitializes(created, type, model);
        var written = BodyWrites(owned, type, model);
        if (written == null)            // an opaque write site: nothing provable
            return null;

        foreach (var ma in FieldAccesses(owned, model))
            if (!IsWrite(ma) && Field(ma, model) is { IsStatic: false } f
                && SymbolEqualityComparer.Default.Equals(f.ContainingType, type)
                // an embedded object is constructed with the owner (its own
                // initializers/ctor run); only scalars and pointers are raw
                && !IsByValueObject(f.Type)
                && !initialized.Contains(f) && !written.Contains(f))
                return (ma, f.Name);
        return null;
    }

    // Every field the body may assign, order-insensitive: direct writes
    // (`n.F = …`, `n.F++`, `&n.F`, ref/out/in `n.F`), plus whatever an instance
    // method invoked on the owner assigns (its body traced through the methods
    // it calls on itself). Null when a write site is opaque - the owner passed to
    // a callee, or an invoked method with no visible body - since the callee may
    // initialize anything.
    static HashSet<IFieldSymbol>? BodyWrites(ILocalSymbol owned, INamedTypeSymbol type, SemanticModel model)
    {
        var written = new HashSet<IFieldSymbol>(SymbolEqualityComparer.Default);
        foreach (var ma in FieldAccesses(owned, model))
            if (IsWrite(ma) && Field(ma, model) is { } f)
                written.Add(f);
        foreach (var id in OwnerUses(owned, model))
        {
            if (id.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax inv } ma
                && ma.Expression == id)
            {
                if (model.GetSymbolInfo(inv).Symbol is not IMethodSymbol m || !CollectBody(m, written, model,
                        new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default)))
                    return null;
            }
            else if (id.Parent is ArgumentSyntax arg
                && !(arg.Parent is BaseArgumentListSyntax { Parent: InvocationExpressionSyntax ni }
                    && ni.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" }))
                return null;
        }
        return written;
    }

    // Field accesses `<owned>.member` over the callable that declares the local.
    static IEnumerable<MemberAccessExpressionSyntax> FieldAccesses(ILocalSymbol owned, SemanticModel model)
    {
        foreach (var id in OwnerUses(owned, model))
            if (id.Parent is MemberAccessExpressionSyntax ma && ma.Expression == id)
                yield return ma;
    }

    // Every identifier use of the owner in the callable that declares it.
    static IEnumerable<IdentifierNameSyntax> OwnerUses(ILocalSymbol owned, SemanticModel model)
    {
        if (owned.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not { } decl)
            yield break;
        var scope = decl.Ancestors().FirstOrDefault(a =>
            a is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax)
            ?? decl.SyntaxTree.GetRoot();
        foreach (var id in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
            if (SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, owned))
                yield return id;
    }

    static IFieldSymbol? Field(MemberAccessExpressionSyntax ma, SemanticModel model)
        => model.GetSymbolInfo(ma).Symbol as IFieldSymbol;

    static bool IsByValueObject(ITypeSymbol t)
        => t.NullableAnnotation != NullableAnnotation.Annotated && t.SpecialType == SpecialType.None
        && t.TypeKind is TypeKind.Class or TypeKind.Struct;

    // A member access that may store into the field: `n.F = …`, `n.F op= …`,
    // `n.F++`, `&n.F`, or a by-ref/out/in argument (the callee may initialize it).
    // Over-inclusive on purpose - counting a maybe-write as a write only misses a
    // real uninitialized read, never invents one.
    static bool IsWrite(MemberAccessExpressionSyntax ma)
        => (ma.Parent is AssignmentExpressionSyntax a && a.Left == ma)
        || ma.Parent is PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax
        || (ma.Parent is ArgumentSyntax arg && !arg.RefKindKeyword.IsKind(SyntaxKind.None));

    // Fields the construction sets: type field initializers, the object
    // initializer, and any assignment in the invoked constructor, its
    // `this(...)` chain, and the instance methods it calls (over-approximate - a
    // conditional assign still counts, so a maybe-initialized field is never
    // flagged).
    static HashSet<IFieldSymbol> ConstructionInitializes(
        BaseObjectCreationExpressionSyntax created, INamedTypeSymbol type, SemanticModel model)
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
        CollectBody(model.GetSymbolInfo(created).Symbol as IMethodSymbol, init, model,
            new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
        return init;
    }

    // Adds every instance field a constructor or method body assigns (as `F` or
    // `this.F`), recursing through the instance methods it calls on itself and a
    // constructor's `: this(...)` chain. False when a body is not visible (a
    // native, abstract or dynamically dispatched callee) - the caller treats
    // that as "may write anything". A cycle contributes nothing new.
    static bool CollectBody(IMethodSymbol? m, HashSet<IFieldSymbol> init, SemanticModel model,
        HashSet<IMethodSymbol> seen)
    {
        if (m == null) return false;
        if (!seen.Add(m)) return true;
        if (m.IsVirtual || m.IsAbstract || m.IsOverride) return false;
        var decl = m.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as BaseMethodDeclarationSyntax;
        if (decl == null || (decl.Body ?? (SyntaxNode?)decl.ExpressionBody) is not { } body)
            // a trivial implicit constructor assigns nothing but is fully visible
            return m.MethodKind == MethodKind.Constructor && m.IsImplicitlyDeclared;
        foreach (var a in body.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            if (AssignedField(a.Left, model) is { } f)
                init.Add(f);
        foreach (var inv in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
            if (inv.Expression is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }
                && model.GetSymbolInfo(inv).Symbol is IMethodSymbol { IsStatic: false } callee
                && SymbolEqualityComparer.Default.Equals(callee.ContainingType, m.ContainingType)
                && !CollectBody(callee, init, model, seen))
                return false;
        if (decl is ConstructorDeclarationSyntax { Initializer: { ThisOrBaseKeyword.RawKind: (int)SyntaxKind.ThisKeyword } ci }
            && !CollectBody(model.GetSymbolInfo(ci).Symbol as IMethodSymbol, init, model, seen))
            return false;
        return true;
    }

    // An instance field of the object assigned as `F` or `this.F`.
    static IFieldSymbol? AssignedField(ExpressionSyntax target, SemanticModel model)
        => target is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }
            && model.GetSymbolInfo(target).Symbol is IFieldSymbol { IsStatic: false } f ? f : null;
}
