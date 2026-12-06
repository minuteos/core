using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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
    public static void ValidateProducers(SemanticModel model, SyntaxNode root, Func<IMethodSymbol, bool> owns)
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
                ValidateReturnValue(arrow, m, model, owns);
            if (body != null)
                foreach (var r in body.DescendantNodes().OfType<ReturnStatementSyntax>())
                    if (OwnReturn(r, body) && r.Expression is { } e)
                        ValidateReturnValue(e, m, model, owns);
        }
    }

    /// <summary>Whether one return expression conforms as an owned handout: a
    /// fresh `new` of the exact return type or a call to an owning method of
    /// the same type. Shared with the inference (MiddleEnd.OwnsReturn), so a
    /// pinned producer and an inferred one obey the same shape.</summary>
    internal static bool ConformsAsOwnedReturn(ExpressionSyntax e, IMethodSymbol m, SemanticModel model,
        Func<IMethodSymbol, bool> owns)
        => e switch
        {
            BaseObjectCreationExpressionSyntax oc
                => SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(oc).Type, m.ReturnType),
            InvocationExpressionSyntax inv
                => model.GetSymbolInfo(inv).Symbol is IMethodSymbol callee && owns(callee)
                    && SymbolEqualityComparer.Default.Equals(callee.ReturnType, m.ReturnType),
            _ => false,
        };

    static void ValidateReturnValue(ExpressionSyntax e, IMethodSymbol m, SemanticModel model,
        Func<IMethodSymbol, bool> owns)
    {
        if (ConformsAsOwnedReturn(e, m, model, owns))
            return;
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

    /// <summary>The [Owned]-field contract (docs/memory.md Tier 1 slice 3). The
    /// dialect zero-inits nothing and `Free` cannot take garbage or null, so an
    /// owned field must be definitely assigned from birth: every constructor of
    /// the containing type assigns it exactly once, top-level, from an owned
    /// source of the exact field type - then the container's teardown frees it
    /// unconditionally. Everywhere else the field is a borrow: writes fail loud
    /// (reassignment would leak the old value), reads classify through the
    /// escape rules (an aliased/returned/captured owned field would dangle after
    /// the teardown). A type carrying owned fields must never travel by value -
    /// a copy would duplicate the ownership and double-free - and its `new` is
    /// only meaningful under Tier-1 ownership (a Tier-0 materialization has no
    /// teardown to free the fields). The owns-graph must be acyclic - the
    /// emitted teardown recurses through it.</summary>
    public static void ValidateOwnedFields(SemanticModel model, SyntaxNode root,
        Func<IMethodSymbol, int, bool> escapes, Func<IMethodSymbol, bool> owns)
    {
        foreach (var cls in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(cls) is not INamedTypeSymbol type) continue;
            var own = type.GetMembers().OfType<IFieldSymbol>().Where(MemberMarkers.IsOwnedField).ToList();
            if (own.Count == 0) continue;
            // Only a class (a pointer-dwelling type) can carry ownership - a
            // struct copies freely, which duplicates the owner.
            if (cls is not ClassDeclarationSyntax)
                throw new TranspileException(
                    $"[Owned] field on non-class type `{type.Name}` at {cls.Identifier.GetLocation().GetLineSpan()} "
                    + "- ownership lives behind pointers; a value type copies its owner (docs/memory.md)");
            foreach (var f in own)
            {
                var at = $"at {f.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax().GetLocation().GetLineSpan()}";
                if (f.IsStatic)
                    throw new TranspileException(
                        $"[Owned] static field `{f.Name}` {at} - static ownership is not yet supported (docs/memory.md)");
                if (f.Type is not { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated })
                    throw new TranspileException(
                        $"[Owned] field `{f.Name}` {at} must be a pointer (T?) - "
                        + $"`{f.Type.ToDisplayString()}` carries no ownership (docs/memory.md)");
                CheckOwnsCycle(f, new System.Collections.Generic.HashSet<ITypeSymbol>(SymbolEqualityComparer.Default) { type });
            }
            ValidateCtors(cls, type, own, model, owns);
        }
        // Every use of an owned field program-wide, and every birth/by-value use
        // of a type carrying owned fields, must fit the contract - checked in
        // the same walk over this tree.
        ValidateOwnedFieldUses(model, root, escapes, owns);
    }

    // The emitted teardown flattens the owns-graph at each release site, so a
    // cycle would never terminate; Tier 2's [Borrowed] edge is the designed
    // break (docs/memory.md) - until then, fail loud.
    static void CheckOwnsCycle(IFieldSymbol f, System.Collections.Generic.HashSet<ITypeSymbol> stack)
    {
        var elem = f.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (!stack.Add(elem))
            throw new TranspileException(
                $"[Owned] field `{f.ContainingType.Name}.{f.Name}` closes an ownership cycle through "
                + $"`{elem.ToDisplayString()}` - a cycle has no teardown order; break it with a borrowed "
                + "edge (docs/memory.md Tier 2)");
        foreach (var inner in MemberMarkers.OwnedFields(elem))
            CheckOwnsCycle(inner, stack);
        stack.Remove(elem);
    }

    static void ValidateCtors(TypeDeclarationSyntax cls, INamedTypeSymbol type,
        System.Collections.Generic.List<IFieldSymbol> own, SemanticModel model, Func<IMethodSymbol, bool> owns)
    {
        var ctors = cls.Members.OfType<ConstructorDeclarationSyntax>().ToList();
        if (ctors.Count == 0)
            throw new TranspileException(
                $"type `{type.Name}` at {cls.Identifier.GetLocation().GetLineSpan()} has [Owned] fields but no "
                + "constructor - each constructor must assign every owned field exactly once (docs/memory.md)");
        foreach (var ctor in ctors)
        {
            if (ctor.Initializer is { } init && init.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword))
                throw new TranspileException(
                    $"constructor delegation `: this(...)` at {init.GetLocation().GetLineSpan()} on a type with "
                    + "[Owned] fields is not yet supported (docs/memory.md)");
            if (ctor.Body == null)
                throw new TranspileException(
                    $"constructor of `{type.Name}` at {ctor.Identifier.GetLocation().GetLineSpan()} must have a "
                    + "block body assigning every [Owned] field (docs/memory.md)");
            foreach (var f in own)
            {
                var assigns = ctor.Body.Statements
                    .OfType<ExpressionStatementSyntax>()
                    .Select(s => s.Expression)
                    .OfType<AssignmentExpressionSyntax>()
                    .Where(a => a.IsKind(SyntaxKind.SimpleAssignmentExpression)
                        // this instance's field, not another instance's (`other.f =`
                        // would leave `this.f` garbage and leak other's)
                        && a.Left is IdentifierNameSyntax
                            or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }
                        && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(a.Left).Symbol, f))
                    .ToList();
                if (assigns.Count != 1)
                    throw new TranspileException(
                        $"constructor of `{type.Name}` at {ctor.Identifier.GetLocation().GetLineSpan()} must assign "
                        + $"[Owned] field `{f.Name}` exactly once as a top-level statement (found {assigns.Count}) - "
                        + "definite assignment is what lets the teardown free it unconditionally (docs/memory.md)");
                var assign = assigns[0];
                ValidateOwnedFieldSource(assign.Right, f, model, owns);
                // No use of the field may precede the completion of its
                // assignment (the RHS included - `f = new T(f.V)` reads garbage);
                // the dialect does not zero-init.
                foreach (var id in ctor.Body.DescendantNodes().OfType<SimpleNameSyntax>())
                    if (id.SpanStart <= assign.Span.End && id != assign.Left
                        && !(assign.Left is MemberAccessExpressionSyntax lma && lma.Name == id)
                        && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, f))
                        throw new TranspileException(
                            $"[Owned] field `{f.Name}` is used at {id.GetLocation().GetLineSpan()} before its "
                            + "constructor assignment completes - the field is garbage until assigned (docs/memory.md)");
            }
        }
    }

    // The one legal owned-field source: a fresh `new` of the exact field type,
    // or an [Owned] producer of the exact type - the teardown frees through the
    // pool this type names.
    static void ValidateOwnedFieldSource(ExpressionSyntax rhs, IFieldSymbol f, SemanticModel model,
        Func<IMethodSymbol, bool> owns)
    {
        switch (rhs)
        {
            case BaseObjectCreationExpressionSyntax oc
                when SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(oc).Type, f.Type):
                return;
            case InvocationExpressionSyntax inv
                when model.GetSymbolInfo(inv).Symbol is IMethodSymbol callee && owns(callee)
                    && SymbolEqualityComparer.Default.Equals(callee.ReturnType, f.Type):
                return;
        }
        throw new TranspileException(
            $"[Owned] field `{f.Name}` is assigned `{rhs}` at {rhs.GetLocation().GetLineSpan()} - the source "
            + $"must be a fresh `new {f.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString()}` "
            + "or an [Owned] call of the exact field type (docs/memory.md)");
    }

    static void ValidateOwnedFieldUses(SemanticModel model, SyntaxNode root,
        Func<IMethodSymbol, int, bool> escapes, Func<IMethodSymbol, bool> owns)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                // A read of an owned field yields the owned pointer; any context
                // that would let it outlive the container's teardown escapes.
                case SimpleNameSyntax id when model.GetSymbolInfo(id).Symbol is IFieldSymbol fld
                    && MemberMarkers.IsOwnedField(fld):
                {
                    // the value expression the context classifies: `x.f` as a
                    // whole, or the bare `f` (implicit this)
                    var expr = id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id
                        ? (ExpressionSyntax)ma : id;
                    if (IsSanctionedCtorAssignTarget(expr, fld, model))
                        break;
                    if (expr.Parent is AssignmentExpressionSyntax a && a.Left == expr)
                        throw new TranspileException(
                            $"[Owned] field `{fld.Name}` is written at {expr.GetLocation().GetLineSpan()} outside "
                            + "its constructor - reassignment would leak the current value (docs/memory.md)");
                    if (expr.Parent is ArgumentSyntax { RefKindKeyword.RawKind: not (int)SyntaxKind.None })
                        throw new TranspileException(
                            $"[Owned] field `{fld.Name}` passed by ref/out at {expr.GetLocation().GetLineSpan()} - "
                            + "the callee could rebind the owner (docs/memory.md)");
                    if (TacEscape.PointerUseEscapes(expr, model, escapes))
                        throw new TranspileException(
                            $"[Owned] field `{fld.Name}` escapes via its use at {expr.GetLocation().GetLineSpan()} - "
                            + "an owned field is a borrow everywhere outside its constructor; the pointer dies with "
                            + "the container's teardown (docs/memory.md)");
                    break;
                }
                // A type carrying owned fields must not travel by value, and its
                // `new` is only legal under Tier-1 ownership.
                case BaseObjectCreationExpressionSyntax oc
                    when model.GetTypeInfo(oc).Type is { } created && MemberMarkers.OwnedFields(created).Any()
                        && !IsOwnedBirth(oc, model, owns):
                    throw new TranspileException(
                        $"`new {created.Name}` at {oc.GetLocation().GetLineSpan()} - a type with [Owned] fields "
                        + "needs a teardown, so it can only be born as the return of an [Owned] producer or as an "
                        + "[Owned] field assignment in a constructor (docs/memory.md)");
                case ParameterSyntax { Type: { } pt } p when ByValueOwnedCarrier(pt, model):
                    throw new TranspileException(ByValueMessage(pt, p.GetLocation()));
                case VariableDeclarationSyntax { Type: { } vt } when ByValueOwnedCarrier(vt, model):
                    throw new TranspileException(ByValueMessage(vt, vt.GetLocation()));
                case MethodDeclarationSyntax { ReturnType: { } rt } when ByValueOwnedCarrier(rt, model):
                    throw new TranspileException(ByValueMessage(rt, rt.GetLocation()));
                case BasePropertyDeclarationSyntax { Type: { } bt } when ByValueOwnedCarrier(bt, model):
                    throw new TranspileException(ByValueMessage(bt, bt.GetLocation()));
            }
        }
    }

    static string ByValueMessage(TypeSyntax t, Location loc)
        => $"`{t}` used by value at {loc.GetLineSpan()} - a type with [Owned] fields must live behind a "
        + "pointer (T?): a value copy would duplicate the ownership and double-free (docs/memory.md)";

    static bool ByValueOwnedCarrier(TypeSyntax t, SemanticModel model)
        => t is not NullableTypeSyntax && !t.IsVar
        && model.GetTypeInfo(t).Type is { TypeKind: TypeKind.Class } sym
        && MemberMarkers.OwnedFields(sym).Any();

    // The two legal births of an owned-carrying value: the return of an [Owned]
    // member, or the RHS of an owned-field constructor assignment.
    static bool IsOwnedBirth(BaseObjectCreationExpressionSyntax oc, SemanticModel model,
        Func<IMethodSymbol, bool> owns)
    {
        if (oc.Parent is (ReturnStatementSyntax or ArrowExpressionClauseSyntax))
        {
            foreach (var a in oc.Ancestors())
                switch (a)
                {
                    case AnonymousFunctionExpressionSyntax: return false;
                    case MethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax:
                        return model.GetDeclaredSymbol(a) is IMethodSymbol m && owns(m);
                }
            return false;
        }
        return oc.Parent is AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax } assign
            && assign.Right == oc
            && model.GetSymbolInfo(assign.Left).Symbol is IFieldSymbol fld
            && MemberMarkers.IsOwnedField(fld);
    }

    // The ctor's sanctioned definite-assignment write (`f = ...` / `this.f = ...`
    // as a top-level ctor statement) - the one write the use walk skips; its
    // exactly-once shape is enforced by ValidateCtors.
    static bool IsSanctionedCtorAssignTarget(ExpressionSyntax expr, IFieldSymbol fld, SemanticModel model)
        => expr.Parent is AssignmentExpressionSyntax { Parent: ExpressionStatementSyntax { Parent: BlockSyntax
                { Parent: ConstructorDeclarationSyntax ctor } } } a
        && a.Left == expr && a.IsKind(SyntaxKind.SimpleAssignmentExpression)
        && model.GetDeclaredSymbol(ctor) is IMethodSymbol cm
        && SymbolEqualityComparer.Default.Equals(cm.ContainingType, fld.ContainingType);

    /// <summary>The [Owned]-parameter contract (docs/memory.md Tier 1 slice 4):
    /// the callee assumes the argument's release obligation, so a declaration
    /// must sit where the release machinery can honor it (a transpiled block
    /// body the middle end builds, or a native callee as a trust boundary), and
    /// every argument must actually carry ownership - a fresh `new` of the
    /// exact parameter type, an [Owned] producer call of the exact type, or a
    /// sanctioned lexical transfer of an existing owner. A borrowed pointer,
    /// null, or a conditional/awaited handoff would have the callee free what
    /// the caller still holds (or nothing at all).</summary>
    public static void ValidateOwnedParams(SemanticModel model, SyntaxNode root, Func<IMethodSymbol, bool> owns)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case ParameterSyntax ps when model.GetDeclaredSymbol(ps) is IParameterSymbol p
                    && MemberMarkers.IsOwnedParam(p):
                    ValidateOwnedParamDecl(ps, p);
                    break;
                case ArgumentSyntax arg when arg.Parent is BaseArgumentListSyntax list
                    && model.GetSymbolInfo(list.Parent!).Symbol is IMethodSymbol callee
                    && TacEscape.ParamIndex(arg, list, callee) is int idx
                    && idx >= 0 && idx < callee.Parameters.Length
                    && MemberMarkers.IsOwnedParam(callee.Parameters[idx]):
                    ValidateOwnedArgument(arg, callee.Parameters[idx], model, owns);
                    break;
            }
        }
    }

    static void ValidateOwnedParamDecl(ParameterSyntax ps, IParameterSymbol p)
    {
        var at = $"at {ps.GetLocation().GetLineSpan()}";
        if (p.Type is not { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated })
            throw new TranspileException(
                $"[Owned] parameter `{p.Name}` {at} must be a pointer (T?) - "
                + $"`{p.Type.ToDisplayString()}` carries no ownership (docs/memory.md)");
        if (p.RefKind != RefKind.None || p.IsParams || p.HasExplicitDefaultValue)
            throw new TranspileException(
                $"[Owned] parameter `{p.Name}` {at} cannot be ref/out/in, params, or defaulted - "
                + "ownership transfers by value, always explicitly (docs/memory.md)");
        if (p.ContainingSymbol is not IMethodSymbol m)
            throw new TranspileException($"[Owned] parameter `{p.Name}` {at} on an unsupported member (docs/memory.md)");
        // A native callee is a trust boundary - the attribute documents that the
        // native side frees; everything transpiled must have a body the middle
        // end builds, or the release machinery cannot place the frees.
        if (MemberMarkers.CppName(m) != null || MemberMarkers.ExternCName(m) != null)
            return;
        if (ps.Parent?.Parent is not MethodDeclarationSyntax { Body: not null }
            || m.MethodKind != MethodKind.Ordinary
            || m.IsAbstract || m.IsVirtual || m.IsOverride
            || m.ContainingType?.TypeKind == TypeKind.Interface)
            throw new TranspileException(
                $"[Owned] parameter `{p.Name}` {at} needs a non-virtual ordinary method with a block body - "
                + "the callee owes the release on every exit, which the middle end can only place there; "
                + "accessors, constructors, operators and local functions are not yet supported "
                + "(docs/memory.md)");
    }

    static void ValidateOwnedArgument(ArgumentSyntax arg, IParameterSymbol p, SemanticModel model,
        Func<IMethodSymbol, bool> owns)
    {
        if (!arg.RefKindKeyword.IsKind(SyntaxKind.None))
            throw new TranspileException(
                $"argument to [Owned] parameter `{p.Name}` at {arg.GetLocation().GetLineSpan()} cannot be "
                + "ref/out (docs/memory.md)");
        switch (arg.Expression)
        {
            case BaseObjectCreationExpressionSyntax oc
                when SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(oc).Type, p.Type):
                return;
            case InvocationExpressionSyntax inv
                when model.GetSymbolInfo(inv).Symbol is IMethodSymbol callee && owns(callee)
                    && SymbolEqualityComparer.Default.Equals(callee.ReturnType, p.Type):
                return;
            case IdentifierNameSyntax id when SanctionedTransferStatement(id, model, owns) != null:
                return;
        }
        throw new TranspileException(
            $"argument `{arg.Expression}` to [Owned] parameter `{p.Name}` at {arg.GetLocation().GetLineSpan()} "
            + "carries no ownership to hand over - pass a fresh `new` of the exact parameter type, an [Owned] "
            + "call of the exact type, or transfer an owned local/parameter as a top-level, non-awaited "
            + "statement with no later use (docs/memory.md)");
    }

    /// <summary>The sanctioned lexical handoff of an existing owner to an
    /// [Owned] parameter, or null. The shape makes the placement sound with
    /// pure lexical reasoning: the transfer is a top-level, non-awaited
    /// expression statement of the member body (every path crosses it - exits
    /// before it still free the owner, exits after it must not), the owner is
    /// a Tier-1 receipt local or the member's own [Owned] parameter of the
    /// exact target type, and nothing references the owner after the statement.
    /// Shared with the builder so validation and placement cannot drift.</summary>
    internal static ExpressionStatementSyntax? SanctionedTransferStatement(IdentifierNameSyntax id, SemanticModel model,
        Func<IMethodSymbol, bool> owns)
    {
        if (id.Parent is not ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.None } arg
            || arg.Parent is not BaseArgumentListSyntax { Parent: InvocationExpressionSyntax inv } list
            || model.GetSymbolInfo(inv).Symbol is not IMethodSymbol callee)
            return null;
        int idx = TacEscape.ParamIndex(arg, list, callee);
        if (idx < 0 || idx >= callee.Parameters.Length || !MemberMarkers.IsOwnedParam(callee.Parameters[idx]))
            return null;
        if (inv.Parent is not ExpressionStatementSyntax
            { Parent: BlockSyntax { Parent: BaseMethodDeclarationSyntax member } } es)
            return null;
        // An await anywhere in the statement routes it through the decomposed
        // lowering, which never crosses the handoff bookkeeping - the caller
        // would keep freeing an owner the callee already freed.
        if (es.DescendantNodes().OfType<AwaitExpressionSyntax>().Any())
            return null;
        var target = callee.Parameters[idx];
        var sym = model.GetSymbolInfo(id).Symbol;
        bool owner = sym switch
        {
            // a Tier-1 receipt: `T? x = <owned call>` at top level of this body
            ILocalSymbol l => l.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax()
                    is VariableDeclaratorSyntax
                    {
                        Initializer.Value: InvocationExpressionSyntax rcv,
                        Parent: VariableDeclarationSyntax { Type: NullableTypeSyntax } d
                    }
                && d.Parent is LocalDeclarationStatementSyntax { Parent: BlockSyntax declBlock }
                && declBlock == es.Parent
                && model.GetSymbolInfo(rcv).Symbol is IMethodSymbol prod && owns(prod)
                && SymbolEqualityComparer.Default.Equals(l.Type, target.Type),
            // the member's own [Owned] parameter, transferred onward
            IParameterSymbol pp => MemberMarkers.IsOwnedParam(pp)
                && SymbolEqualityComparer.Default.Equals(pp.ContainingSymbol, model.GetDeclaredSymbol(member))
                && SymbolEqualityComparer.Default.Equals(pp.Type, target.Type),
            _ => false,
        };
        if (!owner) return null;
        // No use after the handoff - the owner is dead; a later borrow would
        // read through a pointer the callee may already have freed.
        foreach (var use in member.DescendantNodes().OfType<SimpleNameSyntax>())
            if (use.SpanStart > es.Span.End
                && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(use).Symbol, sym))
                return null;
        return es;
    }

    /// <summary>The [Collected] contract (docs/gc.md fences; memory.md Tier 2
    /// slice 2). Precise marking needs every collected pointer to be a base
    /// pointer that the root walk can see - in a frame slot, a static, or a
    /// field of another collected object - so the collected domain is closed
    /// at the declarations: a collected class is a non-static class whose base
    /// chain is collected, whose pointer fields point only at collected objects,
    /// and which never travels by value, as a type argument, an array element,
    /// an `object`, a native/`Ptr` surface, an address, an `[Owned]` location,
    /// a worker's local, or an async result. Allocation lowers to the awaitable
    /// alloc (slice 4) - until then every `new` of a collected type fails loud.</summary>
    /// <summary>Whether any tree declares a [Collected] class - syntactic, so a
    /// program without one skips the semantic walk of ValidateCollected
    /// entirely (the fences cannot fire without a collected type).</summary>
    public static bool HasCollectedTypes(Compilation compilation)
        => compilation.SyntaxTrees.Any(t => t.GetRoot().DescendantNodes().OfType<AttributeSyntax>()
            .Any(a => a.Name.ToString() is "Collected" or "CollectedAttribute"
                or "MinuteOS.Attributes.Collected" or "MinuteOS.Attributes.CollectedAttribute"));

    public static void ValidateCollected(SemanticModel model, SyntaxNode root)
    {
        foreach (var node in root.DescendantNodes())
        {
            // Fence 1 applies to every expression, a bare identifier included
            // (an IdentifierNameSyntax is also a TypeSyntax, so the switch below
            // would claim it first).
            if (node is ExpressionSyntax e
                // Reference equality converts both operands to `object?` without storing anything.
                && e.Parent is not (BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression }
                    or IsPatternExpressionSyntax)
                && model.GetTypeInfo(e) is { Type: { } et, ConvertedType: { } cvt }
                && MemberMarkers.IsCollectedPointer(et)
                && (cvt.SpecialType == SpecialType.System_Object || cvt.TypeKind == TypeKind.Pointer))
                throw new TranspileException(
                    $"`{e}` at {e.GetLocation().GetLineSpan()} converts a [Collected] pointer to `{cvt.ToDisplayString()}` "
                    + "- an erased pointer the root walk cannot see (docs/gc.md fence 1)");
            switch (node)
            {
                case TypeDeclarationSyntax td when model.GetDeclaredSymbol(td) is INamedTypeSymbol t:
                    ValidateCollectedDecl(td, t);
                    break;
                case SimpleNameSyntax tn when tn.Parent is not MemberAccessExpressionSyntax { Name: var mn } || mn != tn:
                    if (model.GetSymbolInfo(tn).Symbol is INamedTypeSymbol ct && MemberMarkers.IsCollected(ct))
                        ValidateCollectedTypePosition(tn, ct, model);
                    break;
                case BaseObjectCreationExpressionSyntax oc
                    when MemberMarkers.IsCollected(model.GetTypeInfo(oc).Type):
                    ValidateCollectedBirth(oc, model.GetTypeInfo(oc).Type!, model);
                    break;
                case InvocationExpressionSyntax inv
                    when model.GetSymbolInfo(inv).Symbol is IMethodSymbol pm
                        && pm.ContainingType?.ToDisplayString() is "MinuteOS.Ptr" or "System.Runtime.CompilerServices.Unsafe"
                        && pm.TypeArguments.Any(MemberMarkers.IsCollected):
                    // (Unsafe too: `Unsafe.AsPointer(ref n.next)` is the address of a
                    // collected slot, and a store through it is one no fence sees)
                    throw new TranspileException(
                        $"`{inv.Expression}` at {inv.GetLocation().GetLineSpan()} on a [Collected] type - the Ptr and "
                        + "Unsafe surfaces erase or derive addresses the root walk cannot see (docs/gc.md fence 3)");
                case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.AddressOfExpression } addr
                    when ReceiverIsCollected(addr.Operand, model):
                    throw new TranspileException(
                        $"address-of at {addr.GetLocation().GetLineSpan()} into a [Collected] object - an interior "
                        + "pointer the root walk cannot see (docs/gc.md fence 3)");
                case ArgumentSyntax arg
                    when MemberMarkers.IsCollectedPointer(model.GetTypeInfo(arg.Expression).Type)
                        && arg.Parent is BaseArgumentListSyntax al
                        && model.GetSymbolInfo(al.Parent!).Symbol is IMethodSymbol am
                        && TacEscape.ParamIndex(arg, al, am) is int ai && ai >= 0 && ai < am.Parameters.Length
                        && am.Parameters[ai].DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ParameterSyntax aps
                        && MemberMarkers.CppTypeOf(aps, model.Compilation.GetSemanticModel(aps.SyntaxTree)) != null:
                    throw new TranspileException(
                        $"argument at {arg.GetLocation().GetLineSpan()} passes a [Collected] pointer to a [CppType]-pinned "
                        + "parameter - a native surface the root walk cannot see (docs/gc.md fence 3)");
            }
        }
    }

    static void ValidateCollectedDecl(TypeDeclarationSyntax td, INamedTypeSymbol t)
    {
        var at = $"at {td.Identifier.GetLocation().GetLineSpan()}";
        if (!MemberMarkers.IsCollected(t))
        {
            if (t.BaseType is { } b && MemberMarkers.IsCollected(b))
                throw new TranspileException(
                    $"`{t.Name}` {at} derives from [Collected] `{b.Name}` without being [Collected] itself - "
                    + "the collected domain is closed (docs/gc.md fence 4)");
            return;
        }
        if (td is not ClassDeclarationSyntax || t.IsStatic)
            throw new TranspileException(
                $"[Collected] on `{t.Name}` {at} - only a non-static class can be collected (docs/gc.md)");
        if (t.BaseType is { SpecialType: not SpecialType.System_Object } cb && !MemberMarkers.IsCollected(cb))
            throw new TranspileException(
                $"[Collected] `{t.Name}` {at} derives from non-collected `{cb.Name}` - the base chain of a "
                + "collected class must be collected (docs/gc.md fence 4)");
        foreach (var f in t.GetMembers().OfType<IFieldSymbol>())
        {
            if (MemberMarkers.IsOwnedField(f))
                throw new TranspileException(
                    $"[Owned] field `{f.Name}` in [Collected] `{t.Name}` {at} - nothing would place its release "
                    + "(docs/gc.md fence 4)");
            if (!f.IsStatic && f.Type is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated }
                && !MemberMarkers.IsCollected(f.Type))
                throw new TranspileException(
                    $"field `{f.Name}` of [Collected] `{t.Name}` {at} points at non-collected `{f.Type.Name}` - a "
                    + "collected object may only reference collected objects; a pool/stack object could be freed "
                    + "under it (docs/gc.md fence 4)");
        }
    }

    // A collected class named at a type position: legal only as `C?` in a
    // frame-or-root slot (a local or parameter outside a worker, a static, a
    // field of a collected class), a cast/typeof/default, a base, or the
    // operand of `new` (the birth, checked separately). Everything else -
    // by value, a type argument, an array element, an [Owned] location, a
    // worker local, an async result - is storage the root walk cannot see.
    static void ValidateCollectedTypePosition(SimpleNameSyntax tn, INamedTypeSymbol ct, SemanticModel model)
    {
        var at = $"at {tn.GetLocation().GetLineSpan()}";
        switch (tn.Parent)
        {
            case ObjectCreationExpressionSyntax or SimpleBaseTypeSyntax or TypeOfExpressionSyntax
                or AttributeSyntax or AttributeArgumentSyntax or MemberAccessExpressionSyntax
                or QualifiedNameSyntax or TypeConstraintSyntax:
                return;
            case NullableTypeSyntax nt:
                break;
            default:
                throw new TranspileException(
                    $"`{ct.Name}` used by value {at} - a [Collected] type lives behind a pointer (T?) in the "
                    + "collected arena; a value copy would be an untraced object (docs/gc.md)");
        }
        var nts = (NullableTypeSyntax)tn.Parent;
        switch (nts.Parent)
        {
            case TypeArgumentListSyntax:
                throw new TranspileException(
                    $"`{ct.Name}?` as a type argument {at} - a generic container (Span, Task, a user generic) is "
                    + "storage the root walk cannot see; an async result in flight is not a root (docs/gc.md fence 2)");
            case ArrayTypeSyntax:
                throw new TranspileException(
                    $"array of `{ct.Name}?` {at} - untraced storage (docs/gc.md fence 2)");
            case VariableDeclarationSyntax { Parent: FieldDeclarationSyntax fd }:
                var f = model.GetDeclaredSymbol(fd.Declaration.Variables[0]) as IFieldSymbol;
                if (f != null && !f.IsStatic && !MemberMarkers.IsCollected(f.ContainingType))
                    throw new TranspileException(
                        $"instance field of `{ct.Name}?` {at} in non-collected `{f.ContainingType.Name}` - only a "
                        + "frame, a static or a collected object may hold a collected pointer; a pool/stack object "
                        + "is not traced (docs/gc.md fence 4)");
                if (f != null && MemberMarkers.IsOwnedField(f))
                    throw new TranspileException($"[Owned] field of `{ct.Name}?` {at} - a collected object has no owner (docs/gc.md)");
                return;
            case PropertyDeclarationSyntax pd:
                if (model.GetDeclaredSymbol(pd) is IPropertySymbol p && !p.IsStatic
                    && !MemberMarkers.IsCollected(p.ContainingType))
                    throw new TranspileException(
                        $"instance property of `{ct.Name}?` {at} in non-collected `{p.ContainingType.Name}` - "
                        + "its storage is not traced (docs/gc.md fence 4)");
                // An auto-property's private backing field is storage the tables
                // cannot name; a field is the same thing, traceable.
                if (pd.AccessorList?.Accessors.Any(a => a.Body == null && a.ExpressionBody == null) == true)
                    throw new TranspileException(
                        $"auto-property of `{ct.Name}?` {at} - its backing field is untraced storage; declare a field "
                        + "(docs/gc.md fence 4)");
                return;
            case ParameterSyntax ps:
                if (model.GetDeclaredSymbol(ps) is IParameterSymbol pp && MemberMarkers.IsOwnedParam(pp))
                    throw new TranspileException($"[Owned] parameter of `{ct.Name}?` {at} - a collected object has no owner (docs/gc.md)");
                if (ps.Parent?.Parent is MethodDeclarationSyntax pm && MemberMarkers.IsWorker(pm, model))
                    throw new TranspileException(
                        $"parameter of `{ct.Name}?` {at} on a [Worker] - a worker's state lives on its own stack, "
                        + "which the root walk does not scan (docs/gc.md)");
                return;
            case VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } vd:
                if (vd.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault() is { } lm
                    && MemberMarkers.IsWorker(lm, model))
                    throw new TranspileException(
                        $"local of `{ct.Name}?` {at} in a [Worker] - a worker's state lives on its own stack, "
                        + "which the root walk does not scan (docs/gc.md)");
                return;
            case MethodDeclarationSyntax md:
                if (model.GetDeclaredSymbol(md) is IMethodSymbol rm && MemberMarkers.IsOwnedReturn(rm))
                    throw new TranspileException($"[Owned] return of `{ct.Name}?` {at} - a collected object has no owner (docs/gc.md)");
                return;
            default:
                return;   // casts, default(), local function returns, lambda params: register values
        }
    }

    // A collected allocation may suspend (the collector's safepoint), so its
    // only home is the body of an async method that is not a [Worker]: there
    // the frame lowering turns it into the awaitable alloc, and the framing
    // analysis parks every collected pointer live across it. Anywhere else -
    // a sync body, a worker's own stack, a lambda or local function, a field
    // initializer - has no frame for the root walk to see (docs/gc.md).
    static void ValidateCollectedBirth(BaseObjectCreationExpressionSyntax oc, ITypeSymbol t, SemanticModel model)
    {
        var at = $"`new {t.Name}` at {oc.GetLocation().GetLineSpan()}";
        foreach (var anc in oc.Ancestors())
            switch (anc)
            {
                case AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax:
                    throw new TranspileException($"{at} inside a lambda or local function - a collected allocation may "
                        + "suspend, which only the enclosing async method's own body can (docs/gc.md)");
                case MethodDeclarationSyntax md:
                    if (!md.Modifiers.Any(SyntaxKind.AsyncKeyword))
                        throw new TranspileException($"{at} in sync `{md.Identifier}` - a collected allocation may suspend "
                            + "(the collector's safepoint); only an async method may allocate a [Collected] type (docs/gc.md)");
                    if (MemberMarkers.IsWorker(md, model))
                        throw new TranspileException($"{at} in [Worker] `{md.Identifier}` - a worker's state lives on its own "
                            + "stack, which the root walk does not scan; allocate from a framed task (docs/gc.md)");
                    return;
                case MemberDeclarationSyntax:
                    throw new TranspileException($"{at} outside a method body - a collected allocation may suspend; only an "
                        + "async method may allocate a [Collected] type (docs/gc.md)");
            }
    }

    // `&x.f` / `&x.f.g`: whether the address is taken inside a collected object.
    static bool ReceiverIsCollected(ExpressionSyntax operand, SemanticModel model)
    {
        for (var e = operand; e is MemberAccessExpressionSyntax ma; e = ma.Expression)
            if (MemberMarkers.IsCollectedPointer(model.GetTypeInfo(ma.Expression).Type))
                return true;
        return false;
    }
}
