using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>Whether the value passed at (method, position) leaves the callee; -1 is the receiver. `held`: a
/// constructor keeping it in a borrow field of the object it builds does not count (docs/byref.md).</summary>
delegate bool EscapeOracle(IMethodSymbol method, int position, bool held = false);

/// <summary>
/// Tier-0 escape analysis (docs/memory.md): does a pointer-typed local bound to
/// a `new`-site leave the body that allocates it? A use is a borrow that dies in
/// place - a field read/write on the receiver, a null guard, a method call on the
/// pointer whose callee keeps its receiver caged, or the pointer passed to a
/// parameter the callee keeps caged - or it is an escape (a return, an alias
/// store, a cast, a capture, a ref/out argument, a by-value copy site). The call
/// cases consult a cross-body escape summary keyed on (method, position) where
/// position -1 is the receiver (<see cref="MiddleEnd.Escapes"/>), so an owned
/// object can flow through the calls that only borrow it. Sound by
/// over-approximation - an unrecognized use, or an opaque callee, escapes.
/// </summary>
static class TacEscape
{
    /// <summary>The first escaping use of <paramref name="local"/>, or null when
    /// the object never escapes and is safe to materialize in place. The scope is
    /// the callable that declares the local, so a use captured by a nested lambda
    /// is seen (and, being unrecognized, escapes). <paramref name="escapes"/>
    /// answers "does the value passed at this (method, position) escape the
    /// callee?" - position -1 is the receiver.</summary>
    public static SyntaxNode? FirstEscape(ILocalSymbol local, SemanticModel model,
        EscapeOracle escapes)
        => Escapes(local, model, escapes).FirstOrDefault();

    /// <summary>Every escaping use of <paramref name="local"/>, in source order.</summary>
    public static IEnumerable<SyntaxNode> Escapes(ILocalSymbol local, SemanticModel model, EscapeOracle escapes)
        => local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is { } decl
            ? TrackedEscapes(local, Callable(decl), model, escapes) : [];

    static SyntaxNode Callable(SyntaxNode node)
        => node.Ancestors().FirstOrDefault(a =>
            a is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax)
            ?? node.SyntaxTree.GetRoot();

    // The `new`s an expression can yield when all it can yield is a fresh `new`
    // or null, through parentheses and the arms of a choice; else null.
    internal static List<BaseObjectCreationExpressionSyntax>? Births(ExpressionSyntax e)
    {
        switch (e)
        {
            case ParenthesizedExpressionSyntax p: return Births(p.Expression);
            case BaseObjectCreationExpressionSyntax oc: return [oc];
            case ConditionalExpressionSyntax c when Births(c.WhenTrue) is { } t && Births(c.WhenFalse) is { } f:
                t.AddRange(f);
                return t;
            default: return e.IsKind(SyntaxKind.NullLiteralExpression) ? [] : null;
        }
    }

    static bool IsRebirth(AssignmentExpressionSyntax a)
        => a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Parent is ExpressionStatementSyntax
            && Births(a.Right) != null;

    /// <summary>The statements that rebind a local or parameter to a fresh
    /// object: `x = new T(...);`, or a choice of them.</summary>
    public static IEnumerable<AssignmentExpressionSyntax> Rebirths(ISymbol variable, SemanticModel model)
        => (Callable(variable)?.DescendantNodes().OfType<AssignmentExpressionSyntax>() ?? []).Where(a =>
            IsRebirth(a) && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(a.Left).Symbol, variable));

    /// <summary>The `new` sites that give a pointer local an object beyond a
    /// plain `T? x = new T(...)` declaration (docs/byref.md, per-site storage):
    /// the arms of a choice in its initializer, and every rebirth.</summary>
    public static List<BaseObjectCreationExpressionSyntax> BirthSites(ILocalSymbol local, VariableDeclaratorSyntax decl,
        SemanticModel model)
    {
        var sites = decl.Initializer?.Value is { } init and not BaseObjectCreationExpressionSyntax
            ? Births(init) ?? [] : [];
        foreach (var a in Rebirths(local, model))
            sites.AddRange(Births(a.Right)!);
        return sites;
    }

    static SyntaxNode? Callable(ISymbol variable)
        => variable.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is { } decl ? Callable(decl) : null;

    /// <summary>The root and every pointer, `ref` or view local that may name its
    /// object or part of it: an over-approximation of the borrow locals
    /// (docs/byref.md), by an initializer that mentions the root or an earlier
    /// such local.</summary>
    public static HashSet<ISymbol> Names(ISymbol root, SemanticModel model)
    {
        var names = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { root };
        // document order is lexical order: an initializer can only mention what precedes it
        foreach (var d in Callable(root)?.DescendantNodes().OfType<VariableDeclaratorSyntax>() ?? [])
            if (d.Initializer != null
                && model.GetDeclaredSymbol(d) is ILocalSymbol local && (local.Type.IsReferenceType || local.IsRef || ObjectModel.IsView(local.Type))
                && d.Initializer.Value.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                    .Any(id => model.GetSymbolInfo(id).Symbol is { } s && names.Contains(s)))
                names.Add(local);
        return names;
    }

    /// <summary>Fails loud when the constructor a `new` runs may keep `this`
    /// (docs/memory.md).</summary>
    public static void RejectKeptThis(BaseObjectCreationExpressionSyntax oc, SemanticModel model,
        EscapeOracle escapes)
    {
        if (model.GetSymbolInfo(oc).Symbol is IMethodSymbol ctor && escapes(ctor, -1))
            throw new TranspileException(
                $"`{oc}` at {oc.GetLocation().GetLineSpan()} is built in storage that is reclaimed, but the constructor "
                + $"of `{ctor.ContainingType.Name}` may keep `this` - only a [Collected] object or a static inline member "
                + "may be built by a constructor that does (docs/memory.md)");
    }

    /// <summary>Whether the tracked parameter escapes the callee body - the
    /// (method, position>=0) summary case.</summary>
    public static bool ParameterEscapesBody(IParameterSymbol parameter, SyntaxNode body, SemanticModel model,
        EscapeOracle escapes)
        => TrackedEscapes(parameter, body, model, escapes).Any();

    /// <summary>The first escaping use of an [Owned] parameter inside its own
    /// body - the callee owns it, so its uses classify exactly like an owned
    /// local's (docs/memory.md Tier 1 slice 4).</summary>
    public static IEnumerable<SyntaxNode> Escapes(IParameterSymbol parameter, SyntaxNode body, SemanticModel model, EscapeOracle escapes)
        => TrackedEscapes(parameter, body, model, escapes);

    static IEnumerable<SyntaxNode> TrackedEscapes(ISymbol tracked, SyntaxNode scope, SemanticModel model,
        EscapeOracle escapes)
        => scope.DescendantNodes().OfType<IdentifierNameSyntax>().Where(id =>
            SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, tracked)
            // A lambda/local function captures by reference ([&]) and may
            // outlive the frame, so any use of the pointer inside a closure
            // escapes - the same rule the receiver walk applies.
            && (InClosure(id, scope) || RefEscapes(id, model) || PointerUseEscapes(id, model, escapes)));

    // A `ref` that mentions the object may reach into it: a ref local taking it is one more name (Names).
    static bool RefEscapes(SyntaxNode use, SemanticModel model)
    {
        if (use.FirstAncestorOrSelf<RefExpressionSyntax>() is not { } re) return false;
        if (re.Parent is not EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax d }
            || model.GetDeclaredSymbol(d) is not ILocalSymbol alias)
            return true;
        return Callable(d).DescendantNodes().OfType<IdentifierNameSyntax>().Any(id =>
            SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, alias) && RefEscapes(id, model));
    }

    // A use of a pointer VALUE expression, classified by the context it sits in.
    // Internal: [Owned]-field reads classify through the same context rules
    // (OwnedContract, docs/memory.md Tier 1 slice 3).
    internal static bool PointerUseEscapes(ExpressionSyntax e, SemanticModel model, EscapeOracle escapes)
        => e.Parent switch
        {
            // `p.member` / `p[i]`: a field is a borrow; a method call, or a
            // property/indexer access (which desugars to an accessor call on the
            // receiver), borrows when that callee keeps its receiver caged.
            MemberAccessExpressionSyntax ma when ma.Expression == e => MemberEscapes(ma, model, escapes),
            ElementAccessExpressionSyntax ea when ea.Expression == e => MemberEscapes(ea, model, escapes),
            // `f(p)` / `new T(p)`: borrows when the callee keeps that parameter caged.
            ArgumentSyntax arg => ArgumentEscapes(arg, model, escapes),
            // `p == null` / `p != null`: a guard reads the pointer, never keeps it.
            BinaryExpressionSyntax b when NullGuard(b) => false,
            // a borrowed result nobody receives
            ExpressionStatementSyntax => false,
            // `p = new T(...);` rebinds: the object it named is abandoned in place, not passed on
            AssignmentExpressionSyntax a when a.Left == e && IsRebirth(a) => false,
            // `T? g = p;` borrows as long as no use of the new name escapes either
            EqualsValueClauseSyntax
            {
                Parent: VariableDeclaratorSyntax
                {
                    Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } second
                } d
            } when second.Type.IsVar || ObjectModel.IsPointer(second.Type, model) => model.GetDeclaredSymbol(d) is not ILocalSymbol alias || FirstEscape(alias, model, escapes) != null,
            // A return, an alias store, a cast, a capture - every other shape escapes.
            _ => true,
        };

    // A member access on the pointer as receiver (`p.member`, `p[i]`, or a bare
    // `member` = this.member): a field borrows; a method call, or a property or
    // indexer access (its getter/setter is a method call on the receiver),
    // recurses; a method-group capture and anything unrecognized escapes.
    static bool MemberEscapes(ExpressionSyntax node, SemanticModel model, EscapeOracle escapes)
        => model.GetSymbolInfo(node).Symbol switch
        {
            // A field embedded BY VALUE is part of the owned object's storage, so
            // its own uses classify like the receiver's: a method on it can hand
            // out `this` (an interior pointer into the backing), a ref/in argument
            // or address-of takes its address. A scalar/pointer field's value is
            // unrelated to the backing - reading it is always a borrow.
            IFieldSymbol f when ObjectModel.IsByValueObject(f.Type) => ByValueUseEscapes(node, model, escapes),
            IFieldSymbol => false,
            // A callee that hands out a held field returns a borrow of its
            // receiver: the result's own use is a use of the receiver.
            IMethodSymbol m when node.Parent is InvocationExpressionSyntax inv && inv.Expression == node
                => RunsOn(inv, m) || escapes(m, -1) || (OwnedContract.ReturnsHeldField(m) && PointerUseEscapes(inv, model, escapes)),
            IPropertySymbol prop => PropertyReceiverEscapes(prop, node, escapes)
                || (prop.GetMethod is { } getter && OwnedContract.ReturnsHeldField(getter)
                    && AccessMode(node).Read && PointerUseEscapes(node, model, escapes)),
            _ => true,   // a method group captures the receiver; an event, the rest
        };

    // The uses of an embedded value that never take its address: a further
    // member access recurses (a nested value field, a method's receiver summary,
    // an accessor), a plain argument/return/assignment/initializer copies it.
    // ref/in/out arguments, address-of and anything unrecognized escape.
    static bool ByValueUseEscapes(ExpressionSyntax e, SemanticModel model, EscapeOracle escapes)
        => e.Parent switch
        {
            MemberAccessExpressionSyntax ma when ma.Expression == e => MemberEscapes(ma, model, escapes),
            ElementAccessExpressionSyntax ea when ea.Expression == e => MemberEscapes(ea, model, escapes),
            ArgumentSyntax arg => !arg.RefKindKeyword.IsKind(SyntaxKind.None),
            AssignmentExpressionSyntax or EqualsValueClauseSyntax or ReturnStatementSyntax
                or ArrowExpressionClauseSyntax => false,
            _ => true,
        };

    // A property/indexer access: the read calls the getter and the write the
    // setter, each a method call on the pointer as receiver, so the pointer
    // escapes iff an invoked accessor lets its receiver escape (or is opaque - a
    // native accessor resolves to no body and escapes upstream). A write with no
    // setter is a constructor's store to its get-only auto-property's backing
    // field - unless the property returns a ref, which the write goes through.
    static bool PropertyReceiverEscapes(IPropertySymbol prop, ExpressionSyntax access,
        EscapeOracle escapes)
    {
        var (read, write) = AccessMode(access);
        if (read && (prop.GetMethod is not { } g || escapes(g, -1))) return true;
        if (write && (prop.SetMethod is { } s ? escapes(s, -1) : prop.RefKind != RefKind.None)) return true;
        return false;
    }

    // Whether a member access reads its target, writes it, or both.
    static (bool Read, bool Write) AccessMode(ExpressionSyntax access) => access.Parent switch
    {
        AssignmentExpressionSyntax a when a.Left == access
            => a.OperatorToken.IsKind(SyntaxKind.EqualsToken) ? (false, true) : (true, true),
        PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax => (true, true),
        _ => (true, false),
    };

    internal static bool ArgumentEscapes(ArgumentSyntax arg, SemanticModel model, EscapeOracle escapes)
    {
        // nameof(x) is a compile-time string; its operand's value is never read.
        if (arg.Parent is BaseArgumentListSyntax { Parent: InvocationExpressionSyntax nameofInv }
            && nameofInv.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" }
            && model.GetConstantValue(nameofInv).HasValue)
            return false;
        // ref/out/in hands the callee the caller's pointer variable itself (to
        // rebind or alias) - not a borrow.
        if (!arg.RefKindKeyword.IsKind(SyntaxKind.None)) return true;
        if (arg.Parent is not BaseArgumentListSyntax list || list.Parent is not { } call
            || model.GetSymbolInfo(call).Symbol is not IMethodSymbol callee)
            return true;
        int index = ParamIndex(arg, list, callee);
        if (index < 0 || index >= callee.Parameters.Length) return true;
        var p = callee.Parameters[index];
        // Only a pointer parameter can carry the pointer out; a by-value parameter
        // takes a copy (the pointer does not escape through it), but proving that
        // copy emission is Tier-1 work, so a non-pointer param is conservatively an
        // escape. A params array is an aggregate the callee may retain wholesale.
        if (p.IsParams || !ObjectModel.IsPointer(p.Type)) return true;
        // An [Owned] parameter takes ownership - the value escapes the caller's
        // frame unconditionally (the callee will free it); the sanctioned
        // transfer shapes re-legitimize specific sites (OwnedContract).
        if (MemberMarkers.IsOwnedParam(p)) return true;
        // a task the kernel starts keeps what it is started with
        if (RunsOn(call, callee) || callee.ContainingType?.ToDisplayString() == "MinuteOS.KernelTask") return true;
        return escapes(callee, index, held: Holder(call, model) is { } holder && FirstEscape(holder, model, escapes) == null);
    }

    // `T? d = new T(p)`: `p` is in scope where `d` is declared, so it outlives `d`
    static ILocalSymbol? Holder(SyntaxNode call, SemanticModel model)
        => call is BaseObjectCreationExpressionSyntax
        {
            Parent: EqualsValueClauseSyntax
            {
                Parent: VariableDeclaratorSyntax
                {
                    Parent: VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax } holder
                } d
            }
        } && ObjectModel.IsPointer(holder.Type, model) ? model.GetDeclaredSymbol(d) as ILocalSymbol : null;

    // A task nobody awaits may still run when the scope of what it was given ends: its frame keeps that.
    internal static bool RunsOn(SyntaxNode call, IMethodSymbol callee)
    {
        if (callee.ReturnType is not { Name: "Task" or "ValueTask", ContainingNamespace: var ns } || ns?.ToDisplayString() != "System.Threading.Tasks")
            return false;
        var whole = call;
        while (whole.Parent is ParenthesizedExpressionSyntax) whole = whole.Parent;
        return whole.Parent is not AwaitExpressionSyntax;
    }

    /// <summary>Whether a constructor only borrows its parameter or keeps it, by `f = p;`, in fields of its own object that `borrowField` accepts.</summary>
    public static bool ParameterHeld(IParameterSymbol parameter, SyntaxNode body, SemanticModel model, EscapeOracle escapes,
        Func<IFieldSymbol, bool> borrowField)
    {
        foreach (var id in Uses(parameter, body, model))
        {
            if (InClosure(id, body) || RefEscapes(id, model)) return false;
            if (id.Parent is AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression, Parent: ExpressionStatementSyntax } store
                && OwnField(store.Left, model) is { } field)
            {
                if (!borrowField(field)) return false;
            }
            else if (PointerUseEscapes(id, model, escapes)) return false;
        }
        return true;
    }

    /// <summary>For the message at a refused use: the store, when it is an argument its callee keeps in a field (docs/byref.md).</summary>
    public static string Kept(SyntaxNode use, SemanticModel model)
    {
        if (use.Parent is not ArgumentSyntax { Parent: BaseArgumentListSyntax { Parent: { } call } list } arg
            || model.GetSymbolInfo(call).Symbol is not IMethodSymbol callee)
            return "";
        int index = ParamIndex(arg, list, callee) + (callee.ReducedFrom != null ? 1 : 0);
        if (MiddleEnd.CalleeBody(callee.ReducedFrom ?? callee) is not { } cb || index < 0 || index >= cb.Params.Count)
            return "";
        var inner = model.Compilation.GetSemanticModel(cb.Body.SyntaxTree);
        var store = Uses(inner.GetDeclaredSymbol(cb.Params[index])!, cb.Body, inner)
            .Select(id => id.Parent as AssignmentExpressionSyntax).FirstOrDefault(a => a?.Right is IdentifierNameSyntax kept && a.Left != kept);
        return store == null ? ""
            : $", which `{callee.ContainingType.Name}` keeps in `{store.Left}` at {store.GetLocation().GetLineSpan()} "
            + "(docs/byref.md, stored borrows)";
    }

    // by definition: a field read through `Holder<int>` is the field of `Holder<T>`
    static IEnumerable<IdentifierNameSyntax> Uses(ISymbol tracked, SyntaxNode scope, SemanticModel model)
        => scope.DescendantNodes().OfType<IdentifierNameSyntax>().Where(id =>
            SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol?.OriginalDefinition, tracked.OriginalDefinition));

    // `f` or `this.f`: an instance field of the object the body runs on
    static IFieldSymbol? OwnField(ExpressionSyntax target, SemanticModel model)
        => target is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }
            && model.GetSymbolInfo(target).Symbol is IFieldSymbol { IsStatic: false } f ? f : null;

    /// <summary>Whether every read of a field inside <paramref name="type"/> only borrows its value.</summary>
    public static bool FieldOnlyBorrowed(IFieldSymbol field, SyntaxNode type, SemanticModel model, EscapeOracle escapes)
    {
        foreach (var id in Uses(field, type, model))
        {
            ExpressionSyntax read = id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id ? ma : id;
            if (read.Parent is AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } store && store.Left == read)
                continue;
            if (RefEscapes(read, model) || PointerUseEscapes(read, model, escapes)) return false;
        }
        return true;
    }

    // The parameter an argument binds to: a named argument by name, else by
    // position (the reduced form of an extension call already excludes the
    // receiver, so positional indexing lines up). Internal: the [Owned]-param
    // argument checks resolve through the same binding.
    internal static int ParamIndex(ArgumentSyntax arg, BaseArgumentListSyntax list, IMethodSymbol callee)
    {
        if (arg.NameColon?.Name.Identifier.Text is { } name)
        {
            for (int i = 0; i < callee.Parameters.Length; i++)
                if (callee.Parameters[i].Name == name) return i;
            return -1;
        }
        return list.Arguments.IndexOf(arg);
    }

    static bool NullGuard(BinaryExpressionSyntax b)
        => (b.IsKind(SyntaxKind.EqualsExpression) || b.IsKind(SyntaxKind.NotEqualsExpression))
        && (b.Right is LiteralExpressionSyntax || b.Left is LiteralExpressionSyntax);

    /// <summary>Whether an instance method's body lets its receiver (`this`)
    /// escape: a field access on the receiver is a borrow, a method call on the
    /// receiver or the receiver passed to a caged parameter recurses through
    /// <paramref name="escapes"/>, and a `this` used as a whole value or reached
    /// through a property/method-group, or any receiver reference inside a closure
    /// that may outlive the call, escapes.</summary>
    public static bool ReceiverEscapesBody(SyntaxNode body, SemanticModel model,
        EscapeOracle escapes)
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
            // A bare `field`/`M()`/`Prop` is a member access on the implicit
            // receiver; an explicit `this`/`base` IS the pointer value, so its own
            // context (including `f(this)`) classifies like any pointer use.
            bool escaped = member != null
                ? MemberEscapes((ExpressionSyntax)node, model, escapes)
                : PointerUseEscapes((ExpressionSyntax)node, model, escapes);
            if (escaped)
                return true;
        }
        return false;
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

    // Internal: the owned-return inference walks a body's OWN returns with the
    // same nested-callable exclusion (MiddleEnd.OwnsReturn).
    internal static bool InNestedCallable(SyntaxNode node, SyntaxNode body) => InClosure(node, body);

    static bool InClosure(SyntaxNode node, SyntaxNode body)
    {
        for (var a = node.Parent; a != null && a != body; a = a.Parent)
            if (a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                return true;
        return false;
    }
}
