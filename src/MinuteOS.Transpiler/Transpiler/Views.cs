using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>Views (docs/byref.md): a `ref struct` a call returns may view whatever the call was given, so it
/// lives no longer than the shortest-lived of that. Fails closed: such a view is let through only where it cannot outlive its source.</summary>
sealed class Views
{
    // shortest first
    enum Life { Statement, Body, Outlives }

    /// <summary>How long what an expression reaches lives, and the part of it that lives no longer (null: not followed); `Also` the other parts that do not.</summary>
    readonly record struct Source(Life Life, SyntaxNode? Of = null, SyntaxNode?[]? Also = null)
    {
        public IEnumerable<SyntaxNode?> Parts => (Also ?? []).Prepend(Of);
    }

    /// <summary>What a call is given: `At` is null for an implicit `this`; `Keeps` when the callee can write a view into it; `Type` and `Kind` as the callee takes it.</summary>
    readonly record struct Operand(ExpressionSyntax? At, Source From, bool Keeps, ITypeSymbol? Type = null, RefKind Kind = RefKind.None, bool Receiver = false);

    static readonly Source Lasting = new(Life.Outlives);

    readonly SemanticModel _model;
    readonly Func<IMethodSymbol, bool> _owns;

    Views(SemanticModel model, Func<IMethodSymbol, bool> owns) { _model = model; _owns = owns; }

    public static void Validate(SemanticModel model, SyntaxNode root, Func<IMethodSymbol, bool> owns)
    {
        var views = new Views(model, owns);
        foreach (var node in root.DescendantNodes())
        {
            if (node is ExpressionSyntax e) views.CheckUse(e);
            if (node is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax or ElementAccessExpressionSyntax or ConstructorInitializerSyntax)
                views.CheckKeepers(node);
        }
    }

    void CheckUse(ExpressionSyntax e)
    {
        Source from;
        if (e is RefExpressionSyntax taken) from = Place(taken.Expression);
        else if (IsViewHere(e) && !IsName(e)) from = Reach(e);
        else if (e is InvocationExpressionSyntax call && AsyncClassifier.IsTask(Type(e)))
        {
            from = Borrowed(call);
            // awaited, the frame keeps the locals that lies in (BodyIrBuilder.EmitAwaitInvocation); it can keep nothing else
            if (from.Life == Life.Body && e.Parent is AwaitExpressionSyntax && from.Parts.Where(part => InFrame(part) == null).ToList() is [var lost, ..])
                throw Refused(e, new(Life.Body, lost), ", and is in no local the frame can keep across the await");
        }
        else return;
        if (from.Life == Life.Outlives) return;
        if (e is AssignmentExpressionSyntax store && _model.GetSymbolInfo(store.Left).Symbol is not IDiscardSymbol)
            throw Refused(store.Right, from, $", and is stored in `{store.Left}`, which may outlive it: only a new local may name it");
        string? how = e.Parent switch
        {
            // the splitter may end a temporary before its statement does (docs/tac-ir.md), so its view has no safe use
            _ when from.Life == Life.Statement => ": name that in a local first",
            ParenthesizedExpressionSyntax or CastExpressionSyntax or BinaryExpressionSyntax or RefExpressionSyntax
                or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or ExpressionStatementSyntax
                or ArgumentSyntax { Parent: BaseArgumentListSyntax } => null,
            ConditionalExpressionSyntax c when c.Condition != e => null,
            ForEachStatementSyntax each when each.Expression == e => null,
            AssignmentExpressionSyntax => null,
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax d } when _model.GetDeclaredSymbol(d) is ILocalSymbol => null,
            AwaitExpressionSyntax => null,
            ReturnStatementSyntax or ArrowExpressionClauseSyntax or LambdaExpressionSyntax => ", and is returned",
            _ => ", and is used where it may outlive it",
        };
        if (how != null) throw Refused(e, from, how);
    }

    // A call may write a view of anything it is given into a view variable it can write.
    void CheckKeepers(SyntaxNode call)
    {
        var member = _model.GetSymbolInfo(call).Symbol;
        var operands = Operands(call, member).ToList();
        foreach (var keeper in operands.Where(o => o.Keeps))
        {
            string kept = $", and may be kept by `{keeper.At?.ToString() ?? "this"}`, which may outlive it";
            // what the call itself brings into being is one more thing the keeper can view
            if (call is BaseObjectCreationExpressionSyntax born && !IsView(born) || member is IMethodSymbol producer && _owns(producer))
                throw Refused((ExpressionSyntax)call, new(Life.Body, call), kept);
            foreach (var given in operands)
                if (given.At != keeper.At && given.From.Life != Life.Outlives)
                    throw Refused(given.At!, given.From, kept);
        }
    }

    TranspileException Refused(ExpressionSyntax at, Source from, string how)
    {
        string where = $"`{at}` at {at.GetLocation().GetLineSpan()}";
        if (from.Of == null) return new($"{where} is a view this check does not follow (docs/byref.md, views)");
        string dies = from.Life == Life.Statement ? "is a temporary" : "dies with this body";
        string what = from.Of == at ? dies : $"{(IsViewHere(at) ? "is a view of" : "leads into")} `{from.Of}`, which {dies}";
        return new($"{where} {what}{how} (docs/byref.md, views)");
    }

    /// <summary>What a call that yields a task holds until the task ends.</summary>
    Source Borrowed(InvocationExpressionSyntax call)
        => Operands(call, _model.GetSymbolInfo(call).Symbol).Aggregate(Lasting, (held, o) => Shorter(held, Lent(o)));

    // Not what a view the call returned could show: an `out` is held and an `in` is a copy. Of a pointer, a temporary the call is made on
    // and the by-value locals it points into are this check's; an object the body owns is the owner rules' to follow.
    Source Lent(Operand o)
        => o.Type == null || ObjectModel.IsView(o.Type) ? o.From
            : !Carries(o.Type) ? o.Kind is RefKind.None or RefKind.In ? Lasting : Place(o.At!)
            : o.From.Life == Life.Statement ? o.Receiver ? o.From : Lasting
            : o.From.Parts.Where(part => InFrame(part) != null && !Carries(Declared((ExpressionSyntax)part!))).ToArray() is [var first, .. var rest]
                ? new(Life.Body, first, rest) : Lasting;

    ISymbol? InFrame(SyntaxNode? part) => part != null && _model.GetSymbolInfo(part).Symbol is { } named and (ILocalSymbol or IParameterSymbol) ? named : null;

    /// <summary>The by-value locals what an expression yields leads into: a `ref` local, a view and a pointer are one more name of them,
    /// so a use of one is a use of them.</summary>
    internal static IEnumerable<ISymbol> Named(ExpressionSyntax alias, SemanticModel model, Func<IMethodSymbol, bool> owns)
    {
        bool bound = model.GetSymbolInfo(alias).Symbol is ILocalSymbol { IsRef: true };
        if (!bound && !Carries(Held.Type(alias, model))) return [];
        var views = new Views(model, owns);
        return (bound ? views.Place(alias) : views.Value(alias)) is { Life: Life.Body } source
            ? source.Parts.Where(part => part is ExpressionSyntax at && !Carries(views.Declared(at))).Select(views.InFrame).OfType<ISymbol>() : [];
    }

    /// <summary>The `stackalloc` a view leads to, itself or through the views it was made from. A store can add none (CheckUse).</summary>
    internal static ExpressionSyntax? Stacked(ILocalSymbol view, SemanticModel model, Func<IMethodSymbol, bool> owns)
        => view.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: var made } && Carries(view.Type)
            ? new Views(model, owns).Reach(made).Parts.OfType<StackAllocArrayCreationExpressionSyntax>().FirstOrDefault() : null;

    /// <summary>The locals an awaited call holds until it ends, for its frame to keep.</summary>
    internal static IEnumerable<ISymbol> Kept(InvocationExpressionSyntax call, SemanticModel model, Func<IMethodSymbol, bool> owns)
    {
        var views = new Views(model, owns);
        return views.Borrowed(call) is { Life: Life.Body } held ? held.Parts.Select(views.InFrame).OfType<ISymbol>() : [];
    }

    ITypeSymbol? Type(ExpressionSyntax e) => _model.GetTypeInfo(e).Type;
    bool IsView(ExpressionSyntax e) => ObjectModel.IsView(Type(e));

    // a conversion is no syntax: `return v;` may build the view
    bool IsViewHere(ExpressionSyntax e) => IsView(e) || ObjectModel.IsView(_model.GetTypeInfo(e).ConvertedType);

    // a type, a discard, or the member name of an access: the access as a whole is the expression
    bool IsName(ExpressionSyntax e)
        => e is DeclarationExpressionSyntax or TypeSyntax and not NameSyntax
            || e.Parent is MemberAccessExpressionSyntax access && access.Name == e
            || _model.GetSymbolInfo(e).Symbol is ITypeSymbol or IDiscardSymbol;

    // a [ByVal] class held by value is storage, not a reference to any
    static bool Carries(ITypeSymbol? t)
        => ObjectModel.IsPointer(t) || ObjectModel.IsView(t) || t is { IsReferenceType: true } && !ObjectModel.IsByValueObject(t);

    // declared types decide: flow analysis strips the `?` that tells a [ByVal] pointer from a value
    ITypeSymbol? Declared(ExpressionSyntax e) => _model.GetSymbolInfo(e).Symbol switch
    {
        ILocalSymbol l => Held.Type(l, _model),
        IParameterSymbol p => p.Type,
        IFieldSymbol f => f.Type,
        IPropertySymbol p => p.Type,
        IMethodSymbol m when e is InvocationExpressionSyntax => m.ReturnType,
        _ => Held.Type(e, _model),
    };

    // The emitter passes by reference only what is written `ref`, `out` or `ref readonly`, and copies an extension block's receiver.
    static bool ByReference(IParameterSymbol p)
        => p.RefKind is RefKind.Ref or RefKind.Out or RefKind.RefReadOnlyParameter && !SymbolEqualityComparer.Default.Equals(p.ContainingType?.ExtensionParameter, p);

    // of two that die with the body, each part does
    static Source Shorter(Source a, Source b)
        => b.Life < a.Life ? b : a.Life < b.Life || a.Life != Life.Body ? a : a with { Also = [.. a.Also ?? [], .. b.Parts] };

    static ExpressionSyntax? Receiver(SyntaxNode call) => call switch
    {
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax called } => called.Expression,
        MemberAccessExpressionSyntax read => read.Expression,
        ElementAccessExpressionSyntax indexed => indexed.Expression,
        _ => null,
    };

    static SeparatedSyntaxList<ArgumentSyntax> Arguments(SyntaxNode call) => call switch
    {
        InvocationExpressionSyntax i => i.ArgumentList.Arguments,
        BaseObjectCreationExpressionSyntax { ArgumentList: { } list } => list.Arguments,
        ElementAccessExpressionSyntax e => e.ArgumentList.Arguments,
        ConstructorInitializerSyntax chained => chained.ArgumentList.Arguments,
        _ => default,
    };

    // The parameters decide, not the keywords: `in` is passed without one, and an extension's receiver is its first.
    IEnumerable<Operand> Operands(SyntaxNode call, ISymbol? member)
    {
        var own = member?.ContainingType;
        bool instance = member is { IsStatic: false } and not IMethodSymbol { MethodKind: MethodKind.Constructor };
        if (instance && Receiver(call) is { } receiver)
        {
            var type = Declared(receiver);
            yield return ((member as IMethodSymbol)?.ReducedFrom?.Parameters[0] ?? own?.ExtensionParameter) is { } self
                ? Given(receiver, self.RefKind, self.Type) with { Receiver = true }
                : Carries(type) ? new(receiver, Value(receiver), ObjectModel.IsView(type) && Writes(member!, type!), type, RefKind.None, true)
                : new(receiver, Place(receiver), false, type, RefKind.Ref, true);
        }
        // inside a view, a call on `this` or a chained constructor writes the view the caller holds
        else if (ObjectModel.IsView(own) && (call is ConstructorInitializerSyntax || (instance && Writes(member!, own!))))
            yield return new(null, Lasting, true);

        var parameters = member switch { IMethodSymbol m => m.Parameters, IPropertySymbol p => p.Parameters, _ => [] };
        var arguments = Arguments(call);
        for (int i = 0; i < arguments.Count; i++)
        {
            var a = arguments[i];
            var parameter = a.NameColon is { Name.Identifier.Text: var name } ? parameters.FirstOrDefault(p => p.Name == name)
                : i < parameters.Length ? parameters[i] : parameters.LastOrDefault();
            // a call with no symbol - a function pointer - is read by its keywords
            yield return parameter != null ? Given(a.Expression, parameter.RefKind, parameter.Type)
                : Type(a.Expression) is { } given ? Given(a.Expression, a.RefKindKeyword.Kind() switch
                {
                    SyntaxKind.RefKeyword => RefKind.Ref, SyntaxKind.OutKeyword => RefKind.Out, SyntaxKind.InKeyword => RefKind.In, _ => RefKind.None,
                }, given)
                : new(a.Expression, new(Life.Statement), false);
        }
    }

    Operand Given(ExpressionSyntax e, RefKind kind, ITypeSymbol type)
    {
        bool view = ObjectModel.IsView(type);
        return kind switch
        {
            // written before it is read
            RefKind.Out => new(e, Lasting, view && _model.GetSymbolInfo(e).Symbol is not IDiscardSymbol, type, kind),
            RefKind.None => new(e, Carries(type) || Carries(Declared(e)) ? Reach(e) : Lasting, false, type, kind),
            _ => new(e, view ? Value(e) : Place(e), view && kind == RefKind.Ref, type, kind),
        };
    }

    static bool Writes(ISymbol member, ITypeSymbol receiver)
        => receiver is ITypeParameterSymbol
            || (member switch
            {
                IPropertySymbol p => p.GetMethod is { IsReadOnly: false } || p.SetMethod is { IsReadOnly: false },
                _ => !((IMethodSymbol)member).IsReadOnly,
            }
            && receiver.GetMembers().OfType<IFieldSymbol>().Any(f => !f.IsStatic && (f.RefKind != RefKind.None || ObjectModel.IsView(f.Type))));

    Source Shortest(SyntaxNode call, ISymbol? member)
        => Operands(call, member).Aggregate(Lasting, (shortest, o) => Shorter(shortest, o.From));

    Source Whole(ExpressionSyntax container) => Carries(Declared(container)) ? Value(container) : Place(container);

    /// <summary>An expression as its context takes it: a user conversion is a call on its operand.</summary>
    Source Reach(ExpressionSyntax e)
        => _model.GetConversion(e) is { IsUserDefined: true, MethodSymbol.Parameters: [var operand] }
            ? operand.RefKind != RefKind.None && !ObjectModel.IsView(operand.Type) ? Place(e) : Carries(Declared(e)) ? Value(e) : Lasting
            : Value(e);

    /// <summary>How long what a reference or a view leads to lives.</summary>
    Source Value(ExpressionSyntax e)
    {
        switch (e)
        {
            case ParenthesizedExpressionSyntax p: return Value(p.Expression);
            case CastExpressionSyntax c: return Reach(c.Expression);
            case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } sure: return Value(sure.Operand);
            case ConditionalExpressionSyntax c: return Shorter(Reach(c.WhenTrue), Reach(c.WhenFalse));
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } b: return Shorter(Value(b.Left), Value(b.Right));
            case BinaryExpressionSyntax b when IsView(b) && _model.GetSymbolInfo(b).Symbol is IMethodSymbol { Parameters: [var left, var right] }:
                return Shorter(Given(b.Left, left.RefKind, left.Type).From, Given(b.Right, right.RefKind, right.Type).From);
            case AssignmentExpressionSyntax a:
                return _model.GetSymbolInfo(a).Symbol is IMethodSymbol { Parameters: [var target, var operand] }
                    ? Shorter(Given(a.Left, target.RefKind, target.Type).From, Given(a.Right, operand.RefKind, operand.Type).From)
                    : Reach(a.Right);
            case LiteralExpressionSyntax or DefaultExpressionSyntax or ThisExpressionSyntax or BaseExpressionSyntax: return Lasting;
            // C# lets a `stackalloc` span live to the end of its method; the emitted array ends with its block
            case StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax: return new(Life.Body, e);
            // a [ByVal] `new` in a pointer's place is a pointer its program manages
            case BaseObjectCreationExpressionSyntax created:
                return IsView(created) ? _model.GetSymbolInfo(created).Symbol is { } built ? Shortest(created, built) : Lasting
                    : ObjectModel.IsReferenceClass(Type(created)) ? new(Life.Statement, created) : Lasting;
        }
        var symbol = _model.GetSymbolInfo(e).Symbol;
        switch (symbol)
        {
            case ILocalSymbol local: return Local(local, e);
            case IParameterSymbol p:
                return MemberMarkers.IsOwnedParam(p) || (!ByReference(p) && ObjectModel.IsByValueObject(p.Type) && !ObjectModel.IsView(p.Type))
                    || TacEscape.Rebirths(p, _model).Any() ? new(Life.Body, e) : Lasting;
            // what a field holds is immortal (docs/byref.md, stored borrows); what lies in its container dies with that
            case IFieldSymbol f:
                return e is MemberAccessExpressionSyntax through && !f.IsStatic
                    && (OwnedContract.HeldType(f) != null || ObjectModel.IsView(f.Type) || ObjectModel.IsByValueObject(f.Type))
                    ? Whole(through.Expression) : Lasting;
            // what a delegate was made from is not among what its call is given
            case IMethodSymbol { MethodKind: not MethodKind.DelegateInvoke } or IPropertySymbol when IsView(e)
                && e is InvocationExpressionSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or IdentifierNameSyntax:
                return Shortest(e, symbol);
            case IMethodSymbol m when e is InvocationExpressionSyntax && !IsView(e): return Result(m, e);
            case IPropertySymbol { GetMethod: { } getter }: return Result(getter, e);
        }
        return IsView(e) ? new(Life.Statement) : Lasting;
    }

    Source Result(IMethodSymbol callee, ExpressionSyntax call)
        => _owns(callee) ? new(Life.Statement, call)
            : OwnedContract.ReturnsHeldField(callee) && Receiver(call) is { } receiver ? Whole(receiver)
            : Lasting;

    Source Local(ILocalSymbol local, ExpressionSyntax at)
    {
        bool view = local.IsRef || ObjectModel.IsView(local.Type);
        if (!view && TacEscape.Rebirths(local, _model).Any()) return new(Life.Body, at);
        switch (local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax())
        {
            case ForEachStatementSyntax each: return view ? Whole(each.Expression) : Lasting;
            // every store into a view that exists is held to outlive the body (CheckUse, CheckKeepers)
            case VariableDeclaratorSyntax { Initializer: null }:
            case SingleVariableDesignationSyntax { Parent: DeclarationExpressionSyntax { Parent: ArgumentSyntax { Parent: BaseArgumentListSyntax } } }:
                return Lasting;
            case VariableDeclaratorSyntax { Initializer.Value: var init }:
                if (local.IsRef) return Place(init);
                if (view) return Reach(init);
                return TacEscape.Births(init) is { Count: > 0 } || (_model.GetSymbolInfo(init).Symbol is IMethodSymbol m && _owns(m))
                    ? new(Life.Body, at) : Value(init);
        }
        return new(Life.Body, at);
    }

    /// <summary>How long the storage an expression names lives: what a `ref` to it, or a member called on it, can view.</summary>
    Source Place(ExpressionSyntax e)
    {
        switch (e)
        {
            case ParenthesizedExpressionSyntax p: return Place(p.Expression);
            case RefExpressionSyntax r: return Place(r.Expression);
            case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } sure: return Place(sure.Operand);
            case ConditionalExpressionSyntax c: return Shorter(Place(c.WhenTrue), Place(c.WhenFalse));
            case ThisExpressionSyntax or BaseExpressionSyntax: return Lasting;
            // a raw pointer's target is whatever its author says (the floor)
            case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PointerIndirectionExpression }: return Lasting;
        }
        var symbol = _model.GetSymbolInfo(e).Symbol;
        // built-in indexing: a raw pointer's target is the floor too; a fixed buffer lies in its container
        if (symbol == null && e is ElementAccessExpressionSyntax element)
            return Type(element.Expression) is IPointerTypeSymbol && _model.GetSymbolInfo(element.Expression).Symbol is not IFieldSymbol { IsFixedSizeBuffer: true }
                ? Lasting : Whole(element.Expression);
        switch (symbol)
        {
            case ILocalSymbol local: return local.IsRef || ObjectModel.IsView(local.Type) ? Local(local, e) : new(Life.Body, e);
            case IParameterSymbol p: return ByReference(p) || ObjectModel.IsView(p.Type) ? Lasting : new(Life.Body, e);
            // through `->` as through `*` and an index
            case IFieldSymbol f:
                return e is MemberAccessExpressionSyntax through && !f.IsStatic && !e.IsKind(SyntaxKind.PointerMemberAccessExpression) ? Whole(through.Expression) : Lasting;
            case IMethodSymbol { RefKind: not RefKind.None } or IPropertySymbol { RefKind: not RefKind.None }: return Shortest(e, symbol);
        }
        // a result, a `new`, a cast, a `default`: a copy
        return new(Life.Statement, e);
    }
}
