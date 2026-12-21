using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

/// <summary>The end of a borrow of what an owned slot holds (docs/handoff.md, C). It fails closed: a value that
/// reaches a slot goes only where this follows it, and code this cannot follow may empty any slot.</summary>
sealed class SlotBorrows
{
    enum End { Consumed, Returned, Refused }

    /// <summary>Where a value that reaches a slot is written: a local or a parameter, or (no name) what the body runs on.</summary>
    readonly record struct Store(ISymbol? Name, SyntaxNode At);

    sealed record Flow(IOperation Source, List<IOperation> Through, End End, string? How, List<Store> Stores, List<IOperation> Handed);

    enum Where { Name, Self, Nowhere, Unknown }

    readonly SemanticModel _model;
    readonly SyntaxNode _member;
    readonly HashSet<IOperation> _roots;
    readonly List<IOperation> _ops;
    readonly Func<IMethodSymbol, bool> _yields, _owns;
    readonly EscapeOracle _escapes;
    readonly Dictionary<ISymbol, List<SyntaxNode>> _bound = new(SymbolEqualityComparer.Default);
    readonly List<SyntaxNode> _self = new();
    readonly HashSet<SyntaxNode> _unseenWrites = new();

    SlotBorrows(SemanticModel model, SyntaxNode member, Func<IMethodSymbol, bool> yields, Func<IMethodSymbol, bool> owns, EscapeOracle escapes)
    {
        (_model, _member, _roots, _yields, _owns, _escapes) = (model, member, Roots(member, model), yields, owns, escapes);
        _ops = _roots.SelectMany(r => r.DescendantsAndSelf()).ToList();
        Bind();
    }

    public static void Validate(SemanticModel model, SyntaxNode root, MiddleEnd middleEnd)
    {
        if (!middleEnd.HasSlots) return;
        foreach (var handler in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            if (InterruptContract.IsInterrupt(handler, model) && model.GetDeclaredSymbol(handler) is { } entered && middleEnd.Empties(entered))
                throw new TranspileException(
                    $"interrupt handler `{entered.Name}` at {handler.Identifier.GetLocation().GetLineSpan()} may empty a slot - it can "
                    + "run between any two steps of a task that is using what the slot holds (docs/handoff.md)");
        // C++ runs an `[Operator]` wherever its token stands between operands it takes: no call C# bound, so none this check sees
        foreach (var chosen in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            if (MemberMarkers.OperatorToken(chosen, model) != null && model.GetDeclaredSymbol(chosen) is { } run && (middleEnd.Empties(run) || middleEnd.Yields(run)))
                throw new TranspileException(
                    $"`[Operator]` method `{run.Name}` at {chosen.Identifier.GetLocation().GetLineSpan()} may empty a slot or hand out what one holds - "
                    + "the emitted code runs it where C# runs an operator of its own, and this check sees nothing (docs/handoff.md)");
        foreach (var declared in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            if (model.GetDeclaredSymbol(declared) is { } held && ObjectModel.IsByValueObject(held)
                && held.InstanceConstructors.Any(c => InterruptContract.TakesNothing(c) && (middleEnd.Empties(c) || middleEnd.Yields(c))))
                throw new TranspileException(
                    $"`{held.Name}` at {declared.Identifier.GetLocation().GetLineSpan()} is held by value, and making one with no arguments may empty "
                    + "a slot or take what one holds - the emitted code makes one wherever a value of the type is declared, where C# runs "
                    + "nothing and this check sees nothing (docs/handoff.md)");
        // C++ runs a base's constructor before the slot is null, on storage C# has zeroed: a fill from there would release what was never held.
        foreach (var declared in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            if (model.GetDeclaredSymbol(declared) is { } holder && holder.GetMembers().OfType<IFieldSymbol>().Any(MemberMarkers.IsSlot))
                for (var parent = holder.BaseType; parent is { SpecialType: SpecialType.None }; parent = parent.BaseType)
                    if (parent.InstanceConstructors.Any(c => !c.IsImplicitlyDeclared))
                        throw new TranspileException(
                            $"`{holder.Name}` at {declared.Identifier.GetLocation().GetLineSpan()} declares a slot and derives from `{parent.Name}`, which has "
                            + "a constructor - that runs before the slot is empty, and what it reached of the slot would be raw storage (docs/handoff.md)");
        // so is a member its initializer makes: C# makes it before the base's constructor runs, and one a constructor makes is still null there
        foreach (var declared in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            if (model.GetDeclaredSymbol(declared) is { } holder && holder.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => !f.IsStatic
                    && !InlineMembers.IsRaw(f) && HoldsSlot(InlineMembers.CreatedType(f))) is { } early)
                for (var parent = holder.BaseType; parent is { SpecialType: SpecialType.None }; parent = parent.BaseType)
                    if (parent.InstanceConstructors.Any(c => !c.IsImplicitlyDeclared))
                        throw new TranspileException(
                            $"`{holder.Name}` at {declared.Identifier.GetLocation().GetLineSpan()} makes `{early.Name}`, which holds a slot, by its initializer and "
                            + $"derives from `{parent.Name}`, which has a constructor - that runs before `{early.Name}` is made, where C# makes it first: "
                            + $"make it in the constructor of `{holder.Name}` (docs/handoff.md)");
        // its leading field stores run as initializers, in the order the fields are declared (docs/emit-policy.md): ahead of a slot's `= NULL`, and not as written
        foreach (var made in root.DescendantNodes().OfType<ConstructorDeclarationSyntax>())
            if (MemberMarkers.IsConstexpr(made, model) && model.GetDeclaredSymbol(made) is { } hoisted && (HoldsSlot(hoisted.ContainingType) || middleEnd.Empties(hoisted)))
                throw new TranspileException(
                    $"`[Constexpr]` constructor of `{hoisted.ContainingType.Name}` at {made.Identifier.GetLocation().GetLineSpan()} - `{hoisted.ContainingType.Name}` "
                    + "holds a slot, or the constructor may write one: its field stores run as initializers, in the order the fields are declared, "
                    + "before a slot is empty and not in the order written (docs/handoff.md)");
        foreach (var member in root.DescendantNodes().Where(n => n is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or BaseFieldDeclarationSyntax
                     or PrimaryConstructorBaseTypeSyntax))
            new SlotBorrows(model, member, middleEnd.Yields, middleEnd.OwnsReturn, middleEnd.Escapes)
                .Check(null, middleEnd, model.GetDeclaredSymbol(member.FirstAncestorOrSelf<TypeDeclarationSyntax>()!) is { IsValueType: true });
    }

    // A slot of the type's own, of a base, or of a member it holds inline.
    static bool HoldsSlot(INamedTypeSymbol? t)
    {
        for (; t is { SpecialType: SpecialType.None }; t = t.BaseType)
            if (t.GetMembers().OfType<IFieldSymbol>().Any(f => MemberMarkers.IsSlot(f) || !f.IsStatic && HoldsSlot(InlineMembers.CreatedType(f)))) return true;
        return false;
    }

    // The outermost operations inside a piece of syntax: a local function's own, not those of the member around it.
    static HashSet<IOperation> Roots(SyntaxNode member, SemanticModel model)
    {
        var roots = new HashSet<IOperation>();
        foreach (var n in member.DescendantNodesAndSelf())
            if (model.GetOperation(n) is { } op)
            {
                while (op.Parent is { } outer && member.Contains(outer.Syntax)) op = outer;
                roots.Add(op);
            }
        return roots;
    }

    public static bool BodyEmpties(SyntaxNode body, SemanticModel model, Func<IMethodSymbol, bool> empties)
        => Roots(body, model).SelectMany(r => r.DescendantsAndSelf()).Any(op => Empties(op, model, empties));

    public static bool BodyYields(IMethodSymbol member, SyntaxNode body, SemanticModel model,
        Func<IMethodSymbol, bool> yields, Func<IMethodSymbol, bool> owns)
    {
        var borrows = new SlotBorrows(model, body, yields, owns, (_, _, _) => false);
        var handed = member.ContainingType is { TypeKind: TypeKind.Extension, ExtensionParameter: { } receiver } ? member.Parameters.Append(receiver) : member.Parameters;
        return handed.Any(p => p.RefKind is RefKind.Ref or RefKind.Out && borrows._bound.ContainsKey(p))
            || member.ContainingType.IsValueType && borrows._self.Count > 0
            // an owner is a new object, not a borrow
            || !owns(member) && borrows._ops.Where(op => borrows.Closure(op) == null && borrows.IsSource(op)).Any(op => borrows.Follow(op).End == End.Returned);
    }

    /// <summary>Whether a value of this type can refer to an object: anything but plain data.</summary>
    static bool Refers(ITypeSymbol? t) => t switch
    {
        null or IPointerTypeSymbol or IFunctionPointerTypeSymbol or ITypeParameterSymbol or IErrorTypeSymbol => true,
        { IsReferenceType: true } or { IsRefLikeType: true } => true,
        INamedTypeSymbol { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None } s
            => s.GetMembers().OfType<IFieldSymbol>().Any(f => !f.IsStatic && Refers(f.Type)),
        _ => false,
    };

    // A type parameter may stand for a class.
    static bool IsReference(ITypeSymbol? t) => t is { IsReferenceType: true } or ITypeParameterSymbol { IsValueType: false };

    // The members an operation runs, where its kind runs nothing else: none for a kind with no such rule.
    static IEnumerable<IMethodSymbol>? Runs(IOperation op, SemanticModel model)
    {
        IMethodSymbol?[]? run = op switch
        {
            IInvocationOperation i => [i.TargetMethod],
            IMethodReferenceOperation r => [r.Method],
            IObjectCreationOperation { Constructor: { } built } => [built],
            // a property that hands out a place has no setter: a store through it runs the getter
            IPropertyReferenceOperation { Property.RefKind: not RefKind.None } placed => [placed.Property.GetMethod],
            IPropertyReferenceOperation { Parent: ISimpleAssignmentOperation { IsRef: false } store } p when store.Target == p => [p.Property.SetMethod],
            IPropertyReferenceOperation { Parent: IAssignmentOperation or IIncrementOrDecrementOperation or ITupleOperation } p => [p.Property.GetMethod, p.Property.SetMethod],
            IPropertyReferenceOperation p => [p.Property.GetMethod],
            IConversionOperation c => [c.OperatorMethod],
            IUnaryOperation u => [u.OperatorMethod],
            // `&&` and `||` of a type's own ask its `true` or `false` first
            IBinaryOperation { OperatorMethod: { } both, OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr }
                => [both, .. both.ContainingType.GetMembers().OfType<IMethodSymbol>().Where(m => m.Name is "op_True" or "op_False")],
            IBinaryOperation b => [b.OperatorMethod],
            IIncrementOrDecrementOperation s => [s.OperatorMethod],
            ICompoundAssignmentOperation a => [a.OperatorMethod, a.InConversion.MethodSymbol, a.OutConversion.MethodSymbol],
            ICoalesceOperation c => [c.ValueConversion.MethodSymbol],
            // what a `foreach` calls is in no operation; the dialect disposes nothing
            // C# names `IEnumerator` for an array; the emitted loop walks it in place
            IForEachLoopOperation { Syntax: ForEachStatementSyntax each } when model.GetTypeInfo(each.Expression).Type is IArrayTypeSymbol
                => [model.GetForEachStatementInfo(each).ElementConversion.MethodSymbol],
            IForEachLoopOperation { Syntax: ForEachStatementSyntax each } when model.GetForEachStatementInfo(each) is var walk
                => [walk.GetEnumeratorMethod, walk.MoveNextMethod, walk.CurrentProperty?.GetMethod, walk.ElementConversion.MethodSymbol, walk.CurrentConversion.MethodSymbol],
            _ => null,
        };
        return run?.OfType<IMethodSymbol>();
    }

    // Operations that run no code of their own.
    static readonly HashSet<OperationKind> s_inert =
    [
        OperationKind.None, OperationKind.Block, OperationKind.VariableDeclarationGroup, OperationKind.VariableDeclaration,
        OperationKind.VariableDeclarator, OperationKind.VariableInitializer, OperationKind.FieldInitializer, OperationKind.PropertyInitializer,
        OperationKind.ParameterInitializer, OperationKind.ExpressionStatement, OperationKind.Return, OperationKind.Branch, OperationKind.Labeled,
        OperationKind.Empty, OperationKind.Conditional, OperationKind.Loop, OperationKind.Switch, OperationKind.SwitchCase, OperationKind.CaseClause,
        OperationKind.Literal, OperationKind.DefaultValue, OperationKind.LocalReference, OperationKind.ParameterReference, OperationKind.FieldReference,
        OperationKind.InstanceReference, OperationKind.ArrayElementReference, OperationKind.Argument,
        OperationKind.SimpleAssignment, OperationKind.CoalesceAssignment, OperationKind.TypeOf, OperationKind.SizeOf, OperationKind.NameOf,
        OperationKind.IsType, OperationKind.IsPattern, OperationKind.ConstantPattern, OperationKind.DeclarationPattern, OperationKind.TypePattern,
        OperationKind.NegatedPattern, OperationKind.BinaryPattern, OperationKind.RelationalPattern, OperationKind.DiscardPattern,
        OperationKind.DeclarationExpression, OperationKind.Discard, OperationKind.AnonymousFunction, OperationKind.DelegateCreation,
        OperationKind.LocalFunction, OperationKind.MethodBody, OperationKind.ConstructorBody, OperationKind.Throw, OperationKind.AddressOf,
        OperationKind.ArrayCreation, OperationKind.ArrayInitializer, OperationKind.Tuple, OperationKind.Utf8String, OperationKind.SwitchExpression,
        OperationKind.SwitchExpressionArm, OperationKind.ObjectOrCollectionInitializer, OperationKind.MemberInitializer, OperationKind.Attribute,
        OperationKind.ConditionalAccess, OperationKind.ConditionalAccessInstance,
        // a suspension is a point of its own kind
        OperationKind.Await,
    ];

    // An operation with no rule here is taken to run anything: to empty a slot, to hand out what one holds, to write that into what it names.
    static bool Unruled(IOperation op, SemanticModel model)
        => Runs(op, model) == null && (!s_inert.Contains(op.Kind) || op is IForEachLoopOperation { Syntax: not ForEachStatementSyntax });

    static bool Empties(IOperation op, SemanticModel model, Func<IMethodSymbol, bool> empties)
        => op is ISimpleAssignmentOperation { Target: IFieldReferenceOperation f } && MemberMarkers.IsSlot(f.Field)
            || (Runs(op, model)?.Any(empties) ?? Unruled(op, model));

    // Another task may run, and empty any slot.
    static bool Suspends(IOperation op) => op is IAwaitOperation || op is IObjectCreationOperation born && MemberMarkers.IsCollected(born.Type);

    bool Yielding(IOperation op) => Runs(op, _model)?.Any(_yields) ?? Unruled(op, _model);

    // A slot a store or a take names, or a variable written whole, is not read. A place inside an object is: it is reached first.
    static bool IsWritten(IOperation op)
    {
        // a `ref` local is a place of its own: a write through it reaches where it points
        bool variable = op is ILocalReferenceOperation { Local.IsRef: false } or IParameterReferenceOperation;
        bool slot = op is IFieldReferenceOperation f && MemberMarkers.IsSlot(f.Field);
        return op.Parent switch
        {
            IDeclarationExpressionOperation => true,
            ISimpleAssignmentOperation { IsRef: false } store => store.Target == op && (variable || slot),
            IArgumentOperation { Parent: IInvocationOperation take } when slot && MemberMarkers.IsTake(take.TargetMethod) => true,
            IArgumentOperation { Parameter.RefKind: RefKind.Out } => variable,
            _ => false,
        };
    }

    bool IsBound(IOperation op) => Named(op) is { } name && _bound.ContainsKey(name);

    bool IsSource(IOperation op)
        => !IsWritten(op) && (IsBound(op) || op is IFieldReferenceOperation f && MemberMarkers.IsSlot(f.Field)
            // a `foreach` that yields is refused where it stands: its variable is no name this binds
            || Yielding(op) && (op is IForEachLoopOperation || op.Type != null && (Refers(op.Type) || IsPlace(op))));

    bool IsPlace(IOperation x) => x.Parent switch
    {
        IConditionalOperation choice when choice.Condition != x => IsPlace(choice),
        IFieldReferenceOperation of when of.Instance == x => IsPlace(of),
        IAssignmentOperation store => store.Target == x || store is ISimpleAssignmentOperation { IsRef: true },
        IIncrementOrDecrementOperation or IAddressOfOperation => true,
        IArgumentOperation arg => arg.Parameter is not { RefKind: RefKind.None },
        IVariableInitializerOperation { Parent: IVariableDeclaratorOperation { Symbol.IsRef: true } } => true,
        IReturnOperation => _model.GetEnclosingSymbol(x.Syntax.SpanStart) is IMethodSymbol { ReturnsByRef: true } or IMethodSymbol { ReturnsByRefReadonly: true },
        // a value's member runs on the value where it stands
        IInvocationOperation call => call.Instance == x && x.Type is not { IsReferenceType: true },
        IPropertyReferenceOperation read => read.Instance == x && x.Type is not { IsReferenceType: true },
        _ => false,
    };

    static bool IsNull(IOperation op) => op.ConstantValue is { HasValue: true, Value: null };

    static bool IsNullPattern(IPatternOperation p)
        => p is IConstantPatternOperation { Value: var tested } ? IsNull(tested) : p is INegatedPatternOperation not && IsNullPattern(not.Pattern);

    // Whether a call keeps the reference it is given: the Tier-0 summaries (docs/memory.md), and what they cannot see keeps it.
    bool Keeps(IOperation call, IArgumentOperation? given) => (call, given) switch
    {
        (_, { Syntax: ArgumentSyntax written }) => TacEscape.ArgumentEscapes(written, _model, _escapes),
        // an argument that is not written as one: an extension's receiver
        (IInvocationOperation i, { Parameter: { ContainingSymbol: IMethodSymbol callee } to }) => TacEscape.RunsOn(i.Syntax, callee)
            || !ObjectModel.IsPointer(to.Type) || MemberMarkers.IsOwnedParam(to) || _escapes(callee, to.Ordinal),
        (IInvocationOperation i, null) => TacEscape.RunsOn(i.Syntax, i.TargetMethod) || _escapes(i.TargetMethod, -1),
        (IPropertyReferenceOperation r, null) => Runs(r, _model)!.Any(a => _escapes(a, -1)),
        _ => true,
    };

    const string Written = "is written where it cannot be followed", KeptByUse = "may be kept by its use";

    // Only what is named here lets a value through; anything else refuses it.
    Flow Follow(IOperation source)
    {
        var through = new List<IOperation> { source };
        var stores = new List<Store>();
        var handed = new List<IOperation>();
        Flow At(End end, string? how = null) => new(source, through, end, how, stores, handed);

        if (!Refers(source.Type) && !IsPlace(source)) return At(End.Consumed);
        for (var cur = source; ; cur = through[^1])
        {
            var to = cur.Parent;
            if (to == null) return At(End.Consumed);
            through.Add(to);
            IArgumentOperation? given = to as IArgumentOperation;
            if (given != null) through.Add(to = given.Parent!);
            switch (to)
            {
                case ICoalesceOperation or IAddressOfOperation:
                    continue;
                case IConversionOperation { OperatorMethod: null } when Refers(to.Type):
                case IConditionalOperation choice when choice.Condition != cur:
                    continue;
                case IConversionOperation { OperatorMethod: null } or IConditionalOperation or IExpressionStatementOperation:
                    return At(End.Consumed);
                case IFieldReferenceOperation f when f.Instance == cur && MemberMarkers.IsSlot(f.Field):
                case IArrayElementReferenceOperation at when at.ArrayReference != cur:
                    return At(End.Consumed);
                // `unsafe` is the floor: a pointer moved, or read through, is still that pointer
                case IFieldReferenceOperation or IArrayElementReferenceOperation or { Kind: OperationKind.None } or IBinaryOperation { OperatorMethod: null, Type: IPointerTypeSymbol }:
                    if (Refers(to.Type) || IsPlace(to)) continue;
                    return At(End.Consumed);
                case IBinaryOperation { OperatorMethod: null, OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } test
                    when IsNull(test.LeftOperand) || IsNull(test.RightOperand):
                case IIsPatternOperation { Pattern: var tested } when IsNullPattern(tested):
                    return At(End.Consumed);

                // a call: what it is given, it may write into whatever else it is given
                case IInvocationOperation or IPropertyReferenceOperation or IObjectCreationOperation or IFunctionPointerInvocationOperation
                    or IConversionOperation or IUnaryOperation { OperatorMethod: not null } or IBinaryOperation { OperatorMethod: not null }
                    when given != null || Instance(to) == cur || to is IConversionOperation or IUnaryOperation or IBinaryOperation:
                    if (IsReference(cur.Type) && Keeps(to, given)) return At(End.Refused, KeptByUse);
                    handed.Add(to);
                    // an owner a producer hands back is a new object, whatever the call was given
                    if (to is IInvocationOperation { TargetMethod: var producer } && _owns(producer)) return At(End.Consumed);
                    if (to.Type is { Name: "Task" or "ValueTask" }) return At(End.Refused, "is given to a call whose task outlives it");
                    if (Refers(to.Type) || IsPlace(to)) continue;
                    return At(End.Consumed);

                case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation d }:
                    stores.Add(new(d.Symbol, d.Syntax));
                    return At(End.Consumed);
                // the target: a name written, or a place held until the value is stored
                case IAssignmentOperation store when store.Target == cur && store is not ICoalesceAssignmentOperation:
                case IIncrementOrDecrementOperation:
                    return At(End.Consumed);
                case ISimpleAssignmentOperation store:
                    var (where, name) = Into(store.Target);
                    if (IsReference(cur.Type))
                    {
                        // not as the value of the assignment, which would go on from there
                        if (!(where == Where.Name && store is { IsRef: false, Target: ILocalReferenceOperation or IParameterReferenceOperation, Parent: IExpressionStatementOperation }
                                && name is ILocalSymbol { IsRef: false } or IParameterSymbol { RefKind: RefKind.None }))
                            return At(End.Refused, KeptByUse);
                    }
                    else if (where is Where.Unknown or Where.Nowhere)
                        return At(End.Refused, Written);
                    stores.Add(new(name, store.Syntax));
                    if (store.Parent is IExpressionStatementOperation) return At(End.Consumed);
                    continue;
                case IReturnOperation:
                    return IsReference(cur.Type) && _model.GetEnclosingSymbol(to.Syntax.SpanStart) is IMethodSymbol { IsAsync: true }
                        ? At(End.Refused, "is the result of an async member, which outlives the call") : At(End.Returned);
                case IForEachLoopOperation walked when walked.Collection == cur:
                    stores.AddRange(walked.Locals.Select(each => new Store(each, walked.LoopControlVariable.Syntax)));
                    return At(End.Consumed);
                case IFieldInitializerOperation or IPropertyInitializerOperation:
                    return At(End.Refused, "is kept in a field");
                default:
                    return At(End.Refused, "is used where it cannot be followed");
            }
        }
    }

    static IOperation? Instance(IOperation call) => call switch
    {
        IInvocationOperation i => i.Instance,
        IPropertyReferenceOperation p => p.Instance,
        _ => null,
    };

    static IEnumerable<IArgumentOperation> Arguments(IOperation call) => call switch
    {
        IInvocationOperation i => i.Arguments,
        IPropertyReferenceOperation p => p.Arguments,
        IObjectCreationOperation c => c.Arguments,
        IFunctionPointerInvocationOperation f => f.Arguments,
        _ => [],
    };

    IEnumerable<IOperation> Writable(IOperation call)
    {
        foreach (var arg in Arguments(call))
            if (arg.Parameter is not { RefKind: RefKind.None or RefKind.In or RefKind.RefReadOnlyParameter } && Refers(arg.Value.Type))
                yield return arg.Value;
        if (Instance(call) is { Type: not { IsReferenceType: true } } on && Refers(on.Type)) yield return on;
        if (call is ICompoundAssignmentOperation assigned) yield return assigned.Target;
        if (call is IIncrementOrDecrementOperation stepped) yield return stepped.Target;
        if (call is not IFunctionPointerInvocationOperation && Unruled(call, _model))
            foreach (var named in call.Descendants().Where(part => Named(part) != null || part is IDeclarationExpressionOperation or IDeclarationPatternOperation))
                yield return named;
    }

    // Nowhere: a temporary, or a class object, which holds no view and whose references are checked as kept.
    (Where, ISymbol?) Into(IOperation place)
    {
        while (true)
            switch (place)
            {
                case IFieldReferenceOperation { Instance: { } of } f:
                    if (of.Type is { IsReferenceType: true }) return (Where.Nowhere, null);
                    place = of;
                    continue;
                case ILocalReferenceOperation l:
                    return (Where.Name, l.Local);
                case IDeclarationExpressionOperation { Expression: ILocalReferenceOperation l }:
                    return (Where.Name, l.Local);
                // a primary constructor's parameter read by another member is the object's own storage
                case IParameterReferenceOperation { Parameter.ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor } built } p
                    when !SymbolEqualityComparer.Default.Equals(_model.GetEnclosingSymbol(p.Syntax.SpanStart), built):
                    return (built.ContainingType.IsValueType ? Where.Self : Where.Nowhere, null);
                case IParameterReferenceOperation p:
                    return (Where.Name, p.Parameter);
                // not the object an initializer is filling
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }:
                    return (Where.Self, null);
                case IDiscardOperation or IObjectCreationOperation or IDefaultValueOperation or ILiteralOperation or IAwaitOperation
                    or IInvocationOperation { TargetMethod: { ReturnsByRef: false, ReturnsByRefReadonly: false } }
                    or IPropertyReferenceOperation { Property: { ReturnsByRef: false, ReturnsByRefReadonly: false } }
                    or IConversionOperation { OperatorMethod: not null }:
                    return (Where.Nowhere, null);
                default:
                    return (Where.Unknown, null);
            }
    }

    static bool CanBind(ISymbol v) => v switch
    {
        ILocalSymbol l => l.IsRef || Refers(l.Type),
        IParameterSymbol p => p.RefKind != RefKind.None || Refers(p.Type),
        _ => false,
    };

    void Bind()
    {
        bool grew;
        void Add(ISymbol? name, SyntaxNode at)
        {
            var sites = name == null ? _self : null;
            if (name != null && CanBind(name) && !_bound.TryGetValue(name, out sites)) _bound[name] = sites = new();
            if (sites != null && !sites.Contains(at)) { sites.Add(at); grew = true; }
        }
        void Write(IOperation place, SyntaxNode at)
        {
            var (where, name) = Into(place);
            if (where == Where.Unknown) _unseenWrites.Add(at);
            else if (where != Where.Nowhere) Add(name, at);
        }
        var handed = new HashSet<IOperation>();
        do
        {
            grew = false;
            foreach (var flow in _ops.Where(IsSource).Select(Follow).ToList())
            {
                handed.UnionWith(flow.Handed);
                foreach (var store in flow.Stores)
                    Add(store.Name, store.At);
            }
            foreach (var call in _ops.Where(op => handed.Contains(op) || Yielding(op)))
                foreach (var written in Writable(call))
                    Write(written, call.Syntax);
            // a ref local is one more name of what it refers to
            foreach (var op in _ops)
                if (op is IVariableDeclaratorOperation { Symbol: { IsRef: true } alias, Initializer.Value: var referred } && _bound.ContainsKey(alias) && Refers(alias.Type))
                    Write(referred, op.Syntax);
                else if (op is ISimpleAssignmentOperation { IsRef: true, Target: ILocalReferenceOperation { Local: var again }, Value: var next } && _bound.ContainsKey(again) && Refers(again.Type))
                    Write(next, op.Syntax);
        } while (grew);
    }

    // A local function read on its own is a root: what is in it is in no closure.
    IOperation? Closure(IOperation op)
        => _roots.Contains(op) || op.Parent == null ? null
            : op.Parent is IAnonymousFunctionOperation or ILocalFunctionOperation && !_roots.Contains(op.Parent) ? op.Parent : Closure(op.Parent);

    static bool Contains(IOperation outer, IOperation inner)
    {
        for (IOperation? x = inner; x != null; x = x.Parent)
            if (x == outer) return true;
        return false;
    }

    // Where a point stands in the text: a `foreach` calls what it calls at its head.
    // A setter runs when the value it is given is there: its point is the whole write.
    static SyntaxNode Text(IOperation point) => point switch
    {
        IForEachLoopOperation each => each.Collection.Syntax,
        IPropertyReferenceOperation { Property.RefKind: RefKind.None, Parent: IAssignmentOperation to } when to.Target == point => to.Syntax,
        _ => point.Syntax,
    };

    // A write that reads its target first - `p += v`, `p ??= v` - runs the getter where the target stands, ahead of the value.
    static bool After(IOperation point, SyntaxNode use)
        => Text(point).Span.End <= use.SpanStart
            || point is IPropertyReferenceOperation { Parent: ICompoundAssignmentOperation or ICoalesceAssignmentOperation } && point.Syntax.Span.End <= use.SpanStart;

    static SyntaxNode Whole(SyntaxNode n)
    {
        var whole = n;
        for (var a = n; a != null && a is not (StatementSyntax or ArrowExpressionClauseSyntax or AnonymousFunctionExpressionSyntax or MemberDeclarationSyntax); a = a.Parent)
            if (a is ExpressionSyntax) whole = a;
        return whole;
    }

    // The emitter's own question, asked its way (CppCodeGenerator.EvaluationOf; docs/tac-ir.md, evaluation order).
    bool Ordered(IOperation point, MiddleEnd summaries)
        // after a suspension the lowering keeps the rest of the expression in no order (docs/tac-ir.md, folded residue)
        => !Suspends(point) && !InRegisterView(point.Syntax) && (point is IForEachLoopOperation
            || point is IPropertyReferenceOperation { Property.RefKind: RefKind.None, Parent: IAssignmentOperation or IIncrementOrDecrementOperation }
            || point.Syntax is ExpressionSyntax x && (MiddleEnd.Calls(x, _model).Any(callee => !summaries.Quiet(callee))
                || MiddleEnd.Stored(x) is { } target && !MiddleEnd.IsOwnLocal(_model.GetSymbolInfo(target).Symbol)));

    // A register view prints its field values, and the register it reads, side by side (docs/tac-ir.md, residue 8).
    bool InRegisterView(SyntaxNode n)
    {
        bool View(ExpressionSyntax? e) => e != null && MemberMarkers.RegisterFieldsPrefix(_model.GetTypeInfo(e).Type) != null;
        return n.Ancestors().TakeWhile(a => a is not (StatementSyntax or MemberDeclarationSyntax))
            .Any(a => a is InitializerExpressionSyntax init && View(init.Parent as ExpressionSyntax)
                || a is AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax field } && View(field.Expression));
    }

    static SyntaxNode? Declaration(ISymbol name) => name.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();

    static ISymbol? Named(IOperation op) => op switch { ILocalReferenceOperation l => l.Local, IParameterReferenceOperation p => p.Parameter, _ => null };

    void Check(IOperation? scope, MiddleEnd summaries, bool selfIsValue)
    {
        var runs = _ops.Where(op => Closure(op) == scope).ToList();
        foreach (var closure in runs.Where(op => op is IAnonymousFunctionOperation or ILocalFunctionOperation))
        {
            foreach (var use in _ops.Where(op => IsBound(op) && Contains(closure, op)))
                if (!(Declaration(Named(use)!) is { } d && closure.Syntax.Contains(d)))
                    throw new TranspileException(
                        $"`{use.Syntax}` at {use.Syntax.GetLocation().GetLineSpan()} reaches what a slot holds and is captured by a closure, "
                        + "which may run after the slot is emptied (docs/handoff.md)");
            Check(closure, summaries, selfIsValue);
        }
        var flows = runs.Where(IsSource).Select(Follow).ToList();
        var points = runs.Where(op => Suspends(op) || Empties(op, _model, summaries.Empties)).ToList();
        var top = scope?.Syntax ?? _member;
        bool jumps = runs.Any(op => op.Syntax is GotoStatementSyntax);
        bool Again(SyntaxNode a, SyntaxNode b, SyntaxNode? declared = null)
            => jumps || a.Ancestors().TakeWhile(l => l != top).Any(loop => Repeats(loop, a) && Repeats(loop, b) && (declared == null || !Repeats(loop, declared)));

        foreach (var point in points)
            if (flows.FirstOrDefault(f => !Contains(f.Source, point) && f.Through.Skip(1).Any(t => t is not IForEachLoopOperation && Contains(t, point))) is { } held)
                throw Refused(held.Source.Syntax, point, "is still in use when");
        // what the emitter does not order runs anywhere in its expression
        foreach (var point in points.Where(p => !Ordered(p, summaries)))
            if (flows.FirstOrDefault(f => !Contains(point, f.Source) && Whole(Text(point)).Contains(f.Source.Syntax)) is { } beside)
                throw Refused(beside.Source.Syntax, point, "is used in the same expression as");
        if (flows.FirstOrDefault(f => f.End == End.Refused) is { } lost)
            throw Kept(Text(lost.Source), lost.How!);
        if (runs.FirstOrDefault(op => _unseenWrites.Contains(op.Syntax)) is { } unseen)
            throw Kept(unseen.Syntax, Written);

        var handed = _bound.Where(b => b.Key is IParameterSymbol { RefKind: RefKind.Ref or RefKind.Out }).SelectMany(b => b.Value);
        if (selfIsValue) handed = handed.Concat(_self);
        foreach (var point in points)
            if (handed.FirstOrDefault(site => top.Contains(site) && (Before(site, Text(point)) || Again(site, Text(point)))) is { } back)
                throw Refused(back, point, "is handed back after");
        foreach (var use in runs.Where(IsBound))
        {
            var name = Named(use)!;
            // The lowering reads the rest of a suspending statement after it resumes (docs/tac-ir.md, folded residue).
            if (points.FirstOrDefault(point => _bound[name].Any(site => Before(site, Text(point)))
                        && (After(point, use.Syntax) || Suspends(point) && Whole(Text(point)).Contains(use.Syntax))
                    || Again(use.Syntax, Text(point), Declaration(name) ?? top)) is { } past)
                throw Refused(use.Syntax, past, "is used after");
        }
        foreach (var walked in flows)
            if (walked.Through[^1] is IForEachLoopOperation loop && points.FirstOrDefault(p => p == loop || Contains(loop.Body, p)) is { } inside)
                throw Refused(walked.Source.Syntax, inside, "is still walked after");
    }

    // Bound before the point runs: ahead of it, or among its operands, which it evaluates first.
    static bool Before(SyntaxNode site, SyntaxNode point)
        => site.Span.End <= point.SpanStart || point.Span.Contains(site.Span) && site.Span != point.Span;

    // The part of a loop that runs again: not what a `for` declares, nor what a `foreach` walks.
    static bool Repeats(SyntaxNode loop, SyntaxNode n) => loop switch
    {
        WhileStatementSyntax or DoStatementSyntax => loop.Contains(n),
        ForStatementSyntax f => f.Condition?.Contains(n) == true || f.Incrementors.Any(i => i.Contains(n)) || f.Statement.Contains(n),
        ForEachStatementSyntax each => each.Statement.Contains(n),
        _ => false,
    };

    static TranspileException Kept(SyntaxNode what, string how)
        => new($"`{what}` at {what.GetLocation().GetLineSpan()} reaches what a slot holds and {how}: the slot releases what "
            + "it holds when it is emptied or refilled, so nothing may keep that (docs/handoff.md)");

    static TranspileException Refused(SyntaxNode what, IOperation point, string when)
        => new($"`{what}` at {what.GetLocation().GetLineSpan()} reaches what a slot holds and {when} `{Text(point)}` at "
            + $"{Text(point).GetLocation().GetLineSpan().StartLinePosition}, which "
            + (Suspends(point) ? "suspends, so that another task may empty the slot" : "may empty a slot")
            + ": the slot releases what it held - read the slot again after it, into a new local (docs/handoff.md)");
}
