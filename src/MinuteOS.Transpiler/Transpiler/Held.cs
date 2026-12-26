using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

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
            : Either(Flow(Peeled(e), model)) ? Pointer(e, model) : ObjectModel.IsPointer(Before(e, model));

    public static bool IsPointer(ILocalSymbol local, SemanticModel model) => local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() switch
    {
        // `auto` is what initializes it
        VariableDeclaratorSyntax { Initializer.Value: var first, Parent: VariableDeclarationSyntax { Type: var written } } when Bare(written).IsVar
            => IsPointer(first, model),
        VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type: var written } }
            => Either(local.Type) ? Written(written, model) : written is NullableTypeSyntax,
        // `for (auto b : src)` is the element, whatever is declared
        ForEachStatementSyntax each when Either(local.Type) => ObjectModel.IsPointer(model.GetForEachStatementInfo(each).ElementType),
        _ => ObjectModel.IsPointer(local.Type),
    };

    /// <summary>The expression's type, annotated as what it is printed as.</summary>
    public static ITypeSymbol? Type(ExpressionSyntax e, SemanticModel model)
        => Flow(e, model) is var type && Either(type) ? type!.WithNullableAnnotation(Annotation(Pointer(e, model)))
            // null or an empty object, of a type parameter too: the target decides
            : Peeled(e) is DefaultExpressionSyntax or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.DefaultLiteralExpression }
                && model.GetTypeInfo(e).Type is { IsReferenceType: true } empty ? empty.WithNullableAnnotation(Annotation(Defaulted(Peeled(e), model)))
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

    private static ExpressionSyntax Peeled(ExpressionSyntax e) => e switch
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
            case AwaitExpressionSyntax { Expression: var awaited } when Flow(awaited, model) is INamedTypeSymbol { TypeArguments: [var result] }:
                return ObjectModel.IsPointer(result);
            // an array's element: its annotation is declared, the expression's own is flow state
            case ElementAccessExpressionSyntax { Expression: var array } when Flow(array, model) is IArrayTypeSymbol { ElementType: var element }:
                return ObjectModel.IsPointer(element);
        }
        var symbol = model.GetSymbolInfo(e).Symbol;
        if (symbol is IMethodSymbol called && e is InvocationExpressionSyntax call && Deduced(called, call) is { } from)
            return Starred(from.Returned) || !Starred(from.Parameter.Type) && IsPointer(from.Argument, model);
        return symbol switch
        {
            ILocalSymbol local => IsPointer(local, model),
            IParameterSymbol parameter => ObjectModel.IsPointer(parameter.Type),
            IFieldSymbol field => ObjectModel.IsPointer(field.Type),
            IPropertySymbol property => ObjectModel.IsPointer(property.Type),
            // a method that is named, not called, is a delegate's value
            IMethodSymbol method when e is not (SimpleNameSyntax or MemberAccessExpressionSyntax or AnonymousFunctionExpressionSyntax)
                => ObjectModel.IsPointer(method.ReturnType),
            _ => ObjectModel.IsPointer(Flow(e, model)),
        };
    }

    // `T?` of a type parameter printed `T*` (CppTypeMapper): one held to `class` or to a `[ByVal]` class. C++ then deduces `T` as what is pointed at.
    private static bool Starred(ITypeSymbol type)
        => type is ITypeParameterSymbol { NullableAnnotation: NullableAnnotation.Annotated, IsReferenceType: true } && !ObjectModel.IsReference(type);

    // A call returning its own type parameter, which C++ deduces from an argument as printed: Roslyn infers it from that argument's flow state.
    private static (ITypeSymbol Returned, IParameterSymbol Parameter, ExpressionSyntax Argument)? Deduced(IMethodSymbol called, InvocationExpressionSyntax call)
    {
        var defined = (called.ReducedFrom ?? called).OriginalDefinition;
        if (defined.ReturnType is not ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } returned
            || call.Expression is GenericNameSyntax or MemberAccessExpressionSyntax { Name: GenericNameSyntax }
            || defined.Parameters.FirstOrDefault(p => SymbolEqualityComparer.Default.Equals(p.Type, returned)) is not { } parameter)
            return null;
        // an extension's receiver is its first parameter
        int at = parameter.Ordinal - (called.ReducedFrom != null ? 1 : 0);
        var argument = at < 0 ? (call.Expression as MemberAccessExpressionSyntax)?.Expression
            : at < call.ArgumentList.Arguments.Count ? call.ArgumentList.Arguments[at].Expression : null;
        return argument != null ? (returned, parameter, argument) : null;
    }

    /// <summary>Where a pointer meets an object inside one expression, C++ has no conversion and the dialect inserts none.</summary>
    public static void Validate(SemanticModel model, SyntaxNode root)
    {
        TranspileException Mixed(SyntaxNode at, string what)
            => new($"`{at}` at {at.GetLocation().GetLineSpan()} {what} - the dialect inserts no deref and takes no address: "
                + "write the one you mean on both sides (docs/dialect.md)");
        foreach (var e in root.DescendantNodes().OfType<ExpressionSyntax>())
            switch (e)
            {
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
                case InvocationExpressionSyntax call when model.GetSymbolInfo(call).Symbol is IMethodSymbol called && Deduced(called, call) is { } from
                    && !Starred(from.Returned) && Starred(from.Parameter.Type) && Always(Flow(from.Argument, model)):
                    throw new TranspileException($"`{call}` at {call.GetLocation().GetLineSpan()} returns the type parameter C++ deduces from a `T?` "
                        + "parameter: the object of a reference class, which is only ever pointed at - return `T?` (docs/dialect.md)");
            }
    }

    /// <summary>Whether an expression is handed to a declared pointer (`T?`): an argument's parameter, a store's target, a
    /// return's type, an initializer's local.</summary>
    public static bool Target(ExpressionSyntax e, SemanticModel model)
    {
        // a target reached through parentheses, a conditional arm or a coalesce is the same target; through `!` too, but for a `new`:
        // what owns one looks for it where it stands
        bool born = e is BaseObjectCreationExpressionSyntax;
        while (e.Parent is ParenthesizedExpressionSyntax
               || e.Parent is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } && !born && Either(Flow(e, model))
               || (e.Parent is ConditionalExpressionSyntax ce && ce.Condition != e)
               || e.Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression })
            e = (ExpressionSyntax)e.Parent;
        switch (e.Parent)
        {
            case CastExpressionSyntax cast:
                return ObjectModel.IsPointer(cast.Type, model);
            case ArgumentSyntax arg when arg.Parent is BaseArgumentListSyntax list
                && model.GetSymbolInfo(list.Parent!).Symbol is IMethodSymbol m:
                int idx = list.Arguments.IndexOf(arg);
                return idx >= 0 && idx < m.Parameters.Length && ObjectModel.IsPointer(m.Parameters[idx].Type);
            case AssignmentExpressionSyntax a when a.Right == e:
                return Either(Flow(a.Left, model)) ? IsPointer(a.Left, model) : ObjectModel.IsPointer(model.GetSymbolInfo(a.Left).Symbol switch
                {
                    // outside the model, as it was: a `var` local reads as annotated
                    ILocalSymbol local => local.Type,
                    IFieldSymbol field => field.Type,
                    IPropertySymbol property => property.Type,
                    IParameterSymbol parameter => parameter.Type,
                    IMethodSymbol handsOut => handsOut.ReturnType,
                    _ => model.GetTypeInfo(a.Left).Type,
                });
            // the enclosing member's declared return type (a method, a property or indexer accessor, a local function - not the outer method)
            case ReturnStatementSyntax:
            case ArrowExpressionClauseSyntax:
                var returned = EnclosingReturnType(e);
                return AsyncResult(returned?.Parent, model, out var result) ? ObjectModel.IsPointer(result) : returned != null && ObjectModel.IsPointer(returned, model);
            case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax decl } }:
                return ObjectModel.IsPointer(decl.Type, model);
            case EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property }:
                return ObjectModel.IsPointer(property.Type, model);
            default:
                return false;
        }
    }

    public static bool AsyncResult(SyntaxNode? member, SemanticModel model, out ITypeSymbol? result)
    {
        result = member is MethodDeclarationSyntax method
            && model.GetDeclaredSymbol(method) is { IsAsync: true, ReturnType: INamedTypeSymbol { TypeArguments: [var word] } } ? word : null;
        return result != null;
    }

    /// <summary>The declared return type of the member a node returns from. Stops at a lambda: its return type is inferred.</summary>
    public static TypeSyntax? EnclosingReturnType(SyntaxNode n)
    {
        foreach (var a in n.Ancestors())
            switch (a)
            {
                case AnonymousFunctionExpressionSyntax: return null;
                case LocalFunctionStatementSyntax lf: return lf.ReturnType;
                case MethodDeclarationSyntax m: return m.ReturnType;
                case PropertyDeclarationSyntax p: return p.Type;
                case IndexerDeclarationSyntax ix: return ix.Type;
            }
        return null;
    }
}
