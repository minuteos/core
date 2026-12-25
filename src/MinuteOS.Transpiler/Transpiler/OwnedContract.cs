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
        // a member a base class declares, that only this type makes an interface's, cannot know it is a producer
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            if (model.GetDeclaredSymbol(type) is { TypeKind: not TypeKind.Interface } t)
                foreach (var declared in t.AllInterfaces.SelectMany(i => i.GetMembers().OfType<IMethodSymbol>()).Where(MemberMarkers.MarksReturn))
                    if (t.FindImplementationForInterfaceMember(declared) is IMethodSymbol by && !MemberMarkers.IsOwnedReturn(by))
                        throw new TranspileException(
                            $"`{by.ToDisplayString()}` implements [Owned] `{declared.ToDisplayString()}` for `{t.Name}` at {type.Identifier.GetLocation().GetLineSpan()} "
                            + "and is not a producer - a caller that knows only the interface releases what it is handed: mark it [Owned] (docs/memory.md)");
        // a read receives no owner: nothing releases what an accessor would hand over
        foreach (var read in root.DescendantNodes().OfType<BasePropertyDeclarationSyntax>())
            if (model.GetDeclaredSymbol(read) is IPropertySymbol p && new[] { p.GetMethod, p.SetMethod }.Any(MemberMarkers.IsOwnedReturn))
                throw new TranspileException(
                    $"`{p.ToDisplayString()}` at {read.Type.GetLocation().GetLineSpan()} has an [Owned] accessor - what a property hands out is "
                    + "a borrow, which no caller releases: make it a method (docs/memory.md)");
        foreach (var node in root.DescendantNodes())
        {
            if (node is not (MethodDeclarationSyntax or LocalFunctionStatementSyntax))
                continue;
            if (model.GetDeclaredSymbol(node) is not IMethodSymbol m || !MemberMarkers.IsOwnedReturn(m))
                continue;
            // a caller knows the member by any of its declarations: each says the same of what it hands over, and of which pool
            if (MemberMarkers.Declarations(m).Skip(1).FirstOrDefault(other => !MemberMarkers.IsOwnedReturn(other)
                    || !SymbolEqualityComparer.Default.Equals(other.ReturnType.OriginalDefinition, m.ReturnType.OriginalDefinition)) is { } apart)
                throw new TranspileException(
                    $"`{m.Name}` at {node.GetLocation().GetLineSpan()} hands over an owner and `{apart.ToDisplayString()}`, which it overrides or implements, "
                    + "does not, or not one of the same type - a caller that knows only that one would never release it, or release it to another "
                    + "pool: mark that one [Owned] with this return type (docs/memory.md)");
            if (!ObjectModel.IsPointer(m.ReturnType))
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
    /// fresh `new` of the exact return type, a call to an owning method of
    /// the same type, or an owner of that type the member holds by name.
    /// Shared with the inference (MiddleEnd.OwnsReturn), so a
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
            IdentifierNameSyntax id => IsOwner(model.GetSymbolInfo(id).Symbol, m.ReturnType, m, model, owns),
            _ => false,
        };

    /// <summary>An owner a body holds by name: a Tier-1 receipt local (`T? x = <owned call>;`) or the member's
    /// own [Owned] parameter, of exactly this type - the type names the pool it is released to.</summary>
    internal static bool IsOwner(ISymbol? sym, ITypeSymbol type, ISymbol? member, SemanticModel model, Func<IMethodSymbol, bool> owns)
        => sym switch
        {
            // one of the member's own: a nested function that names it has captured another body's owner
            ILocalSymbol l => SymbolEqualityComparer.Default.Equals(l.ContainingSymbol, member)
                && Receipt(l, model) is { } rcv && model.GetSymbolInfo(rcv).Symbol is IMethodSymbol prod && owns(prod)
                && SymbolEqualityComparer.Default.Equals(l.Type, type),
            IParameterSymbol p => MemberMarkers.IsOwnedParam(p) && SymbolEqualityComparer.Default.Equals(p.ContainingSymbol, member)
                && SymbolEqualityComparer.Default.Equals(p.Type, type),
            _ => false,
        };

    /// <summary>The call a pointer local is declared with, as a statement of a block: its receipt, if the call owns.</summary>
    internal static InvocationExpressionSyntax? Receipt(ILocalSymbol l, SemanticModel model)
        => l.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax
            {
                Initializer.Value: InvocationExpressionSyntax rcv,
                Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax { Parent: BlockSyntax } } d,
            } && ObjectModel.IsPointer(d.Type, model) ? rcv : null;

    static void ValidateReturnValue(ExpressionSyntax e, IMethodSymbol m, SemanticModel model,
        Func<IMethodSymbol, bool> owns)
    {
        if (ConformsAsOwnedReturn(e, m, model, owns))
            return;
        throw new TranspileException(
            $"[Owned] `{m.Name}` returns `{e}` at {e.GetLocation().GetLineSpan()} - an [Owned] member must "
            + $"return a fresh `new {ObjectModel.Pointee(m.ReturnType).ToDisplayString()}`, "
            + "forward an [Owned] call of the same return type, or hand back an owner of that type it holds by name - "
            + "an owned local or its own [Owned] parameter; the caller's release names the pool by this type (docs/memory.md)");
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
    /// emitted teardown recurses through it. The use rules govern an inline
    /// instance member alike (docs/byref.md): its object dies with the
    /// container too.</summary>
    public static void ValidateOwnedFields(SemanticModel model, SyntaxNode root,
        EscapeOracle escapes, Func<IMethodSymbol, bool> owns, Func<IMethodSymbol, bool> nothing)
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
                if (MemberMarkers.IsUnion(cls, model))
                    throw new TranspileException(
                        $"[Owned] field `{f.Name}` {at} in a [Union] - it shares its storage, which teardown would free whatever was last written there (docs/memory.md)");
                if (!ObjectModel.IsPointer(f.Type))
                    throw new TranspileException(
                        $"[Owned] field `{f.Name}` {at} must be a pointer (T?) - "
                        + $"`{f.Type.ToDisplayString()}` carries no ownership (docs/memory.md)");
                CheckHeldCycle(f, new System.Collections.Generic.HashSet<ITypeSymbol>(SymbolEqualityComparer.Default) { type });
                if (MemberMarkers.IsSlot(f) && f.AssociatedSymbol is { } property)
                    throw new TranspileException(
                        $"slot behind property `{property.Name}` at {property.DeclaringSyntaxReferences[0].GetSyntax().GetLocation().GetLineSpan()} - "
                        + "its accessors would fill it and hand out what it holds unseen (docs/handoff.md)");
                if (MemberMarkers.IsSlot(f) && f.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax()
                        is VariableDeclaratorSyntax { Initializer.Value: { RawKind: not (int)SyntaxKind.NullLiteralExpression } filled })
                    throw new TranspileException(
                        $"slot `{f.Name}` {at} is initialized with `{filled}` - a slot starts empty, and is filled by a "
                        + "statement; an initializer that fills it is not yet supported (docs/handoff.md)");
            }
            // a slot starts empty, before any constructor runs (docs/handoff.md)
            var full = own.Where(f => !MemberMarkers.IsSlot(f)).ToList();
            if (full.Count > 0)
                ValidateCtors(cls, type, full, model, (rhs, f) => ValidateOwnedFieldSource(rhs, f, model, owns, nothing));
        }
        // Every use of an owned field program-wide, and every birth/by-value use
        // of a type carrying owned fields, must fit the contract - checked in
        // the same walk over this tree.
        ValidateOwnedFieldUses(model, root, escapes, owns, nothing);
    }

    static string Kind(IFieldSymbol f) => MemberMarkers.IsOwnedField(f) ? "[Owned] field" : "inline member";

    // The type of the object a field holds for its container's whole life - an
    // [Owned] field's pointee, an instance inline member's embedded object - or
    // null. A read of either is a borrow that dies with the container.
    internal static ITypeSymbol? HeldType(IFieldSymbol f)
        => MemberMarkers.IsOwnedField(f) ? ObjectModel.Pointee(f.Type)
            : f.IsStatic ? null : InlineMembers.CreatedType(f);

    // The held field of the receiver an expression names (`f` / `this.f`), or null.
    static IFieldSymbol? HeldFieldOfThis(ExpressionSyntax e, SemanticModel model)
        => e is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }
            && model.GetSymbolInfo(e).Symbol is IFieldSymbol { IsStatic: false } f && HeldType(f) != null ? f : null;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IMethodSymbol, object> s_returnsHeld = new();

    /// <summary>Whether a member hands out a held field of its receiver (`return f;`):
    /// a caller then treats the result's use as a use of the receiver (docs/byref.md).</summary>
    internal static bool ReturnsHeldField(IMethodSymbol m)
        => (bool)s_returnsHeld.GetValue((IMethodSymbol)m.OriginalDefinition, static d =>
        {
            if (d.IsStatic || d.ContainingAssembly is not ISourceAssemblySymbol { Compilation: var compilation }
                || MiddleEnd.CalleeBody(d) is not { } cb)
                return false;
            var model = compilation.GetSemanticModel(cb.Body.SyntaxTree);
            var returned = cb.Body is ArrowExpressionClauseSyntax arrow
                ? new[] { arrow.Expression }
                : cb.Body.DescendantNodes().OfType<ReturnStatementSyntax>()
                    .Where(r => OwnReturn(r, cb.Body)).Select(r => r.Expression);
            return returned.Any(e => e != null && HeldFieldOfThis(e, model) != null);
        });

    // The by-value receiver whose held field a call or property read hands
    // out, or null.
    static ExpressionSyntax? BorrowOfValue(ExpressionSyntax e, SemanticModel model)
    {
        var access = e switch
        {
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax called } => called,
            MemberAccessExpressionSyntax read when read.Parent is not InvocationExpressionSyntax inv || inv.Expression != read => read,
            _ => null,
        };
        if (access == null) return null;
        var member = model.GetSymbolInfo(access).Symbol switch { IMethodSymbol m => m, IPropertySymbol p => p.GetMethod, _ => null };
        if (member == null || !ReturnsHeldField(member)) return null;
        bool byValue = access.Expression is BaseObjectCreationExpressionSyntax
            || model.GetSymbolInfo(access.Expression).Symbol switch
            {
                // declared types decide: flow analysis strips the annotation from an expression's type
                ILocalSymbol l => l.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax()
                    is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type: var t } } d
                    && !ObjectModel.IsPointer(t, model)
                    // a `var` is a value when what initializes it is: a `new`, or a call returning one
                    && (!t.IsVar || d.Initializer?.Value is BaseObjectCreationExpressionSyntax
                        || (d.Initializer != null && model.GetSymbolInfo(d.Initializer.Value).Symbol
                            is IMethodSymbol called && !ObjectModel.IsPointer(called.ReturnType))),
                IParameterSymbol { IsThis: false, RefKind: RefKind.None } p => !ObjectModel.IsPointer(p.Type),
                _ => false,
            };
        return byValue ? access.Expression : null;
    }

    // Not through dispatch, which could run another body, nor from an async member, whose result outlives the call.
    static bool IsBorrowedReturn(ExpressionSyntax expr, SemanticModel model)
    {
        if (expr.Parent is not (ReturnStatementSyntax or ArrowExpressionClauseSyntax)
            || HeldFieldOfThis(expr, model) == null)
            return false;
        foreach (var a in expr.Ancestors())
            switch (a)
            {
                case AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax:
                    return false;
                case MethodDeclarationSyntax or AccessorDeclarationSyntax or BasePropertyDeclarationSyntax:
                    var m = model.GetDeclaredSymbol(a) switch { IMethodSymbol s => s, IPropertySymbol p => p.GetMethod, _ => null };
                    return m is { IsVirtual: false, IsOverride: false, IsAbstract: false, IsAsync: false }
                        && m.ContainingType.TypeKind != TypeKind.Interface && !MemberMarkers.IsOwnedReturn(m);
            }
        return false;
    }

    // A type that holds itself has no layout (an inline member would embed its
    // own container) and no teardown order (the emitted __drop recurses through
    // the held members). Tier 2's [Borrowed] edge is the designed break for an
    // owned one (docs/memory.md).
    static void CheckHeldCycle(IFieldSymbol f, System.Collections.Generic.HashSet<ITypeSymbol> stack)
    {
        var elem = HeldType(f)!;
        if (!stack.Add(elem))
            throw new TranspileException(
                $"{Kind(f)} `{f.ContainingType.Name}.{f.Name}` at {f.Locations[0].GetLineSpan()} closes an ownership cycle through "
                + $"`{elem.ToDisplayString()}` - a cycle has no layout and no teardown order"
                + (MemberMarkers.IsOwnedField(f) ? "; break it with a borrowed edge (docs/memory.md Tier 2)" : " (docs/byref.md)"));
        for (var t = elem; t != null; t = t.BaseType)
            foreach (var inner in t.GetMembers().OfType<IFieldSymbol>())
                if (HeldType(inner) != null)
                    CheckHeldCycle(inner, stack);
        stack.Remove(elem);
    }

    /// <summary>The inline-member contract at the declarations (docs/byref.md,
    /// mechanism A). Runs program-wide before anything asks a type whether it
    /// needs a teardown: NeedsDrop recurses through embedded members, so the
    /// embedding graph must be known acyclic first. An inline member is
    /// constructed exactly once on every construction path, always as the same
    /// type: by its initializer alone, or by one top-level `f = new T(...)` in
    /// every constructor (the definite-assignment contract of [Owned] fields -
    /// the storage is raw until then). A static one has only its initializer.</summary>
    public static void ValidateInlineMembers(SemanticModel model, SyntaxNode root, EscapeOracle escapes)
    {
        foreach (var cls in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(cls) is not INamedTypeSymbol type) continue;
            var ctorBorn = new System.Collections.Generic.List<IFieldSymbol>();
            foreach (var f in type.GetMembers().OfType<IFieldSymbol>())
            {
                if (InlineMembers.CreatedType(f) is not { } created) continue;
                var decl = (VariableDeclaratorSyntax)f.DeclaringSyntaxReferences[0].GetSyntax();
                var at = $"at {decl.Identifier.GetLocation().GetLineSpan()}";
                if (type.DeclaringSyntaxReferences.Length > 1)
                    throw new TranspileException(
                        $"inline member `{f.Name}` {at} in partial type `{type.Name}` is not yet supported - its "
                        + "constructors and its __cctor are read from one declaration (docs/byref.md)");
                if (cls is not ClassDeclarationSyntax || (f.IsStatic && type.IsGenericType))
                    throw new TranspileException(f.IsStatic
                        ? $"static inline member `{f.Name}` {at} in `{type.Name}` is not yet supported - only a "
                            + "non-generic class defines and constructs static storage out of line (docs/byref.md)"
                        : $"inline member `{f.Name}` {at} in non-class type `{type.Name}` - a value type copies, and "
                            + "the copy would be a second object where the source names one (docs/byref.md)");
                var births = InlineMembers.Births(f);
                foreach (var b in births)
                    if (!SymbolEqualityComparer.Default.Equals(
                            model.GetTypeInfo(b).Type?.WithNullableAnnotation(NullableAnnotation.NotAnnotated), created))
                        throw new TranspileException(
                            $"inline member `{f.Name}` is constructed as `{b}` at {b.GetLocation().GetLineSpan()} but "
                            + $"as `{created.Name}` elsewhere - its embedded storage has one type (docs/byref.md)");
                if (decl.Initializer == null)
                    ctorBorn.Add(f);
                else if (births.Count != 1 || births[0] != decl.Initializer.Value)
                    throw new TranspileException(
                        $"inline member `{f.Name}` {at} has an initializer and is also constructed in a "
                        + "constructor - it is constructed exactly once (docs/byref.md)");
                if (f.IsStatic) continue;
                foreach (var b in births)
                    TacEscape.RejectKeptThis(b, model, escapes);
                CheckHeldCycle(f, new System.Collections.Generic.HashSet<ITypeSymbol>(SymbolEqualityComparer.Default) { type });
                if (created.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == cls.SyntaxTree && r.Span.Start > cls.SpanStart))
                    throw new TranspileException(
                        $"inline member `{f.Name}` {at} embeds `{created.Name}`, which is declared further down the "
                        + $"file - an embedded object needs its type complete; declare `{created.Name}` before "
                        + $"`{type.Name}` (docs/byref.md)");
            }
            if (ctorBorn.Count > 0)
                ValidateCtors(cls, type, ctorBorn, model, (rhs, f) =>
                {
                    if (rhs is not BaseObjectCreationExpressionSyntax)
                        throw new TranspileException(
                            $"inline member `{f.Name}` is assigned `{rhs}` at {rhs.GetLocation().GetLineSpan()} - "
                            + $"every constructor constructs it with `new {InlineMembers.CreatedType(f)!.Name}(...)` "
                            + "(docs/byref.md)");
                });
        }
    }

    /// <summary>The top-level `f = ...` / `this.f = ...` statements of a
    /// constructor body: the one shape that definitely assigns a held field
    /// (lexical order is dominance). Another instance's field does not count -
    /// `other.f =` would leave `this.f` garbage.</summary>
    internal static System.Collections.Generic.IEnumerable<AssignmentExpressionSyntax> CtorAssignments(
        BlockSyntax body, IFieldSymbol f, SemanticModel model)
        => body.Statements.OfType<ExpressionStatementSyntax>().Select(s => s.Expression).OfType<AssignmentExpressionSyntax>()
            .Where(a => a.IsKind(SyntaxKind.SimpleAssignmentExpression)
                && a.Left is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }
                && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(a.Left).Symbol, f));

    static void ValidateCtors(TypeDeclarationSyntax cls, INamedTypeSymbol type,
        System.Collections.Generic.List<IFieldSymbol> own, SemanticModel model,
        Action<ExpressionSyntax, IFieldSymbol> validateSource)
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
                    + "[Owned] fields or constructor-built inline members is not yet supported (docs/memory.md)");
            if (ctor.Body == null)
                throw new TranspileException(
                    $"constructor of `{type.Name}` at {ctor.Identifier.GetLocation().GetLineSpan()} must have a "
                    + $"block body assigning every {Kind(own[0])} (docs/memory.md)");
            foreach (var f in own)
            {
                var assigns = CtorAssignments(ctor.Body, f, model).ToList();
                if (assigns.Count != 1)
                    throw new TranspileException(
                        $"constructor of `{type.Name}` at {ctor.Identifier.GetLocation().GetLineSpan()} must assign "
                        + $"{Kind(f)} `{f.Name}` exactly once as a top-level statement (found {assigns.Count}) - "
                        + "the field is raw until then, and its teardown runs unconditionally (docs/memory.md)");
                var assign = assigns[0];
                validateSource(assign.Right, f);
                if (ctor.Body.DescendantNodes().OfType<ReturnStatementSyntax>().FirstOrDefault(r =>
                        r.SpanStart < assign.SpanStart && OwnReturn(r, ctor.Body)) is { } early)
                    throw new TranspileException(
                        $"`return` at {early.GetLocation().GetLineSpan()} leaves the constructor before {Kind(f)} "
                        + $"`{f.Name}` is assigned - the field would be garbage at its teardown (docs/memory.md)");
                // No use of the field may precede the completion of its
                // assignment (the RHS included - `f = new T(f.V)` reads garbage);
                // the dialect does not zero-init.
                foreach (var id in ctor.Body.DescendantNodes().OfType<SimpleNameSyntax>())
                    if (id.SpanStart <= assign.Span.End && id != assign.Left
                        && !(assign.Left is MemberAccessExpressionSyntax lma && lma.Name == id)
                        && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, f))
                        throw new TranspileException(
                            $"{Kind(f)} `{f.Name}` is used at {id.GetLocation().GetLineSpan()} before its "
                            + "constructor assignment completes - the field is garbage until assigned (docs/memory.md)");
            }
        }
    }

    // The teardown frees through the pool the field's type names: the source is of exactly that type.
    static void ValidateOwnedFieldSource(ExpressionSyntax rhs, IFieldSymbol f, SemanticModel model,
        Func<IMethodSymbol, bool> owns, Func<IMethodSymbol, bool> nothing)
    {
        bool slot = MemberMarkers.IsSlot(f);
        void Full(IMethodSymbol maker)
        {
            if (!slot && nothing(maker))
                throw new TranspileException(
                    $"[Owned] field `{f.Name}` is assigned `{rhs}` at {rhs.GetLocation().GetLineSpan()}, which may "
                    + $"hand back nothing - the field is full for its container's life and released without a check; "
                    + $"declare it `{ObjectModel.Pointee(f.Type).ToDisplayString()}?` to make it a slot (docs/handoff.md)");
        }
        switch (rhs)
        {
            case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } when slot:
                return;
            case BaseObjectCreationExpressionSyntax oc
                when SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(oc).Type, f.Type):
                return;
            case InvocationExpressionSyntax inv
                when model.GetSymbolInfo(inv).Symbol is IMethodSymbol callee && owns(callee)
                    && SymbolEqualityComparer.Default.Equals(callee.ReturnType, f.Type):
                Full(callee);
                return;
            case IdentifierNameSyntax id when SanctionedTransferStatement(id, model, owns) != null:
                if (model.GetSymbolInfo(id).Symbol is ILocalSymbol held && model.GetSymbolInfo(Receipt(held, model)!).Symbol is IMethodSymbol maker)
                    Full(maker);
                return;
        }
        throw new TranspileException(
            $"[Owned] field `{f.Name}` is assigned `{rhs}` at {rhs.GetLocation().GetLineSpan()} - the source "
            + $"must be a fresh `new {ObjectModel.Pointee(f.Type).ToDisplayString()}`, "
            + $"an [Owned] call of the exact field type{(slot ? ", `null`," : "")} or an owner of that type handed over: an owned "
            + "local or [Owned] parameter, in a top-level statement with no later use (docs/memory.md)");
    }

    /// <summary>Whether a statement fills or empties a slot (docs/handoff.md): `f = source;` on the object the body runs on.</summary>
    internal static bool IsSlotStore(AssignmentExpressionSyntax a, SemanticModel model)
        => a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Parent is ExpressionStatementSyntax
            && MemberMarkers.IsSlot(HeldFieldOfThis(a.Left, model));

    static void ValidateSlotStore(AssignmentExpressionSyntax a, IFieldSymbol f, SemanticModel model,
        Func<IMethodSymbol, bool> owns, Func<IMethodSymbol, bool> nothing)
    {
        if (!IsSlotStore(a, model))
            throw new TranspileException(
                $"slot `{f.Name}` is written at {a.GetLocation().GetLineSpan()} - a slot is filled or emptied on the "
                + $"object that owns it, by a statement of its own: `{f.Name} = source;` (docs/handoff.md)");
        // the decomposed lowering of a suspending statement renders its store apart from its value
        if (a.DescendantNodes().Any(n => n is AwaitExpressionSyntax || BodyIrBuilder.IsCollectedNew(n, model)))
            throw new TranspileException(
                $"slot `{f.Name}` is filled by a statement that suspends at {a.GetLocation().GetLineSpan()} - "
                + "not yet supported: receive the owner first (docs/handoff.md)");
        ValidateOwnedFieldSource(a.Right, f, model, owns, nothing);
    }

    internal static bool IsTaken(ExpressionSyntax slot, SemanticModel model)
        => slot.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax take } }
            && MemberMarkers.IsTake(model.GetSymbolInfo(take).Symbol as IMethodSymbol);

    static void ValidateOwnedFieldUses(SemanticModel model, SyntaxNode root,
        EscapeOracle escapes, Func<IMethodSymbol, bool> owns, Func<IMethodSymbol, bool> nothing)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                // a by-value receiver's name is tracked by nobody, so its borrow is checked here
                case ExpressionSyntax result when BorrowOfValue(result, model) is { } value
                    && TacEscape.PointerUseEscapes(result, model, escapes):
                    throw new TranspileException(
                        $"`{result}` at {result.GetLocation().GetLineSpan()} hands out part of the by-value "
                        + $"`{value}`, and its use lets that outlive the value (docs/byref.md)");
                // A read of an owned field or an inline member yields a pointer
                // to an object that dies with the container; any context that
                // would let it outlive the container's teardown escapes.
                case SimpleNameSyntax id when model.GetSymbolInfo(id).Symbol is IFieldSymbol fld && HeldType(fld) != null:
                {
                    // the value expression the context classifies: `x.f` as a
                    // whole, or the bare `f` (implicit this)
                    var expr = id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id
                        ? (ExpressionSyntax)ma : id;
                    if (IsSanctionedCtorAssignTarget(expr, fld, model))
                        break;
                    if (expr.Parent is AssignmentExpressionSyntax a && a.Left == expr)
                    {
                        if (MemberMarkers.IsSlot(fld))
                        {
                            ValidateSlotStore(a, fld, model, owns, nothing);
                            break;
                        }
                        throw new TranspileException(
                            $"{Kind(fld)} `{fld.Name}` is written at {expr.GetLocation().GetLineSpan()} outside "
                            + "its one top-level constructor assignment - a second write would leak or overwrite "
                            + "the current object (docs/memory.md)");
                    }
                    if (MemberMarkers.IsSlot(fld) && IsTaken(expr, model))
                        break;
                    if (expr.Parent is ArgumentSyntax { RefKindKeyword.RawKind: not (int)SyntaxKind.None })
                        throw new TranspileException(
                            $"{Kind(fld)} `{fld.Name}` passed by ref/out at {expr.GetLocation().GetLineSpan()} - "
                            + "the callee could rebind the owner (docs/memory.md)");
                    if (!IsBorrowedReturn(expr, model) && TacEscape.PointerUseEscapes(expr, model, escapes))
                        throw new TranspileException(
                            $"{Kind(fld)} `{fld.Name}` escapes via its use at {expr.GetLocation().GetLineSpan()} - "
                            + "it is a borrow everywhere outside its constructor; the object dies with its "
                            + "container (docs/memory.md)");
                    break;
                }
                case InvocationExpressionSyntax take when MemberMarkers.IsTake(model.GetSymbolInfo(take).Symbol as IMethodSymbol)
                    && !(take.ArgumentList.Arguments is [{ Expression: var taken }]
                        && model.GetSymbolInfo(taken).Symbol is IFieldSymbol slot && MemberMarkers.IsSlot(slot)):
                    throw new TranspileException(
                        $"`{take}` at {take.GetLocation().GetLineSpan()} - `Own.Take` takes what a slot holds: an "
                        + "[Owned] field declared `T?` (docs/handoff.md)");
                // A type that needs a teardown must not travel by value, and its
                // `new` is only legal where something runs that teardown.
                case BaseObjectCreationExpressionSyntax oc
                    when model.GetTypeInfo(oc).Type is { } created && MemberMarkers.NeedsDrop(created)
                        && !IsOwnedBirth(oc, model, owns) && !InlineMembers.IsBirth(oc, model):
                    throw new TranspileException(
                        $"`new {created.Name}` at {oc.GetLocation().GetLineSpan()} - a type that holds pool blocks "
                        + "needs a teardown, so it can only be born as the return of an [Owned] producer, as an "
                        + "[Owned] field assignment in a constructor, into a slot, or as an inline member (docs/memory.md)");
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
        => $"`{t}` used by value at {loc.GetLineSpan()} - a type that holds pool blocks must live behind a "
        + "pointer (T?): a value copy would duplicate the ownership and double-free (docs/memory.md)";

    static bool ByValueOwnedCarrier(TypeSyntax t, SemanticModel model)
        => !ObjectModel.IsPointer(t, model) && !t.IsVar
        && model.GetTypeInfo(t).Type is { TypeKind: TypeKind.Class } sym
        && MemberMarkers.NeedsDrop(sym);

    // The Tier-1 births of a value that needs a teardown: the return of an [Owned]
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
        // another instance's field is not the one this constructor builds
        && expr is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }
        && (MemberMarkers.IsOwnedField(fld) && !MemberMarkers.IsSlot(fld) || InlineMembers.Births(fld).Contains(a.Right))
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
    public static void ValidateOwnedParams(SemanticModel model, SyntaxNode root, Func<IMethodSymbol, bool> owns,
        Func<IMethodSymbol, bool> nothing)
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
                    ValidateOwnedArgument(arg, callee.Parameters[idx], model, owns, nothing);
                    break;
            }
        }
    }

    static void ValidateOwnedParamDecl(ParameterSyntax ps, IParameterSymbol p)
    {
        var at = $"at {ps.GetLocation().GetLineSpan()}";
        if (!ObjectModel.IsPointer(p.Type))
            throw new TranspileException(
                $"[Owned] parameter `{p.Name}` {at} must be a pointer (T?) - "
                + $"`{p.Type.ToDisplayString()}` carries no ownership (docs/memory.md)");
        if (p.RefKind != RefKind.None || p.IsParams || p.HasExplicitDefaultValue)
            throw new TranspileException(
                $"[Owned] parameter `{p.Name}` {at} cannot be ref/out/in, params, or defaulted - "
                + "ownership transfers by value, always explicitly (docs/memory.md)");
        if (p.ContainingSymbol is not IMethodSymbol m)
            throw new TranspileException($"[Owned] parameter `{p.Name}` {at} on an unsupported member (docs/memory.md)");
        if (ps.Modifiers.Any(SyntaxKind.ThisKeyword))
            throw new TranspileException(
                $"[Owned] parameter `{p.Name}` {at} is a `this` receiver - a call hands it over where no argument stands, "
                + "and nothing checks what is handed there: take it as an ordinary parameter (docs/memory.md)");
        // what a base or another constructor does with it runs outside the body the release is placed in
        if (ps.Parent?.Parent is ConstructorDeclarationSyntax { Initializer: { } chained }
            && chained.DescendantNodes().OfType<IdentifierNameSyntax>().Any(n => n.Identifier.ValueText == p.Name))
            throw new TranspileException(
                $"[Owned] parameter `{p.Name}` {at} is named in the constructor's initializer - not yet supported: "
                + "the constructor it is given to would keep or release it unseen (docs/memory.md)");
        // A native callee is a trust boundary - the attribute documents that the
        // native side frees; everything transpiled must have a body the middle
        // end builds, or the release machinery cannot place the frees.
        if (MemberMarkers.CppName(m) != null || MemberMarkers.ExternCName(m) != null)
            return;
        if (ps.Parent?.Parent is not BaseMethodDeclarationSyntax { Body: not null }
            || m.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor)
            || m.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.OperatorAttribute")
            || m.IsAbstract || m.IsVirtual || m.IsOverride
            || m.ContainingType?.TypeKind == TypeKind.Interface)
            throw new TranspileException(
                $"[Owned] parameter `{p.Name}` {at} needs a non-virtual ordinary method or a constructor, with a block body - "
                + "the callee owes the release on every exit, which the middle end can only place there; "
                + "accessors, operators and local functions are not yet supported "
                + "(docs/memory.md)");
    }

    static void ValidateOwnedArgument(ArgumentSyntax arg, IParameterSymbol p, SemanticModel model,
        Func<IMethodSymbol, bool> owns, Func<IMethodSymbol, bool> nothing)
    {
        var source = arg.Expression is IdentifierNameSyntax name && model.GetSymbolInfo(name).Symbol is ILocalSymbol local
            ? (local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as VariableDeclaratorSyntax)?.Initializer?.Value
            : arg.Expression;
        if (source is InvocationExpressionSyntax made && model.GetSymbolInfo(made).Symbol is IMethodSymbol maker
            && owns(maker) && nothing(maker))
            throw new TranspileException(
                $"argument `{arg.Expression}` to [Owned] parameter `{p.Name}` at {arg.GetLocation().GetLineSpan()} "
                + $"comes from `{made.Expression}`, which may hand back nothing - an [Owned] parameter is released "
                + "without a check, not yet supported (docs/handoff.md)");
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
            + "call of the exact type, or transfer an owned local/parameter as a top-level statement that "
            + "does not suspend and names it once, with no later use (docs/memory.md)");
    }

    /// <summary>The sanctioned lexical handoff of an existing owner to an
    /// [Owned] parameter or into an owned field of the object the body runs
    /// on (docs/handoff.md, A), or null. The shape makes the placement sound with
    /// pure lexical reasoning: the transfer is a top-level expression
    /// statement of the member body that does not suspend (every path crosses it - exits
    /// before it still free the owner, exits after it must not), the owner is
    /// a Tier-1 receipt local or the member's own [Owned] parameter of the
    /// exact target type, and nothing references the owner after the statement.
    /// Shared with the builder so validation and placement cannot drift.</summary>
    internal static ExpressionStatementSyntax? SanctionedTransferStatement(IdentifierNameSyntax id, SemanticModel model,
        Func<IMethodSymbol, bool> owns)
    {
        if (Sink(id, model) is not { } sink
            || sink.Use.Parent is not ExpressionStatementSyntax { Parent: BlockSyntax { Parent: BaseMethodDeclarationSyntax member } } es)
            return null;
        var target = sink.Type;
        // A suspension anywhere in the statement routes it through the decomposed
        // lowering, which never crosses the handoff bookkeeping - the caller
        // would keep freeing an owner the callee already freed.
        if (BodyIrBuilder.ContainsSuspension(es, model))
            return null;
        var sym = model.GetSymbolInfo(id).Symbol;
        // a receipt is one of this body's top level, so every path that reaches the handoff holds it
        if (!IsOwner(sym, target, model.GetDeclaredSymbol(member), model, owns)
            || sym is ILocalSymbol l && Receipt(l, model)!.FirstAncestorOrSelf<BlockSyntax>() != es.Parent)
            return null;
        // No use after the handoff, under any name - the owner is dead; a later
        // borrow would read through a pointer the callee may already have freed.
        var names = TacEscape.Names(sym!, model);
        foreach (var use in member.DescendantNodes().OfType<SimpleNameSyntax>())
            if (use.SpanStart > es.Span.End && model.GetSymbolInfo(use).Symbol is { } used && names.Contains(used))
                return null;
        // nor again within it: a second sink would release it twice, and a borrow beside it is read by a callee that has let it go
        if (es.DescendantNodes().OfType<SimpleNameSyntax>().Any(other => other != id
                && model.GetSymbolInfo(other).Symbol is { } again && names.Contains(again)))
            return null;
        return es;
    }

    /// <summary>Whether an expression is the argument of an [Owned] parameter: ownership hands over at the call, so a
    /// fresh `new` pool-allocates there and a producer call is received by the callee (docs/memory.md slice 4).</summary>
    internal static bool IsOwnedArgument(ExpressionSyntax e, SemanticModel model)
        => e.Parent is ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.None } arg
        && arg.Parent is BaseArgumentListSyntax list
        && model.GetSymbolInfo(list.Parent!).Symbol is IMethodSymbol callee
        && TacEscape.ParamIndex(arg, list, callee) is int idx
        && idx >= 0 && idx < callee.Parameters.Length
        && MemberMarkers.IsOwnedParam(callee.Parameters[idx]);

    // The type names the pool the sink releases to: an [Owned] parameter's, or that of an owned field of the object the body runs on.
    static (ExpressionSyntax Use, ITypeSymbol Type)? Sink(IdentifierNameSyntax id, SemanticModel model)
    {
        if (id.Parent is ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.None } arg
            && arg.Parent is BaseArgumentListSyntax { Parent: InvocationExpressionSyntax inv } list
            && model.GetSymbolInfo(inv).Symbol is IMethodSymbol callee
            && TacEscape.ParamIndex(arg, list, callee) is var idx && idx >= 0 && idx < callee.Parameters.Length
            && MemberMarkers.IsOwnedParam(callee.Parameters[idx]))
            return (inv, callee.Parameters[idx].Type);
        if (id.Parent is AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } a && a.Right == id
            && HeldFieldOfThis(a.Left, model) is { } f && MemberMarkers.IsOwnedField(f))
            return (a, f.Type);
        return null;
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
            if (!f.IsStatic && ObjectModel.IsPointer(f.Type)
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
