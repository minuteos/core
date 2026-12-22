using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

/// <summary>C++ chooses among the overloads of what it names itself - a constructor, an operator, an indexer, a conversion -
/// by its own rules, so there it is given operands that leave it nothing to choose by (docs/dialect.md, Core contracts).</summary>
static class CppOverloads
{
    public static void Validate(SemanticModel model, SyntaxNode root)
    {
        // the emitted call lists its arguments as written, so written they stand where their parameters do
        foreach (var named in root.DescendantNodes().OfType<ArgumentSyntax>().Where(a => a.NameColon != null))
            if (model.GetOperation(named) is IArgumentOperation { Parameter: { } to, Parent: var call } && named.Parent is BaseArgumentListSyntax list
                && list.Arguments.IndexOf(named) != to.Ordinal - (call is IInvocationOperation { Arguments: [{ Syntax: not ArgumentSyntax }, ..] } ? 1 : 0))
                throw new TranspileException(
                    $"`{named}` at {named.GetLocation().GetLineSpan()} names a parameter out of its position - the emitted call would hand it to "
                    + "another: write the arguments in the order of the parameters (docs/dialect.md)");

        // a template binds a member of the type it is given, where C# bound the constraint's
        foreach (var hider in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Select(d => model.GetDeclaredSymbol(d)).OfType<INamedTypeSymbol>()
                     .Where(t => !ObjectModel.Native(t)).SelectMany(t => t.GetMembers()).Where(m => m is IPropertySymbol or IFieldSymbol && !m.IsImplicitlyDeclared))
            for (var at = hider.ContainingType.BaseType; at is { SpecialType: SpecialType.None }; at = at.BaseType)
                if (at.GetMembers(hider.Name).FirstOrDefault(m => m is IPropertySymbol or IFieldSymbol && m.DeclaredAccessibility != Accessibility.Private
                        && !Overrides(hider as IPropertySymbol, m)) is { } hidden)
                    throw new TranspileException(
                        $"`{hider.ToDisplayString()}` at {hider.Locations[0].GetLineSpan()} hides `{hidden.ToDisplayString()}` - C++ has one member of a name in a "
                        + "class, and generic code would reach this one where C# reaches the hidden one: rename it (docs/dialect.md)");

        // an implicit conversion is an operation no syntax of its own stands for: reached from the roots
        var roots = root.DescendantNodes().Select(n => model.GetOperation(n)).Where(op => op is { Parent: null }).Distinct();
        foreach (var op in roots.SelectMany(r => r!.DescendantsAndSelf()))
        {
            (ISymbol? bound, IEnumerable<IOperation> operands) = op switch
            {
                IObjectCreationOperation { Constructor: { } built } born => (built, Written(born.Arguments)),
                IInvocationOperation { TargetMethod: { MethodKind: MethodKind.Constructor } chained } to => (chained, Written(to.Arguments)),
                IPropertyReferenceOperation { Property: { IsIndexer: true } indexer } read => (indexer, Written(read.Arguments)),
                IBinaryOperation { OperatorMethod: { } o } b => (o, [b.LeftOperand, b.RightOperand]),
                ICompoundAssignmentOperation { OperatorMethod: { } o } a => (o, o.Parameters.Length == 2 ? [a.Target, a.Value] : [a.Value]),
                IConversionOperation { OperatorMethod: { } o } c => (o, [c.Operand]),
                _ => default((ISymbol?, IEnumerable<IOperation>)),
            };
            if (bound == null || !bound.DeclaringSyntaxReferences.Any() || ObjectModel.Native(bound.ContainingType)) continue;
            var values = operands.ToList();

            if (bound is IMethodSymbol { MethodKind: MethodKind.Conversion } made)
            {
                // emitted as the type's conversion to itself (docs/shapes.md, `conversion-from`): a constructor would run instead
                if (SymbolEqualityComparer.Default.Equals(made.ReturnType.OriginalDefinition, made.ContainingType.OriginalDefinition))
                    throw Unsettled(op, bound, "is a conversion declared in the type it makes, which C++ has no member for: make it a constructor or a named method");
                // a conversion out is chosen by the type wanted, and C++ sees only the type the value ends up as
                if (op.Parent is IConversionOperation { OperatorMethod: null } && Others(made, 1).Any())
                    throw Unsettled(op, bound, $"is one of several conversions and is converted again: cast it to `{made.ReturnType.ToDisplayString()}` first");
                continue;
            }

            // C++ learns such an operand's type from the template's argument, and takes the operator of whatever that is
            if (bound is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator } && values.FirstOrDefault(v => Plain(v).Type is ITypeParameterSymbol) is { } generic)
                throw Unsettled(generic, bound, "is of a type parameter, so C++ takes the operator of whatever type it is given: call a named method");
            var rivals = Others(bound, values.Count).ToList();
            // C++ adds a copy constructor to every class
            if (op is IObjectCreationOperation && values is [var only] && Plain(only).Type is { } given && ObjectModel.IsByValueObject(given) && Derives(given, bound.ContainingType)
                && !SymbolEqualityComparer.Default.Equals(Parameters(bound)[0].Type.OriginalDefinition, bound.ContainingType.OriginalDefinition))
                throw Unsettled(only, bound, "is itself of the type constructed, which C++ copies instead");
            if (rivals.Count == 0) continue;
            for (int i = 0; i < values.Count && i < Parameters(bound).Length; i++)
                if (Parameters(bound)[i] is { RefKind: RefKind.None or RefKind.In or RefKind.RefReadOnlyParameter, Type: var taken } && !Exact(values[i], taken, rivals.Select(r => Parameters(r)[i].Type)))
                    throw Unsettled(values[i], bound, $"has another overload and is not of the parameter's type as written: cast it to `{taken.ToDisplayString()}`");
        }
    }

    static IEnumerable<IOperation> Written(IEnumerable<IArgumentOperation> arguments)
        => arguments.Where(a => a.ArgumentKind != ArgumentKind.DefaultValue).Select(a => a.Value);

    static bool Overrides(IPropertySymbol? by, ISymbol what)
    {
        for (var at = by?.OverriddenProperty; at != null; at = at.OverriddenProperty)
            if (SymbolEqualityComparer.Default.Equals(at.OriginalDefinition, what.OriginalDefinition)) return true;
        return false;
    }

    static IOperation Plain(IOperation value)
    {
        while (value is IConversionOperation { IsImplicit: true } converted) value = converted.Operand;
        return value;
    }

    static bool Derives(ITypeSymbol? t, ITypeSymbol from)
    {
        for (var at = t; at != null; at = at.BaseType)
            if (SymbolEqualityComparer.Default.Equals(at.OriginalDefinition, from.OriginalDefinition)) return true;
        return false;
    }

    // The other members of the name C++ could take a use with this many operands for.
    static IEnumerable<ISymbol> Others(ISymbol bound, int operands)
        => (bound is IMethodSymbol { MethodKind: MethodKind.Conversion } made
                ? bound.ContainingType.GetMembers().Where(m => m is IMethodSymbol { MethodKind: MethodKind.Conversion } c
                    && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, made.Parameters[0].Type))
                : bound.ContainingType.GetMembers(bound.Name))
            .Where(m => !SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, bound.OriginalDefinition) && !m.IsImplicitlyDeclared
                && Parameters(m).Length >= operands && Parameters(m).Skip(operands).All(p => p.IsOptional || p.IsParams));

    static bool IsArithmetic(ITypeSymbol? t)
        => t?.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_Double or SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

    // Whether C++ sees the operand as of the parameter's very type: written as that type, with nothing C# converts and
    // nothing C++ types its own way - an arithmetic expression, a `sizeof`, a literal typed by its size.
    static bool Exact(IOperation value, ITypeSymbol taken, IEnumerable<ITypeSymbol> rivals)
    {
        var plain = Plain(value);
        return plain switch
        {
            // `NULL` is an integer, and a string literal a pointer, which is a `bool`
            ILiteralOperation { ConstantValue.Value: null } => !rivals.Any(IsArithmetic),
            ILiteralOperation { ConstantValue.Value: string } or INameOfOperation => !rivals.Any(r => r.SpecialType == SpecialType.System_Boolean),
            // what C# makes of the arguments itself: a `params` array
            _ when plain.IsImplicit || !SymbolEqualityComparer.Default.Equals(plain.Type, taken) => false,
            ILiteralOperation => plain.Syntax is LiteralExpressionSyntax written && (written.Token.Value is int or bool or double or float
                || written.Token.Value is uint && written.Token.Text.EndsWith("u", StringComparison.OrdinalIgnoreCase)),
            IUnaryOperation { OperatorKind: UnaryOperatorKind.Minus, Operand: ILiteralOperation { ConstantValue.Value: int and not int.MinValue } } => true,
            IBinaryOperation { OperatorMethod: null, Type.SpecialType: SpecialType.System_Boolean } => true,
            IBinaryOperation or IUnaryOperation or IConditionalOperation or ICoalesceOperation or ISizeOfOperation or IDefaultValueOperation
                or IIncrementOrDecrementOperation or IAssignmentOperation => false,
            _ => true,
        };
    }

    static System.Collections.Immutable.ImmutableArray<IParameterSymbol> Parameters(ISymbol member)
        => member switch { IMethodSymbol m => m.Parameters, IPropertySymbol p => p.Parameters, _ => [] };

    static TranspileException Unsettled(IOperation at, ISymbol bound, string why)
        => new($"`{at.Syntax}` at {at.Syntax.GetLocation().GetLineSpan()}, given to `{bound.ToDisplayString()}`, {why} - C++ names that member itself and "
            + "chooses by its own rules, not C#'s (docs/dialect.md)");
}
