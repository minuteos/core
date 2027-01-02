using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>What `[Constexpr]` promises of a body: C++ can evaluate it ahead of the run, so whatever every evaluation calls is `constexpr` too.</summary>
static class Constexpr
{
    /// <summary>A property whose accessors are written `constexpr`: marked so, and neither replaceable nor a static's storage.</summary>
    internal static bool Marked(IPropertySymbol property)
        => MemberMarkers.IsConstexpr(property) && !(property.IsVirtual || property.IsAbstract || property.IsOverride || property.ContainingType.TypeKind == TypeKind.Interface)
            && !(property.IsStatic && property.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, property)));

    internal static void Validate(SemanticModel model, SyntaxNode root)
    {
        foreach (var member in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            if (member is not (BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax) || model.GetDeclaredSymbol(member) is not { } symbol
                || !(symbol is IPropertySymbol property ? Marked(property) : MemberMarkers.IsConstexpr(symbol))
                // C++ drops the promise of a template that cannot keep it
                || ObjectModel.NativeMember(symbol) || symbol is IMethodSymbol { IsGenericMethod: true } || Generic(symbol.ContainingType)) continue;
            var name = symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ? symbol.ContainingType.Name : symbol.Name;
            var carried = symbol switch
            {
                IMethodSymbol method => method.Parameters.Where(p => p.RefKind == RefKind.None).Select(p => p.Type).Append(method.ReturnType),
                IPropertySymbol of => of.Parameters.Select(p => p.Type).Append(of.Type),
                _ => [],
            };
            if (carried.FirstOrDefault(Unmade) is { } unmade)
                throw new TranspileException(
                    $"`[Constexpr]` `{name}` at {member.GetLocation().GetLineSpan()} takes or gives a `{unmade.Name}`, none of whose constructors is `[Constexpr]`: "
                    + "mark one, or take the mark off this one (docs/emit-policy.md)");
            var bodies = member is BasePropertyDeclarationSyntax { AccessorList.Accessors: var accessors } ? accessors : Enumerable.Repeat<SyntaxNode>(member, 1);
            if (bodies.Select(body => Run(body, model)).FirstOrDefault(call => call != null) is not { } run) continue;
            throw new TranspileException(
                $"`[Constexpr]` `{name}` at {run.At.GetLocation().GetLineSpan()} always calls `{run.Callee.ToDisplayString()}`, which is not `[Constexpr]`: "
                + "mark that one too, or take the mark off this one (docs/emit-policy.md)");
        }
    }

    // A class held by value that C++ can make no constant of.
    private static bool Unmade(ITypeSymbol type)
        => type is INamedTypeSymbol made && !ObjectModel.Native(made) && ObjectModel.IsByValueObject(made)
            && (made.InstanceConstructors.All(c => !c.IsImplicitlyDeclared && !MemberMarkers.IsConstexpr(c)) || made.BaseType is { } above && Unmade(above));

    private static bool Generic(INamedTypeSymbol? type) => type != null && (type.TypeParameters.Length > 0 || Generic(type.ContainingType));

    private sealed record Call(SyntaxNode At, IMethodSymbol Callee);

    // The first call that every evaluation of a node makes and that C++ cannot evaluate.
    private static Call? Run(SyntaxNode? node, SemanticModel model)
    {
        Call? In(SyntaxNode? part) => Run(part, model);
        Call? First(IEnumerable<SyntaxNode> parts) => parts.Select(In).FirstOrDefault(call => call != null);
        // one of two is evaluated
        Call? Either(SyntaxNode one, SyntaxNode? other) => other != null && In(one) is { } call && In(other) != null ? call : null;
        switch (node)
        {
            case null or AttributeListSyntax or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or ParameterSyntax:
                return null;
            case ExpressionSyntax constant when model.GetConstantValue(constant).HasValue:
                return null;
            case ConditionalExpressionSyntax c:
                return In(c.Condition) ?? Either(c.WhenTrue, c.WhenFalse);
            case IfStatementSyntax i:
                return In(i.Condition) ?? Either(i.Statement, i.Else?.Statement);
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalAndExpression or (int)SyntaxKind.LogicalOrExpression or (int)SyntaxKind.CoalesceExpression } b:
                return In(b.Left);
            case AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceAssignmentExpression } a:
                return In(a.Left);
            case AssignmentExpressionSyntax a:
                return Stored(a, model) ?? In(a.Right);
            case ConditionalAccessExpressionSyntax a:
                return In(a.Expression);
            case SwitchExpressionSyntax s:
                return In(s.GoverningExpression);
            case SwitchStatementSyntax s:
                return In(s.Expression);
            case WhileStatementSyntax w:
                return In(w.Condition);
            case ForStatementSyntax f:
                return In(f.Declaration) ?? First(f.Initializers) ?? In(f.Condition);
            case CommonForEachStatementSyntax e:
                return In(e.Expression);
            case BlockSyntax b:
                // a statement that may leave makes the ones behind it run or not
                return First(b.Statements.Take(b.Statements.TakeWhile(s => !Leaves(s)).Count() + 1));
            case ConstructorDeclarationSyntax c:
                return Built(c, model) ?? In(c.Body) ?? In(c.ExpressionBody);
        }
        return First(node.ChildNodes()) ?? (node is ExpressionSyntax x && MiddleEnd.Calls(x, model).FirstOrDefault(callee => !Evaluated(callee)) is { } run ? new(x, run) : null);
    }

    private static bool Leaves(StatementSyntax statement)
        => statement.DescendantNodesAndSelf(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
            .Any(n => n is ReturnStatementSyntax or ThrowStatementSyntax or ThrowExpressionSyntax or GotoStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax);

    // A store reads its target only if it computes with it, and calls a property's setter if there is one.
    private static Call? Stored(AssignmentExpressionSyntax store, SemanticModel model)
    {
        if (model.GetSymbolInfo(store.Left).Symbol is not IPropertySymbol { RefKind: RefKind.None } property) return Run(store.Left, model);
        var receiver = store.Left switch
        {
            MemberAccessExpressionSyntax m => Run(m.Expression, model),
            ElementAccessExpressionSyntax e => Run(e.Expression, model) ?? Run(e.ArgumentList, model),
            _ => null,
        };
        bool reads = !store.IsKind(SyntaxKind.SimpleAssignmentExpression);
        return receiver ?? (new[] { reads ? property.GetMethod : null, property.SetMethod }.FirstOrDefault(accessor => accessor != null && !Evaluated(accessor)) is { } run
            ? new(store, run) : null);
    }

    // What runs ahead of a constructor's body: the initializers of its class's members, then the constructor it names or the base's.
    private static Call? Built(ConstructorDeclarationSyntax made, SemanticModel model)
    {
        var type = model.GetDeclaredSymbol(made)!.ContainingType;
        if (made.Initializer is { } named && model.GetSymbolInfo(named).Symbol is IMethodSymbol target)
        {
            if (Run(named.ArgumentList, model) is { } given) return given;
            if (!Evaluated(target)) return new(named, target);
            if (named.IsKind(SyntaxKind.ThisConstructorInitializer)) return null;
        }
        else if (type.BaseType?.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length == 0) is { } implied && !Evaluated(implied))
            return new(made, implied);
        return type.DeclaringSyntaxReferences.SelectMany(part => ((TypeDeclarationSyntax)part.GetSyntax()).Members)
            .Where(member => !member.Modifiers.Any(SyntaxKind.StaticKeyword) && !member.Modifiers.Any(SyntaxKind.ConstKeyword))
            .SelectMany(member => member switch
            {
                FieldDeclarationSyntax field => field.Declaration.Variables.Select(v => v.Initializer),
                PropertyDeclarationSyntax property => [property.Initializer],
                _ => [],
            })
            .Select(value => value == null ? null : Run(value.Value, model.Compilation.GetSemanticModel(value.SyntaxTree))).FirstOrDefault(call => call != null);
    }

    // What the native side declares is its own to say.
    private static bool Evaluated(IMethodSymbol callee)
    {
        callee = (callee.ReducedFrom ?? callee).OriginalDefinition;
        if (ObjectModel.NativeMember(callee)) return true;
        return callee.AssociatedSymbol is IPropertySymbol property ? Marked(property)
            : callee.IsImplicitlyDeclared || MemberMarkers.IsConstexpr(callee)
                || callee.MethodKind is not (MethodKind.Ordinary or MethodKind.UserDefinedOperator or MethodKind.Conversion or MethodKind.Constructor);
    }
}
