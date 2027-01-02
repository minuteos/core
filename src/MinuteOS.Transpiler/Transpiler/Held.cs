using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

/// <summary>What an expression or a local holds in C++, a pointer (`T?`) or a value (`T`). Declarations and operands decide:
/// Roslyn's annotation of an expression or of a `var` is flow state, and what is printed does not follow it (docs/dialect.md).</summary>
static class Held
{
    // What the model decides: a class, an interface or a delegate, which C++ holds either way. A string, an object and an array print
    // one way, and a type parameter is whatever its argument makes it: there the answer is what it was before the model (Before).
    private static bool Either(ITypeSymbol? type)
        => type is { IsReferenceType: true, SpecialType: SpecialType.None, TypeKind: not (TypeKind.Array or TypeKind.TypeParameter) } || Always(type);

    public static bool IsPointer(ExpressionSyntax e, SemanticModel model)
        // `this` or `*this`: what it is handed to decides, of a struct too
        => Peeled(e) is ThisExpressionSyntax self ? Always(Flow(self, model)) || Target(self, model)
            : Either(Flow(Peeled(e), model)) ? Pointer(e, model)
            // a type parameter's `default` is what it is handed to: Roslyn's `T?` for it is flow state
            : Flow(Peeled(e), model) is ITypeParameterSymbol of && Peeled(e) is DefaultExpressionSyntax
                or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.DefaultLiteralExpression } ? Always(of) || Defaulted(Peeled(e), model)
            : ObjectModel.IsPointer(Before(e, model));

    /// <summary>Whether an expression is of a type parameter that an object or a pointer may stand for:
    /// C++ reaches what it holds through `_at`, which takes either.</summary>
    public static bool IsEither(ExpressionSyntax e, SemanticModel model)
        // a `[Structural]` constraint is a native shape, used as it stands
        => Flow(Peeled(e), model) is ITypeParameterSymbol { IsValueType: false } of && !ObjectModel.IsReference(of)
            && !of.ConstraintTypes.Any(held => held.TypeKind == TypeKind.Class || held.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.StructuralAttribute"))
            && !IsPointer(e, model);

    public static bool IsPointer(ILocalSymbol local, SemanticModel model) => local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() switch
    {
        // `auto` is what initializes it
        VariableDeclaratorSyntax { Initializer.Value: var first, Parent: VariableDeclarationSyntax { Type: var written } } when Bare(written).IsVar
            => IsPointer(first, model),
        VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type: var written } }
            => Either(local.Type) ? Written(written, model) : written is NullableTypeSyntax,
        // `for (auto b : src)` is the element, whatever is declared
        ForEachStatementSyntax each when Either(local.Type) || local.Type is ITypeParameterSymbol
            => ObjectModel.IsPointer(Element(each, model)),
        _ => ObjectModel.IsPointer(local.Type),
    };

    /// <summary>The expression's type, annotated as what it is printed as.</summary>
    public static ITypeSymbol? Type(ExpressionSyntax e, SemanticModel model)
        => Flow(e, model) is var type && Either(type) ? type!.WithNullableAnnotation(Annotation(Pointer(e, model)))
            // null or an empty object, of a type parameter too: the target decides
            : Peeled(e) is DefaultExpressionSyntax or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.DefaultLiteralExpression }
                && model.GetTypeInfo(e).Type is { IsReferenceType: true } empty ? empty.WithNullableAnnotation(Annotation(Defaulted(Peeled(e), model)))
            // a list, and a choice between arms of two types, has no type of its own: it is what its taker makes of it
            : Peeled(e) is CollectionExpressionSyntax or ConditionalExpressionSyntax ? model.GetTypeInfo(e).Type ?? model.GetTypeInfo(e).ConvertedType
            : model.GetTypeInfo(e).Type;

    private static bool Defaulted(ExpressionSyntax e, SemanticModel model)
    {
        if (e is DefaultExpressionSyntax { Type: NullableTypeSyntax }) return true;
        while (e.Parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression })
            e = (ExpressionSyntax)e.Parent;
        return Target(e, model);
    }

    /// <summary>The local's type, annotated as what it is declared as in C++.</summary>
    public static ITypeSymbol Type(ILocalSymbol local, SemanticModel model)
        => Either(local.Type) ? local.Type.WithNullableAnnotation(Annotation(IsPointer(local, model))) : local.Type;

    // Outside the model: a declared symbol's type, else what Roslyn knows at the spot.
    private static ITypeSymbol? Before(ExpressionSyntax e, SemanticModel model) => model.GetSymbolInfo(e).Symbol switch
    {
        ILocalSymbol local => local.Type.WithNullableAnnotation(Annotation(IsPointer(local, model))),
        IParameterSymbol parameter => parameter.Type,
        IFieldSymbol field => field.Type,
        IPropertySymbol property => property.Type,
        IMethodSymbol method => method.ReturnType,
        _ => model.GetTypeInfo(e).Type,
    };

    // a reference class, or a type parameter held to one: a pointer whatever is written
    private static bool Always(ITypeSymbol? type) => ObjectModel.IsReferenceClass(type) || ObjectModel.IsReference(type);

    private static NullableAnnotation Annotation(bool pointer) => pointer ? NullableAnnotation.Annotated : NullableAnnotation.NotAnnotated;

    // a target-typed expression has no type of its own, only the one it converts to
    private static ITypeSymbol? Flow(ExpressionSyntax e, SemanticModel model)
        => model.GetTypeInfo(e) is var info && info.Type == null && Either(info.ConvertedType) ? info.ConvertedType : info.Type;

    private static TypeSyntax Bare(TypeSyntax written)
        => written switch { ScopedTypeSyntax scoped => Bare(scoped.Type), RefTypeSyntax byRef => byRef.Type, _ => written };

    // `T?` as written, a reference class, or a type parameter held to one
    private static bool Written(TypeSyntax written, SemanticModel model)
        => Bare(written) is NullableTypeSyntax || ObjectModel.IsPointer(model.GetTypeInfo(Bare(written)).Type);

    internal static ExpressionSyntax Peeled(ExpressionSyntax e) => e switch
    {
        ParenthesizedExpressionSyntax inner => Peeled(inner.Expression),
        PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } sure => Peeled(sure.Operand),
        RefExpressionSyntax byRef => Peeled(byRef.Expression),
        _ => e,
    };

    private static bool Pointer(ExpressionSyntax e, SemanticModel model)
    {
        switch (e = Peeled(e))
        {
            case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression }:
                return true;
            // a `new` is the object itself wherever no pointer is asked for, of a reference class too: a temporary
            case BaseObjectCreationExpressionSyntax:
                return Target(e, model);
            // what it is handed to decides what is printed: null or an empty object
            case DefaultExpressionSyntax or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.DefaultLiteralExpression }:
                return Always(Flow(e, model)) || Defaulted(e, model);
            case CastExpressionSyntax cast:
                return Written(cast.Type, model);
            case ConditionalExpressionSyntax choice:
                return IsPointer(choice.WhenTrue, model) || IsPointer(choice.WhenFalse, model);
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } either:
                return IsPointer(either.Right, model);
            case AssignmentExpressionSyntax store:
                return IsPointer(store.Left, model);
            // a task's result, an array's element: as declared, where the expression's own annotation is flow state
            case AwaitExpressionSyntax { Expression: var awaited } when Flow(awaited, model) is INamedTypeSymbol { TypeArguments: [_] }:
            case ElementAccessExpressionSyntax { Expression: var array } when Flow(array, model) is IArrayTypeSymbol:
                return Declared(e, model).Pointer;
        }
        return model.GetSymbolInfo(e).Symbol switch
        {
            ILocalSymbol local => IsPointer(local, model),
            IParameterSymbol parameter => ObjectModel.IsPointer(parameter.Type),
            IFieldSymbol or IPropertySymbol => Declared(e, model).Pointer,
            // a method that is named, not called, is a delegate's value
            IMethodSymbol when e is not (SimpleNameSyntax or MemberAccessExpressionSyntax or AnonymousFunctionExpressionSyntax) => Declared(e, model).Pointer,
            _ => ObjectModel.IsPointer(Flow(e, model)),
        };
    }

    // The type C++ has for what an expression names, and whether it holds a pointer of it. Its type arguments are what declarations say
    // and what C++ deduces from the arguments as printed; Roslyn's are inferred from flow state (`Wrap(p)` of a `T?` that was tested is
    // a `Gw<T>` to it, a `Gw<T*>` here).
    private static (ITypeSymbol? Type, bool Pointer) Declared(ExpressionSyntax e, SemanticModel model)
    {
        if (s_declared.TryGetValue(e, out var known)) return known.Value;
        var declared = Find();
        s_declared.AddOrUpdate(e, new(declared));
        return declared;

        static (ITypeSymbol?, bool) Of(ITypeSymbol? type) => (type, ObjectModel.IsPointer(type));
        (ITypeSymbol?, bool) Find()
        {
            switch (Peeled(e))
            {
                case var peeled when peeled != e:
                    return Declared(peeled, model);
                case ConditionalExpressionSyntax choice:
                    return Declared(Null(choice.WhenTrue) ? choice.WhenFalse : choice.WhenTrue, model);
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } either:
                    return Declared(either.Right, model);
                case AssignmentExpressionSyntax store:
                    return Declared(store.Left, model);
                case AwaitExpressionSyntax awaited when Declared(awaited.Expression, model).Type is INamedTypeSymbol { TypeArguments: [var result] }:
                    return Of(result);
                case ElementAccessExpressionSyntax { Expression: var array } when Declared(array, model).Type is IArrayTypeSymbol { ElementType: var element }:
                    return Of(element);
                case CastExpressionSyntax cast:
                    return Of(model.GetTypeInfo(cast.Type).Type);
                case ObjectCreationExpressionSyntax made:
                    return Of(model.GetTypeInfo(made.Type).Type);
            }
            return model.GetSymbolInfo(e).Symbol switch
            {
                ILocalSymbol local when Initial(local) is { } first => Declared(first, model),
                ILocalSymbol local when local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ForEachStatementSyntax each => Of(Element(each, model)),
                ILocalSymbol local => Of(local.Type),
                IParameterSymbol parameter => Of(parameter.Type),
                IFieldSymbol field => As(field.OriginalDefinition.Type, Bound(field, e, model), model),
                IPropertySymbol property => As(property.OriginalDefinition.Type, Bound(property, e, model), model),
                IMethodSymbol { MethodKind: not MethodKind.FunctionPointerSignature } called when e is InvocationExpressionSyntax
                    => As(Defined(called).ReturnType, Bound(called, e, model), model),
                // an operator C++ applies itself, a method that is named: what it is declared to return
                IMethodSymbol { MethodKind: not MethodKind.FunctionPointerSignature } named => Of(named.ReturnType),
                ITypeSymbol named when e is TypeSyntax => Of(named),
                _ => Of(model.GetTypeInfo(e).Type),
            };
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ExpressionSyntax, System.Runtime.CompilerServices.StrongBox<(ITypeSymbol?, bool)>> s_declared = new();

    // What a `foreach` walks: an array's or a span's elements as its type declares them, anything else's as Roslyn has them.
    private static ITypeSymbol? Element(ForEachStatementSyntax each, SemanticModel model)
        => model.GetForEachStatementInfo(each).ElementType is var walked && Declared(each.Expression, model).Type switch
        {
            IArrayTypeSymbol array => array.ElementType,
            INamedTypeSymbol { Name: "Span" or "ReadOnlySpan", TypeArguments: [var of] } => of,
            _ => null,
        } is { } declared && SymbolEqualityComparer.Default.Equals(declared, walked) ? declared : walked;

    // The same, as the pointer or the object the expression is.
    private static (ITypeSymbol? Type, bool Pointer) Seen(ExpressionSyntax e, SemanticModel model)
        => (Declared(e, model).Type, Flow(Peeled(e), model) is ITypeParameterSymbol ? Declared(e, model).Pointer : IsPointer(e, model));

    // What C++ has for the type parameters a member's type names: its class's, and those of the classes that one is nested in, from
    // what it is reached through; a method's own from the type arguments the call names, else from its arguments as printed. What
    // nothing says is what Roslyn made of it.
    private static Dictionary<ITypeParameterSymbol, Binding> Bound(ISymbol member, ExpressionSyntax at, SemanticModel model)
    {
        var to = new Dictionary<ITypeParameterSymbol, Binding>(SymbolEqualityComparer.Default);
        // a delegate is reached through what is invoked
        var receiver = member is IMethodSymbol { MethodKind: MethodKind.DelegateInvoke } && at is InvocationExpressionSyntax invoke ? invoke.Expression : Through(at);
        if (member.ContainingType is { IsGenericType: true } holder)
        {
            if (receiver != null) Bind(holder.OriginalDefinition, Seen(receiver, model), to);
            foreach (var (own, given) in Arguments(holder.OriginalDefinition).Zip(Arguments(holder))) to.TryAdd((ITypeParameterSymbol)own, new(given, ObjectModel.IsPointer(given)));
        }
        if (member is not IMethodSymbol { IsGenericMethod: true } called || model.GetOperation(at) is not IInvocationOperation invoked) return to;
        if (!TypeArguments(at))
            foreach (var given in invoked.Arguments)
                if (given is { ArgumentKind: ArgumentKind.Explicit, Parameter: { } parameter, Value.Syntax: ExpressionSyntax said } && Peeled(said) is not
                    (DefaultExpressionSyntax or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.DefaultLiteralExpression or (int)SyntaxKind.NullLiteralExpression }))
                    Bind(parameter.OriginalDefinition.Type, Seen(said, model), to);
        foreach (var (own, given) in Defined(called).TypeParameters.Zip(invoked.TargetMethod.TypeArguments)) to.TryAdd(own, new(given, ObjectModel.IsPointer(given)));
        return to;
    }

    // A type's own type arguments after those of the types it is nested in.
    private static IEnumerable<ITypeSymbol> Arguments(INamedTypeSymbol type)
        => (type.ContainingType is { } outer ? Arguments(outer) : []).Concat(type.TypeArguments);

    // What a type parameter is to C++. Stripped: a reference class taken off the pointer a `T?` was given, which `T` then holds by value.
    private readonly record struct Binding(ITypeSymbol Type, bool Pointer, bool Stripped = false);

    // C++ deduces a type parameter from the first argument that says a type: `T*` takes what is pointed at, `T` whatever is given.
    private static void Bind(ITypeSymbol pattern, (ITypeSymbol? Type, bool Pointer) given, Dictionary<ITypeParameterSymbol, Binding> to)
    {
        switch (pattern)
        {
            case ITypeParameterSymbol parameter when given.Type != null:
                to.TryAdd(parameter, new(given.Type, given.Pointer && !Starred(pattern), Starred(pattern) && Always(given.Type)));
                break;
            case IArrayTypeSymbol array when given.Type is IArrayTypeSymbol { ElementType: var element }:
                Bind(array.ElementType, (element, ObjectModel.IsPointer(element)), to);
                break;
            case INamedTypeSymbol { IsGenericType: true } generic:
                for (var held = given.Type as INamedTypeSymbol; held != null; held = held.BaseType)
                    foreach (var same in held.AllInterfaces.Prepend(held).Where(has => SymbolEqualityComparer.Default.Equals(has.OriginalDefinition, generic.OriginalDefinition)).Take(1))
                        foreach (var (inner, argument) in Arguments(generic).Zip(Arguments(same))) Bind(inner, (argument, ObjectModel.IsPointer(argument)), to);
                break;
        }
    }

    // A declared type with its type parameters as C++ has them: `T?` of one held to a class is the pointer to it, of any other it is `T`.
    private static (ITypeSymbol? Type, bool Pointer) As(ITypeSymbol declared, Dictionary<ITypeParameterSymbol, Binding> bound, SemanticModel model)
    {
        ITypeSymbol Inner(ITypeSymbol type) => As(type, bound, model) is var (made, pointer) && made!.IsReferenceType
            ? made.WithNullableAnnotation(Annotation(pointer)) : made!;
        // a class nested in a generic one is that one's member
        INamedTypeSymbol In(INamedTypeSymbol type) => type.ContainingType is { IsGenericType: true } outer
            ? In(outer).GetTypeMembers(type.Name, type.Arity).FirstOrDefault() is { } nested ? Own(nested, type) : type : Own(type.ConstructedFrom, type);
        INamedTypeSymbol Own(INamedTypeSymbol open, INamedTypeSymbol type) => type.Arity == 0 || type.IsUnboundGenericType ? open
            : type.TypeArguments.Select(Inner).ToArray() is var inner ? open.Construct([.. inner], [.. inner.Select(given => given.NullableAnnotation)]) : open;
        return declared switch
        {
            ITypeParameterSymbol parameter when bound.TryGetValue(parameter, out var given) => (given.Type, given.Pointer || Starred(declared)),
            IArrayTypeSymbol array when Inner(array.ElementType) is var element
                => (model.Compilation.CreateArrayTypeSymbol(element, array.Rank, element.NullableAnnotation), false),
            INamedTypeSymbol { IsGenericType: true } generic => (In(generic), ObjectModel.IsPointer(generic)),
            _ => (declared, ObjectModel.IsPointer(declared)),
        };
    }

    // `T?` of a type parameter printed `T*` (CppTypeMapper): one held to `class` or to a `[ByVal]` class. C++ then deduces `T` as what is pointed at.
    private static bool Starred(ITypeSymbol type)
        => type is ITypeParameterSymbol { NullableAnnotation: NullableAnnotation.Annotated, IsReferenceType: true } && !ObjectModel.IsReference(type);

    // A call returning its own type parameter, which C++ deduces from an argument as printed: Roslyn infers it from that argument's flow state.
    private static (ITypeSymbol Returned, IParameterSymbol Parameter, ExpressionSyntax Argument)? Deduced(InvocationExpressionSyntax call, SemanticModel model)
        => model.GetOperation(call) is IInvocationOperation invoked && Defined(invoked.TargetMethod).ReturnType is var returned
            && DeducedFrom(invoked, returned) is { Parameter: { } parameter } from ? (returned, parameter.OriginalDefinition, (ExpressionSyntax)from.Value.Syntax) : null;

    private static IMethodSymbol Defined(IMethodSymbol called) => (called.ReducedFrom ?? called).OriginalDefinition;

    private static bool TypeArguments(SyntaxNode call)
        => call is InvocationExpressionSyntax { Expression: GenericNameSyntax or MemberAccessExpressionSyntax { Name: GenericNameSyntax } };

    /// <summary>Whether C++ deduces the type of an argument's parameter: a method's own type parameter the call does not name.</summary>
    public static bool Deduces(ArgumentSyntax argument, SemanticModel model)
        => argument.Parent?.Parent is InvocationExpressionSyntax call && !TypeArguments(call)
            && Given(call, argument, model)?.Parameter?.OriginalDefinition.Type is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method };

    // `{}` and `NULL` say no type: C++ deduces from the first argument that does.
    private static IArgumentOperation? DeducedFrom(IInvocationOperation invoked, ITypeSymbol deduced)
        => deduced is not ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } || TypeArguments(invoked.Syntax) ? null
            : invoked.Arguments.FirstOrDefault(given => given.ArgumentKind == ArgumentKind.Explicit
                && SymbolEqualityComparer.Default.Equals(given.Parameter?.OriginalDefinition.Type, deduced)
                && given.Value.Syntax is ExpressionSyntax said && Peeled(said) is not (DefaultExpressionSyntax or LiteralExpressionSyntax
                    { RawKind: (int)SyntaxKind.DefaultLiteralExpression or (int)SyntaxKind.NullLiteralExpression }));

    /// <summary>Where a pointer meets an object C++ has no conversion and the dialect inserts none: inside one expression, and where a
    /// value is handed to what is declared to hold it.</summary>
    public static void Validate(SemanticModel model, SyntaxNode root)
    {
        TranspileException Mixed(SyntaxNode at, string what)
            => new($"`{at}` at {at.GetLocation().GetLineSpan()} {what} - the dialect inserts no deref and takes no address: "
                + "write the one you mean on both sides (docs/dialect.md)");
        // only a delegate held by value compares with null
        bool? Compared(ExpressionSyntax side) => Null(side) ? true
            : Flow(Peeled(side), model) is { TypeKind: TypeKind.Class or TypeKind.Interface } type && Either(type) ? Surely(side, model) : null;
        foreach (var e in root.DescendantNodes().OfType<ExpressionSyntax>())
            switch (e)
            {
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } compared
                    when !Defined(compared, model) && Compared(compared.Left) is { } left && Compared(compared.Right) is { } right && left != right:
                    throw Mixed(compared, Null(compared.Left) || Null(compared.Right) ? "tests an object for null" : "compares a pointer (T?) with an object");
                case CastExpressionSyntax cast when Either(model.GetTypeInfo(cast.Type).Type) && Either(Flow(cast.Expression, model))
                    && Written(cast.Type, model) != IsPointer(cast.Expression, model):
                    throw Mixed(cast, Written(cast.Type, model) ? "casts an object to a pointer (T?)" : "casts a pointer (T?) to the object it points at");
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } either when Either(Flow(either.Left, model))
                    && Either(Flow(either.Right, model)) && IsPointer(either.Left, model) != IsPointer(either.Right, model):
                    throw Mixed(either, "chooses between a pointer (T?) and an object");
                // only a delegate held by value tests as null or not
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } either
                    when Flow(either.Left, model) is { TypeKind: TypeKind.Class or TypeKind.Interface } left && Either(left) && !IsPointer(either.Left, model):
                    throw Mixed(either, "tests an object for null");
                case ConditionalExpressionSyntax choice when Either(Flow(choice.WhenTrue, model)) && Either(Flow(choice.WhenFalse, model))
                    && IsPointer(choice.WhenTrue, model) != IsPointer(choice.WhenFalse, model):
                    throw Mixed(choice, "chooses between a pointer (T?) and an object");
                // C++ would make these the object of a reference class, which is only ever pointed at
                case BaseObjectCreationExpressionSyntax hidden when ObjectModel.IsReferenceClass(model.GetTypeInfo(hidden).Type)
                    && hidden.Parent is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression, Parent: EqualsValueClauseSyntax }:
                    throw new TranspileException($"`{hidden.Parent}` at {hidden.GetLocation().GetLineSpan()} would be held as the object of a reference "
                        + "class: `!` hides the `new` from the local that owns it - drop the `!` (docs/dialect.md)");
                case BaseObjectCreationExpressionSyntax born when model.GetTypeInfo(born).Type is ITypeParameterSymbol created && ObjectModel.IsReference(created):
                    throw new TranspileException($"`{born}` at {born.GetLocation().GetLineSpan()} creates through a type parameter held to a "
                        + "reference class, which C++ holds as the pointer - create the class itself (docs/dialect.md)");
                case InvocationExpressionSyntax call when model.GetSymbolInfo(call).Symbol
                        is IMethodSymbol { MethodKind: not (MethodKind.DelegateInvoke or MethodKind.FunctionPointerSignature) } called
                    && Defined(called).ReturnType is ITypeParameterSymbol returned && !Starred(returned)
                    && Bound(called, call, model).TryGetValue(returned, out var given) && given.Stripped:
                    throw new TranspileException($"`{call}` at {call.GetLocation().GetLineSpan()} returns the type parameter C++ deduces from a `T?` "
                        + "parameter: the object of a reference class, which is only ever pointed at - return `T?` (docs/dialect.md)");
            }
        foreach (var e in root.DescendantNodes().OfType<ExpressionSyntax>())
            if (Taker(e, model) is { Declared: true } taker && Surely(e, model) is { } gives && gives != taker.Pointer && !Stub(e, model))
                throw Mixed(e, gives ? $"is a pointer (T?) handed to {taker.Named}, an object" : $"is an object handed to {taker.Named}, a pointer (T?)");
    }

    private static bool Null(ExpressionSyntax e) => Peeled(e) is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression };

    // A native stub is never emitted: its body is whatever made the C# compile.
    private static bool Stub(SyntaxNode at, SemanticModel model)
        => ObjectModel.NativeMember(model.GetEnclosingSymbol(at.SpanStart));

    /// <summary>Whether an expression is handed to a declared pointer (`T?`).</summary>
    public static bool Target(ExpressionSyntax e, SemanticModel model) => Taker(e, model) is { Pointer: true };

    // What takes an expression where it is handed over. Declared: the model speaks for it, as it does not for an object read off a type parameter.
    private static (bool Pointer, bool Declared, string Named)? Taker(ExpressionSyntax e, SemanticModel model)
    {
        // what is reached through parentheses, a conditional arm or a coalesce is taken by the same; through `!` too, but for a `new`:
        // what owns one looks for it where it stands
        bool born = e is BaseObjectCreationExpressionSyntax, chosen = false;
        while (e.Parent is ParenthesizedExpressionSyntax
               || e.Parent is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } && !born && Either(Flow(e, model))
               || (e.Parent is ConditionalExpressionSyntax ce && ce.Condition != e)
               || e.Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression })
        {
            chosen |= e.Parent is ConditionalExpressionSyntax or BinaryExpressionSyntax;
            e = (ExpressionSyntax)e.Parent;
        }
        // a native stub's own conversion (one of an emitted class is a call by now) is C++'s to apply
        if (model.GetConversion(e).IsUserDefined) return null;
        switch (e.Parent)
        {
            case CastExpressionSyntax cast:
                return (ObjectModel.IsPointer(cast.Type, model), false, "");
            case ArgumentSyntax { Parent.Parent: { } call } argument when Given(call, argument, model) is { } given:
                return Parameter(given, argument.RefKindKeyword.IsKind(SyntaxKind.None), model);
            // an extension's receiver is its first argument
            case MemberAccessExpressionSyntax access when access.Expression == e:
                if (access.Parent is InvocationExpressionSyntax on && Given(on, e, model) is { Parameter: { } receiver } handed)
                    return Parameter(handed, receiver.RefKind == RefKind.None, model);
                return (access.Parent is InvocationExpressionSyntax ? model.GetOperation(access.Parent) : model.GetOperation(access)) switch
                {
                    IInvocationOperation { TargetMethod.ContainingType.ExtensionParameter: { } self, Instance.Syntax: var reached } => (self, reached),
                    IPropertyReferenceOperation { Property.ContainingType.ExtensionParameter: { } self, Instance.Syntax: var reached } => (self, reached),
                    _ => default((IParameterSymbol Self, SyntaxNode Reached)?),
                } is var (taken, at) && e.Span.Contains(at.Span)
                    ? (ObjectModel.IsPointer(taken.Type), Either(taken.Type) && taken.RefKind == RefKind.None, $"parameter `{taken.Name}`") : null;
            case AssignmentExpressionSyntax store when store.Right == e && Either(Flow(store.Left, model)):
                return (IsPointer(store.Left, model), store.Kind() is SyntaxKind.SimpleAssignmentExpression or SyntaxKind.CoalesceAssignmentExpression
                    && model.GetSymbolInfo(store.Left).Symbol is not IDiscardSymbol && Surely(store.Left, model) != null, $"`{store.Left}`");
            case AssignmentExpressionSyntax store when store.Right == e:
                return (ObjectModel.IsPointer(model.GetSymbolInfo(store.Left).Symbol switch
                {
                    // outside the model, as it was: a `var` local reads as annotated
                    ILocalSymbol local => local.Type,
                    IFieldSymbol field => field.Type,
                    IPropertySymbol property => property.Type,
                    IParameterSymbol parameter => parameter.Type,
                    IMethodSymbol handsOut => handsOut.ReturnType,
                    _ => model.GetTypeInfo(store.Left).Type,
                }), false, "");
            case ReturnStatementSyntax or ArrowExpressionClauseSyntax when Returning(e, model) is { } member
                && (member.IsAsync ? (member.ReturnType as INamedTypeSymbol)?.TypeArguments.FirstOrDefault() : member.ReturnType) is { } returned:
                return (ObjectModel.IsPointer(returned), Either(returned) || Starred(returned), "the return");
            case ParenthesizedLambdaExpressionSyntax { ReturnType: not null } lambda when lambda.ExpressionBody == e && model.GetSymbolInfo(lambda).Symbol is IMethodSymbol { ReturnType: var said }:
                return (ObjectModel.IsPointer(said), Either(said) || Starred(said), "the return");
            case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Identifier: var name, Parent: VariableDeclarationSyntax { Type: var written } } }:
                return Bare(written).IsVar ? (ObjectModel.IsPointer(written, model), false, "")
                    : (Written(written, model), Either(model.GetTypeInfo(Bare(written)).Type), $"`{name}`");
            case EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax { Identifier: var name, Type: var written } }:
                return (Written(written, model), Either(model.GetTypeInfo(Bare(written)).Type), $"`{name}`");
            // compared with a pointer it is one: the other side says, where that is not itself what takes it
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } compared
                when !chosen && !Defined(compared, model) && (compared.Left == e ? compared.Right : compared.Left) is var other && !Taken(other):
                return (IsPointer(other, model), false, "");
            default:
                return null;
        }
    }

    // What a parameter takes: of a method's own type parameter that C++ deduces, what its declaration says, not what Roslyn inferred from flow.
    private static (bool Pointer, bool Declared, string Named) Parameter(IArgumentOperation given, bool byValue, SemanticModel model)
    {
        var parameter = given.Parameter!;
        bool inferred = ObjectModel.IsPointer(parameter.Type);
        bool? declared = parameter.OriginalDefinition.Type switch
        {
            ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } of when given.Parent is IInvocationOperation invoked && !TypeArguments(invoked.Syntax)
                => Starred(of) || ObjectModel.IsReference(of) ? true
                    // its body takes it for an object: a `[ByVal]` class it derives from, a `new T()`
                    : of.HasConstructorConstraint || of.ConstraintTypes.Any(held => held.TypeKind == TypeKind.Class) ? false
                    // whatever the first argument given as it is: the others agree, or C++ deduces nothing
                    : DeducedFrom(invoked, of) is { Parameter: { } deducing } first && first.Syntax != given.Syntax && !Starred(deducing.OriginalDefinition.Type)
                        && Either(parameter.Type) ? Surely((ExpressionSyntax)first.Value.Syntax, model) : null,
            // a class's type parameter is what the receiver's type says, which C++ may have deduced
            ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type } when !inferred && Through(given.Parent?.Syntax) is { } receiver && Inferred(receiver, model)
                => null,
            _ => Either(parameter.Type) || Starred(parameter.Type) ? inferred : null,
        };
        return (declared ?? inferred, declared != null && byValue && !parameter.IsParams, $"parameter `{parameter.Name}`");
    }

    // What an expression holds where declarations settle it: not a lambda, a method's name, or a variable a pattern, an `out` or a `catch` declares.
    private static bool? Surely(ExpressionSyntax e, SemanticModel model)
        => model.GetConversion(Peeled(e)) is { IsAnonymousFunction: false, IsMethodGroup: false }
            && model.GetSymbolInfo(Peeled(e)).Symbol?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not (SingleVariableDesignationSyntax or CatchDeclarationSyntax)
            ? IsPointer(e, model) ? true : Sure(e, model) ? false : null : null;

    // Whether an object is one by declaration: read off a type parameter it may be a pointer to C++, which deduced it.
    private static bool Sure(ExpressionSyntax e, SemanticModel model)
    {
        switch (e = Peeled(e))
        {
            case ConditionalExpressionSyntax choice: return Sure(choice.WhenTrue, model) && Sure(choice.WhenFalse, model);
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } either: return Sure(either.Right, model);
            case AssignmentExpressionSyntax store: return Sure(store.Left, model);
            case AwaitExpressionSyntax awaited: return !Inferred(awaited.Expression, model);
            case ElementAccessExpressionSyntax { Expression: var array } element when model.GetSymbolInfo(element).Symbol is null: return !Inferred(array, model);
        }
        if (Flow(e, model) is null or ITypeParameterSymbol || e is SwitchExpressionSyntax) return false;
        return model.GetSymbolInfo(e).Symbol switch
        {
            // a lambda's natural type is inferred, its result with it
            IMethodSymbol { MethodKind: MethodKind.DelegateInvoke } => false,
            ILocalSymbol local when Initial(local) is { } first => Sure(first, model),
            ILocalSymbol local when local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ForEachStatementSyntax each => !Inferred(each.Expression, model),
            IMethodSymbol called when e is InvocationExpressionSyntax call && Defined(called).ReturnType is ITypeParameterSymbol returned
                => returned.TypeParameterKind == TypeParameterKind.Method
                    ? TypeArguments(call) || Deduced(call, model) is { } from && Sure(from.Argument, model)
                    : Through(call) is not { } receiver || !Inferred(receiver, model),
            IFieldSymbol or IPropertySymbol when Member(model.GetSymbolInfo(e).Symbol) is ITypeParameterSymbol => Through(e) is not { } receiver || !Inferred(receiver, model),
            _ => true,
        };
    }

    // Whether C++ deduced the type arguments of an expression's type, where Roslyn inferred them from flow state.
    private static bool Inferred(ExpressionSyntax e, SemanticModel model) => Peeled(e) switch
    {
        ConditionalExpressionSyntax choice => Inferred(choice.WhenTrue, model) || Inferred(choice.WhenFalse, model),
        BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } either => Inferred(either.Left, model) || Inferred(either.Right, model),
        AssignmentExpressionSyntax store => Inferred(store.Left, model),
        AwaitExpressionSyntax awaited => Inferred(awaited.Expression, model),
        var plain => model.GetSymbolInfo(plain).Symbol switch
        {
            ILocalSymbol local when Initial(local) is { } first => Inferred(first, model),
            IMethodSymbol called when plain is InvocationExpressionSyntax call
                => !TypeArguments(call) && Mentions(Defined(called).ReturnType, TypeParameterKind.Method)
                    || Mentions(Defined(called).ReturnType, TypeParameterKind.Type) && Through(call) is { } receiver && Inferred(receiver, model),
            IFieldSymbol or IPropertySymbol => Mentions(Member(model.GetSymbolInfo(plain).Symbol)!, TypeParameterKind.Type)
                && Through(plain) is { } receiver && Inferred(receiver, model),
            _ => false,
        },
    };

    private static ITypeSymbol? Member(ISymbol? member)
        => member switch { IFieldSymbol field => field.OriginalDefinition.Type, IPropertySymbol property => property.OriginalDefinition.Type, _ => null };

    private static ExpressionSyntax? Initial(ILocalSymbol local)
        => local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax
            { Initializer.Value: var first, Parent: VariableDeclarationSyntax { Type: var written } } && Bare(written).IsVar ? first : null;

    private static bool Mentions(ITypeSymbol type, TypeParameterKind kind) => type switch
    {
        IArrayTypeSymbol array => Mentions(array.ElementType, kind),
        IPointerTypeSymbol pointer => Mentions(pointer.PointedAtType, kind),
        INamedTypeSymbol named => named.TypeArguments.Any(argument => Mentions(argument, kind)),
        ITypeParameterSymbol parameter => parameter.TypeParameterKind == kind,
        _ => false,
    };

    private static ExpressionSyntax? Through(SyntaxNode? member) => member switch
    {
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: var receiver } } => receiver,
        MemberAccessExpressionSyntax { Expression: var receiver } => receiver,
        ElementAccessExpressionSyntax { Expression: var receiver } => receiver,
        _ => null,
    };

    // Whether an expression is, or chooses among, what holds whatever takes it.
    private static bool Taken(ExpressionSyntax e) => Peeled(e) switch
    {
        ConditionalExpressionSyntax choice => Taken(choice.WhenTrue) || Taken(choice.WhenFalse),
        BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } either => Taken(either.Left) || Taken(either.Right),
        var plain => plain is ThisExpressionSyntax or BaseObjectCreationExpressionSyntax or DefaultExpressionSyntax
            or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.DefaultLiteralExpression },
    };

    // A native stub's own operator: C++'s to apply (one of an emitted class is a call by now).
    private static bool Defined(ExpressionSyntax operation, SemanticModel model)
        => model.GetSymbolInfo(operation).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator };

    // The argument a call is given where `written` stands, a receiver too. Asked of the call: Roslyn has no operation for an argument under `!`.
    private static IArgumentOperation? Given(SyntaxNode call, SyntaxNode written, SemanticModel model)
        => (model.GetOperation(call) switch
        {
            IInvocationOperation invoked => invoked.Arguments,
            IObjectCreationOperation created => created.Arguments,
            IPropertyReferenceOperation indexed => indexed.Arguments,
            _ => [],
        }).FirstOrDefault(given => given.Parameter != null && written.Span.Contains(given.Syntax.Span));

    /// <summary>The member a node returns from: none in a lambda, whose return type is inferred.</summary>
    public static IMethodSymbol? Returning(SyntaxNode at, SemanticModel model) => model.GetEnclosingSymbol(at.SpanStart) switch
    {
        IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction } member => member,
        IPropertySymbol property => property.GetMethod,
        _ => null,
    };
}
