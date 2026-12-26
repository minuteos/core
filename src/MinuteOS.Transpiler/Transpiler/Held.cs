using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>What an expression or a local holds in C++, a pointer (`T?`) or a value (`T`). Declarations and operands decide:
/// Roslyn's annotation of an expression or of a `var` is flow state, and what is printed does not follow it (docs/dialect.md).</summary>
static class Held
{
    public static bool IsPointer(ExpressionSyntax e, SemanticModel model)
    {
        while (e is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression })
            e = e is ParenthesizedExpressionSyntax inner ? inner.Expression : ((PostfixUnaryExpressionSyntax)e).Operand;
        // a `new` is the object itself wherever no pointer is asked for, of a reference class too: a temporary
        return e is BaseObjectCreationExpressionSyntax ? Target(e, model) : ObjectModel.IsPointer(Type(e, model));
    }

    public static bool IsPointer(ILocalSymbol local, SemanticModel model) => ObjectModel.IsPointer(Type(local, model));

    /// <summary>The expression's type, annotated as what it is printed as.</summary>
    public static ITypeSymbol? Type(ExpressionSyntax e, SemanticModel model)
        => Flow(e, model) is { IsReferenceType: true } type ? type.WithNullableAnnotation(Annotation(Nullable(e, model))) : Flow(e, model);

    /// <summary>The local's type, annotated as what it is declared as in C++.</summary>
    public static ITypeSymbol Type(ILocalSymbol local, SemanticModel model)
        => local.Type.IsReferenceType ? local.Type.WithNullableAnnotation(Annotation(Nullable(local, model))) : local.Type;

    private static NullableAnnotation Annotation(bool nullable) => nullable ? NullableAnnotation.Annotated : NullableAnnotation.NotAnnotated;

    private static bool Annotated(ITypeSymbol? type) => type?.NullableAnnotation == NullableAnnotation.Annotated;

    // a target-typed expression has no type of its own, only the one it converts to
    private static ITypeSymbol? Flow(ExpressionSyntax e, SemanticModel model) => model.GetTypeInfo(e) is var info ? info.Type ?? info.ConvertedType : null;

    private static TypeSyntax Bare(TypeSyntax written)
        => written switch { ScopedTypeSyntax scoped => Bare(scoped.Type), RefTypeSyntax byRef => byRef.Type, _ => written };

    private static bool Nullable(ILocalSymbol local, SemanticModel model) => local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() switch
    {
        // `auto` is what initializes it
        VariableDeclaratorSyntax { Initializer.Value: var first, Parent: VariableDeclarationSyntax { Type: var written } } when Bare(written).IsVar
            => Nullable(first, model),
        VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type: var written } } => Bare(written) is NullableTypeSyntax,
        // `for (auto b : src)` is the element, whatever is declared
        ForEachStatementSyntax each => Annotated(model.GetForEachStatementInfo(each).ElementType),
        _ => Annotated(local.Type),
    };

    private static bool Nullable(ExpressionSyntax e, SemanticModel model)
    {
        switch (e)
        {
            case ParenthesizedExpressionSyntax inner:
                return Nullable(inner.Expression, model);
            case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } sure:
                return Nullable(sure.Operand, model);
            case RefExpressionSyntax byRef:
                return Nullable(byRef.Expression, model);
            case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } or DefaultExpressionSyntax { Type: NullableTypeSyntax }:
                return true;
            // what it is handed to decides what is printed: `this` or `*this`, an owner or an object, null or an empty object
            case ThisExpressionSyntax or BaseObjectCreationExpressionSyntax or DefaultExpressionSyntax
                or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.DefaultLiteralExpression }:
                return Target(e, model);
            case CastExpressionSyntax cast:
                return cast.Type is NullableTypeSyntax;
            case ConditionalExpressionSyntax choice:
                return Nullable(choice.WhenTrue, model) || Nullable(choice.WhenFalse, model);
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } either:
                return Nullable(either.Right, model);
            case AssignmentExpressionSyntax store:
                return Nullable(store.Left, model);
            case AwaitExpressionSyntax { Expression: var awaited } when Type(awaited, model) is INamedTypeSymbol { TypeArguments: [var result] }:
                return Annotated(result);
            // an array's element: its annotation is declared, the expression's own is flow state
            case ElementAccessExpressionSyntax { Expression: var array } when Flow(array, model) is IArrayTypeSymbol { ElementType: var element }:
                return Annotated(element);
        }
        return model.GetSymbolInfo(e).Symbol switch
        {
            ILocalSymbol local => Nullable(local, model),
            IParameterSymbol parameter => Annotated(parameter.Type),
            IFieldSymbol field => Annotated(field.Type),
            IPropertySymbol property => Annotated(property.Type),
            IMethodSymbol method => Annotated(method.ReturnType),
            _ => Annotated(Flow(e, model)),
        };
    }

    /// <summary>Whether an expression is handed to a declared pointer (`T?`): an argument's parameter, a store's target, a
    /// return's type, an initializer's local.</summary>
    public static bool Target(ExpressionSyntax e, SemanticModel model)
    {
        // a target reached through parentheses, `!`, a conditional arm or a coalesce is the same target
        while (e.Parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression }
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
                return IsPointer(a.Left, model);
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
