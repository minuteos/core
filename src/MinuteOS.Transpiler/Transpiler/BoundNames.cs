using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

/// <summary>The program with what C++ would resolve again by rules of its own written out as what C# bound (docs/dialect.md, Core contracts).</summary>
static class BoundNames
{
    const string Bound = "minuteos.operator";

    /// <summary>Whether a method is one the rewrite made of an operator, a conversion or an indexer.</summary>
    public static bool Made(MethodDeclarationSyntax method) => method.HasAnnotations(Bound);

    public static CSharpCompilation Lower(CSharpCompilation compilation, List<SyntaxTree> trees)
    {
        // an indexer keeps `[]` where its class sees no other: C++ has nothing to choose there
        var indexers = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var types = compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type).OfType<INamedTypeSymbol>().ToList();
        foreach (var t in types)
        {
            var seen = new List<IPropertySymbol>();
            // what an interface sees are those of the interfaces its C++ class derives from
            var along = t.TypeKind == TypeKind.Interface ? ObjectModel.Derived(t) : Chain(t);
            foreach (var at in along)
                seen.AddRange(at.GetMembers().OfType<IPropertySymbol>().Where(p => p is { IsIndexer: true, OverriddenProperty: null }).Select(p => p.OriginalDefinition));
            static IEnumerable<INamedTypeSymbol> Chain(INamedTypeSymbol from)
            {
                for (INamedTypeSymbol? at = from; at is { SpecialType: SpecialType.None } && !ObjectModel.Native(at); at = at.BaseType) yield return at;
            }
            if (seen.Count > 1) indexers.UnionWith(seen);
        }
        // an indexer and what it overrides or implements are one function in C++: named together
        for (int before = -1; before != indexers.Count;)
        {
            before = indexers.Count;
            foreach (var t in types.Where(t => !ObjectModel.Native(t)))
            {
                // the one that implements may be a base's
                var ties = t.AllInterfaces.SelectMany(i => i.GetMembers().OfType<IPropertySymbol>()).Where(m => m.IsIndexer)
                    .Select(m => (m, t.FindImplementationForInterfaceMember(m) as IPropertySymbol))
                    .Concat(t.GetMembers().OfType<IPropertySymbol>().Where(p => p.IsIndexer).Select(p => (p, p.OverriddenProperty)));
                foreach (var (one, other) in ties)
                    if (other != null && (indexers.Contains(one.OriginalDefinition) || indexers.Contains(other.OriginalDefinition)))
                        indexers.UnionWith([one.OriginalDefinition, other.OriginalDefinition]);
            }
        }
        var lowered = compilation;
        for (int i = 0; i < trees.Count; i++)
        {
            var root = trees[i].GetRoot();
            var named = new Rewriter(compilation.GetSemanticModel(trees[i]), indexers).Rewrite(root);
            if (named == root) continue;
            var tree = trees[i].WithRootAndOptions(named, trees[i].Options);
            lowered = lowered.ReplaceSyntaxTree(trees[i], tree);
            trees[i] = tree;
        }
        if (lowered == compilation) return compilation;

        var errors = lowered.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0)
            throw new TranspileException(TranspilerDriver.FormatDiagnostics("an operator, a conversion, an overloaded indexer or a member of a generic base "
                + "is used where it cannot be written out by name - call a named method there (docs/dialect.md)", errors));
        // a name is resolved once more, among the functions made: a call must come to the one its operator did, and nothing the program wrote to any
        var made = trees.SelectMany(t => t.GetRoot().GetAnnotatedNodes(Bound)).OfType<MethodDeclarationSyntax>().Select(m => m.Identifier.Text).ToHashSet();
        foreach (var tree in trees)
        {
            var model = lowered.GetSemanticModel(tree);
            foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Where(n => made.Contains(n.Identifier.Text)))
            {
                var call = name.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax c } callee && callee.Name == name ? c : null;
                var asked = call?.GetAnnotations(Bound).FirstOrDefault()?.Data;
                var reached = model.GetSymbolInfo(name).Symbol?.OriginalDefinition.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax().GetAnnotations(Bound).FirstOrDefault()?.Data;
                if (asked != reached)
                    throw new TranspileException(asked != null
                        ? $"`{call}` at {call!.GetLocation().GetLineSpan()} names another function than the one C# chose - call a named method (docs/dialect.md)"
                        : $"`{name}` at {name.GetLocation().GetLineSpan()} is the name an operator or an indexer of its type is called by - name the method otherwise (docs/dialect.md)");
            }
        }
        return lowered;
    }

    // an operator of an interface is reached through a type parameter, which C++ resolves where the template is used (docs/dialect.md, Idioms)
    static bool Emitted(ISymbol? m) => m is { DeclaringSyntaxReferences.Length: > 0 } and not IMethodSymbol { ContainingType.TypeKind: TypeKind.Interface }
        && !ObjectModel.Native(m.ContainingType);

    static string Name(ISymbol op) => op switch
    {
        // C# has no two conversions of one type to another, and no two methods apart by what they return
        IMethodSymbol { MethodKind: MethodKind.Conversion, OriginalDefinition: var made } => $"{op.Name}__{CppNames.Code(made.Parameters[0].Type)}_{CppNames.Code(made.ReturnType)}",
        IPropertySymbol => "get_Item",
        // beside the operator that stays one, its function cannot take the operator's .NET name
        IMethodSymbol kept when Implements(kept.OriginalDefinition) => (kept.ExplicitInterfaceImplementations.FirstOrDefault() ?? kept).Name + "__fn",
        _ => op.Name,
    };

    static bool Implements(IMethodSymbol op) => op.ContainingType.AllInterfaces.SelectMany(i => i.GetMembers())
        .Any(m => SymbolEqualityComparer.Default.Equals(op.ContainingType.FindImplementationForInterfaceMember(m), op));

    static SyntaxAnnotation Mark(ISymbol op)
    {
        var declared = op.OriginalDefinition.DeclaringSyntaxReferences[0];
        return new SyntaxAnnotation(Bound, $"{declared.SyntaxTree.FilePath}:{declared.Span.Start}");
    }

    static bool Dependent(ITypeSymbol t) => t switch
    {
        ITypeParameterSymbol => true,
        INamedTypeSymbol named => named.TypeArguments.Any(Dependent) || named.ContainingType is { } holder && Dependent(holder),
        IArrayTypeSymbol array => Dependent(array.ElementType),
        IPointerTypeSymbol pointer => Dependent(pointer.PointedAtType),
        IFunctionPointerTypeSymbol { Signature: var f } => Dependent(f.ReturnType) || f.Parameters.Any(p => Dependent(p.Type)),
        _ => false,
    };

    sealed class Rewriter(SemanticModel model, HashSet<ISymbol> indexers) : CSharpSyntaxRewriter
    {
        // the uses each expression stands for, outermost first
        readonly Dictionary<SyntaxNode, List<IOperation>> _uses = new();
        readonly Dictionary<SyntaxNode, List<OperatorDeclarationSyntax>> _kept = new();

        public SyntaxNode Rewrite(SyntaxNode root)
        {
            var roots = root.DescendantNodes().Select(n => model.GetOperation(n)).Where(op => op is { Parent: null }).Distinct();
            foreach (var op in roots.SelectMany(r => r!.DescendantsAndSelf()))
                if (Emitted(Operator(op)))
                {
                    if (!_uses.TryGetValue(op.Syntax, out var at)) _uses[op.Syntax] = at = [];
                    at.Add(op);
                }
            foreach (var each in root.DescendantNodes().OfType<CommonForEachStatementSyntax>())
            {
                if (model.GetForEachStatementInfo(each).ElementConversion is { IsUserDefined: true, MethodSymbol: var by } && Emitted(by))
                    throw Unnamed(each.Expression, by!, "converts each element where no call can stand: convert it in the body");
                // the emitted range-for calls `begin` and `end`, which C# binds nowhere
                if (model.GetTypeInfo(each.Expression).Type is { } walked && (walked is ITypeParameterSymbol
                        || walked is INamedTypeSymbol { DeclaringSyntaxReferences.Length: > 0 } declared && !ObjectModel.Native(declared)))
                    throw new TranspileException($"`{each.Expression}` at {each.Expression.GetLocation().GetLineSpan()} is walked by `GetEnumerator` in C#, "
                        + $"where the emitted loop calls `begin` and `end` of `{walked.Name}` - walk it with a loop of its own (docs/dialect.md)");
            }
            return Visit(root);
        }

        ISymbol? Operator(IOperation op) => op switch
        {
            IPropertyReferenceOperation { Property: var read } when indexers.Contains(read.OriginalDefinition) => read,
            IBinaryOperation b => b.OperatorMethod,
            IUnaryOperation u => u.OperatorMethod,
            ICompoundAssignmentOperation a => a.OperatorMethod,
            IIncrementOrDecrementOperation s => s.OperatorMethod,
            IConversionOperation c => c.OperatorMethod,
            _ => null,
        };

        public override SyntaxNode? Visit(SyntaxNode? node)
        {
            var visited = base.Visit(node);
            if (node != null && _kept.Remove(node, out var kept)) return ((TypeDeclarationSyntax)visited!).AddMembers([.. kept]);
            if (node == null || !_uses.TryGetValue(node, out var uses)) return visited;
            var called = visited!;
            for (int i = uses.Count - 1; i >= 0; i--)
                called = Call(uses[i], called as ExpressionSyntax ?? throw Unnamed(node, Operator(uses[i])!, "is used in a form no call stands for")).WithTriviaFrom(called);
            // every line after stays the line it was: the debug mapping is by line
            int lost = visited!.ToFullString().Count(c => c == '\n') - called.ToFullString().Count(c => c == '\n');
            return called.WithTrailingTrivia(Enumerable.Repeat(SyntaxFactory.LineFeed, Math.Max(lost, 0)).Concat(called.GetTrailingTrivia()));
        }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node) => Through(node);

        public override SyntaxNode? VisitGenericName(GenericNameSyntax node) => Through((SimpleNameSyntax)base.VisitGenericName(node)!, node);

        // C++ does not look an unqualified name up in a base that depends on a type parameter: it takes what an enclosing scope has of it
        ExpressionSyntax Through(SimpleNameSyntax visited, SimpleNameSyntax? written = null)
        {
            var name = written ?? visited;
            var bound = model.GetSymbolInfo(name).Symbol;
            if (name.Parent is MemberAccessExpressionSyntax { Name: var right } && right == name
                || name.IsVar || name.Parent is QualifiedNameSyntax { Right: var named } && named == name
                || name.Parent is MemberBindingExpressionSyntax or AliasQualifiedNameSyntax or NameColonSyntax or NameEqualsSyntax
                || name.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } member && member.Left == name
                || bound is not (IFieldSymbol or IPropertySymbol or IEventSymbol or IMethodSymbol { MethodKind: MethodKind.Ordinary } or INamedTypeSymbol { ContainingType: not null }))
                return visited;
            // found as C# finds it: in the class and its bases, then in each class around it
            var around = model.GetEnclosingSymbol(name.SpanStart);
            for (var holder = around as INamedTypeSymbol ?? around?.ContainingType; holder != null; holder = holder.ContainingType)
            {
                bool dependent = false;
                // an interface's bases are the interfaces it lists
                var listed = holder.TypeKind == TypeKind.Interface
                    ? holder.AllInterfaces.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, bound.ContainingType.OriginalDefinition)) : null;
                for (var at = listed ?? holder; at != null; dependent |= at.BaseType is { } b && Dependent(b), at = at.BaseType)
                    if (SymbolEqualityComparer.Default.Equals(at.OriginalDefinition, bound.ContainingType.OriginalDefinition))
                        return !(dependent || listed != null && Dependent(listed)) ? visited
                            // a type is named in more places than a rewrite of expressions reaches
                            : bound is INamedTypeSymbol ? throw new TranspileException($"`{name}` at {name.GetLocation().GetLineSpan()} is a type nested in "
                                + $"`{at.ToDisplayString()}`, a base that depends on a type parameter, where C++ does not look for it (docs/dialect.md)")
                            : SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                                bound.IsStatic ? Named(at, name.SpanStart) : SyntaxFactory.ThisExpression(), visited.WithoutTrivia()).WithTriviaFrom(visited);
            }
            return visited;
        }

        public override SyntaxNode? VisitOperatorDeclaration(OperatorDeclarationSyntax node)
        {
            var op = model.GetDeclaredSymbol(node);
            var visited = (OperatorDeclarationSyntax)base.VisitOperatorDeclaration(node)!;
            if (!Emitted(op)) return visited;
            // what implements an operator of an interface stays an operator beside its function: C++ finds it where a template is used with the type
            if (Implements(op!))
            {
                if (!_kept.TryGetValue(node.Parent!, out var kept)) _kept[node.Parent!] = kept = [];
                var forward = Static(op!, node.SpanStart, [.. node.ParameterList.Parameters.Select(p => SyntaxFactory.IdentifierName(p.Identifier.WithoutTrivia()))]);
                kept.Add(Flat(node.WithAttributeLists(default).WithBody(null).WithExpressionBody(SyntaxFactory.ArrowExpressionClause(forward))
                    .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken))).WithoutTrivia());
            }
            return Function(visited, op!, visited.ReturnType);
        }

        // written on one line, so that no line after moves
        static T Flat<T>(T node) where T : SyntaxNode
            => node.ReplaceTrivia(node.DescendantTrivia(), (_, t) => t.IsKind(SyntaxKind.WhitespaceTrivia) ? t : SyntaxFactory.Space);

        public override SyntaxNode? VisitConversionOperatorDeclaration(ConversionOperatorDeclarationSyntax node)
        {
            var op = model.GetDeclaredSymbol(node);
            var visited = (ConversionOperatorDeclarationSyntax)base.VisitConversionOperatorDeclaration(node)!;
            if (Emitted(op) && Implements(op!))
                throw Unnamed(node, op!, "implements a conversion of an interface, which nothing here reaches through a type parameter");
            return Emitted(op) ? Function(visited, op!, visited.Type.WithTrailingTrivia(SyntaxFactory.Space)) : visited;
        }

        public override SyntaxNode? VisitIndexerDeclaration(IndexerDeclarationSyntax node)
        {
            var indexer = model.GetDeclaredSymbol(node)!;
            var visited = (IndexerDeclarationSyntax)base.VisitIndexerDeclaration(node)!;
            if (!indexers.Contains(indexer.OriginalDefinition)) return visited;
            // a write through an indexer is refused where it stands, so its setter is nothing the program reaches
            var get = visited.AccessorList?.Accessors.FirstOrDefault(a => a.IsKind(SyntaxKind.GetAccessorDeclaration));
            // as `operator[]` is, the getter is one a `const` object can be read through
            var constant = SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Attribute(SyntaxFactory.ParseName("global::MinuteOS.Attributes.Const"))))
                .WithTrailingTrivia(SyntaxFactory.Space);
            var plain = visited.WithoutLeadingTrivia();
            return Lined(visited, SyntaxFactory.MethodDeclaration(plain.AttributeLists.Add(constant), plain.Modifiers, plain.Type, plain.ExplicitInterfaceSpecifier,
                    SyntaxFactory.Identifier(Name(indexer)), null, SyntaxFactory.ParameterList(plain.ParameterList.Parameters), default,
                    get?.Body, plain.ExpressionBody ?? get?.ExpressionBody, get?.Body == null ? SyntaxFactory.Token(SyntaxKind.SemicolonToken) : default)
                .WithTriviaFrom(visited).WithAdditionalAnnotations(Mark(indexer)));
        }

        static MethodDeclarationSyntax Function(BaseMethodDeclarationSyntax op, IMethodSymbol symbol, TypeSyntax returns)
        {
            return Lined(op, SyntaxFactory.MethodDeclaration(op.AttributeLists, op.Modifiers, returns, null, SyntaxFactory.Identifier(Name(symbol)), null,
                    op.ParameterList, default, op.Body, op.ExpressionBody, op.SemicolonToken)
                .WithAdditionalAnnotations(Mark(symbol)));
        }

        // the body and what follows stay on the lines they were: the debug mapping is by line
        static MethodDeclarationSyntax Lined(SyntaxNode was, MethodDeclarationSyntax now)
        {
            static SyntaxNode? Body(SyntaxNode of) => of.ChildNodes().LastOrDefault(n => n is BlockSyntax or ArrowExpressionClauseSyntax)
                ?? of.ChildNodes().OfType<AccessorListSyntax>().SelectMany(a => a.Accessors).Where(a => a.IsKind(SyntaxKind.GetAccessorDeclaration)).Select(Body).FirstOrDefault();
            static int Lines(SyntaxNode of, SyntaxNode? upTo)
                => of.ToFullString().AsSpan(0, (upTo?.SpanStart ?? of.FullSpan.End) - of.FullSpan.Start).Count('\n');
            static T Down<T>(T node, int lines) where T : SyntaxNode
                => node.WithLeadingTrivia(Enumerable.Repeat(SyntaxFactory.LineFeed, lines).Concat(node.GetLeadingTrivia()));
            if (Body(now) is { } body)
                now = now.ReplaceNode(body, Down(body, Lines(was, Body(was)) - Lines(now, body)));
            int below = Lines(was, null) - Lines(now, null);
            return now.WithTrailingTrivia(Enumerable.Repeat(SyntaxFactory.LineFeed, below).Concat(now.GetTrailingTrivia()));
        }

        ExpressionSyntax Call(IOperation use, ExpressionSyntax written)
        {
            if (use is IPropertyReferenceOperation { Property: var indexer })
            {
                if (indexer.RefKind == RefKind.None && (use.Parent is IAssignmentOperation to && to.Target == use || use.Parent is IIncrementOrDecrementOperation step && step.Target == use))
                    throw new TranspileException($"write to `{use.Syntax}` at {use.Syntax.GetLocation().GetLineSpan()} is not supported - an indexer has no "
                        + "setter here: return a `ref` from its getter");
                return written is ElementAccessExpressionSyntax read
                    ? SyntaxFactory.InvocationExpression(
                            SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, read.Expression, SyntaxFactory.IdentifierName(Name(indexer))),
                            SyntaxFactory.ArgumentList(SyntaxFactory.Token(SyntaxKind.OpenParenToken).WithTriviaFrom(read.ArgumentList.OpenBracketToken),
                                read.ArgumentList.Arguments, SyntaxFactory.Token(SyntaxKind.CloseParenToken).WithTriviaFrom(read.ArgumentList.CloseBracketToken)))
                        .WithAdditionalAnnotations(Mark(indexer))
                    : throw Unnamed(use.Syntax, indexer, "is used in a form no call stands for");
            }
            var op = (IMethodSymbol)Operator(use)!;
            switch (use)
            {
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr }:
                    throw Unnamed(use.Syntax, op, "is reached through `&&` or `||`: write the test and the `&` or `|` apart");
                case IBinaryOperation when written is BinaryExpressionSyntax both:
                    return Static(op, use.Syntax.SpanStart, Operands(written, both.Left, both.Right));
                case IUnaryOperation:
                    // the `true` a condition asks of its operand has no syntax of its own
                    return Static(op, use.Syntax.SpanStart, use.IsImplicit ? [written.WithoutTrivia()] : Operands(written, ((PrefixUnaryExpressionSyntax)written).Operand));
                case ICompoundAssignmentOperation a when written is AssignmentExpressionSyntax store:
                    if (a.InConversion.MethodSymbol != null || a.OutConversion.MethodSymbol != null)
                        throw Unnamed(use.Syntax, op, "converts its target on the way: write the assignment out");
                    return Stored(use, op, a.Target, Operands(written, store.Left, store.Right));
                case IIncrementOrDecrementOperation s:
                    if (s.IsPostfix && !Discarded(use))
                        throw Unnamed(use.Syntax, op, "leaves the value from before the step: step it in a statement of its own");
                    return Stored(use, op, s.Target, Operands(written, (written as PrefixUnaryExpressionSyntax)?.Operand ?? ((PostfixUnaryExpressionSyntax)written).Operand));
                // the cast's own conversion, not one made of what the cast gives: C# may convert before it and after, by its own rules
                case IConversionOperation when written is CastExpressionSyntax cast && use.Syntax is CastExpressionSyntax asked
                        && !SymbolEqualityComparer.Default.Equals(model.GetConversion(asked).MethodSymbol?.OriginalDefinition, op.OriginalDefinition):
                    // the cast that stays keeps the lines it stood on
                    bool stays = !SymbolEqualityComparer.Default.Equals(op.ReturnType, model.GetTypeInfo(asked).Type);
                    var from = stays ? cast.Expression.WithoutTrivia() : Operands(written, cast.Expression)[0];
                    if (model.GetTypeInfo(asked.Expression).Type is { } given && !SymbolEqualityComparer.Default.Equals(given, op.Parameters[0].Type))
                        from = SyntaxFactory.CastExpression(Type(op.Parameters[0].Type, use), from);
                    ExpressionSyntax made = Static(op, use.Syntax.SpanStart, from);
                    return stays ? cast.WithExpression(made.WithLeadingTrivia(cast.Expression.GetLeadingTrivia())) : made;
                case IConversionOperation:
                    return Static(op, use.Syntax.SpanStart, written.WithoutTrivia());
                default:
                    throw Unnamed(use.Syntax, op, "is used in a form no call stands for");
            }
        }

        // an operand stays on the line it was, whatever stood before it: a step is mapped by its line
        static ExpressionSyntax[] Operands(ExpressionSyntax whole, params ExpressionSyntax[] operands)
        {
            int at = whole.SpanStart;
            return [.. operands.Select(operand =>
            {
                int lines = whole.ToFullString().AsSpan(at - whole.FullSpan.Start, operand.SpanStart - at).Count('\n');
                at = operand.Span.End;
                return operand.WithoutTrivia().WithLeadingTrivia(Enumerable.Repeat(SyntaxFactory.LineFeed, lines));
            })];
        }

        ExpressionSyntax Stored(IOperation use, IMethodSymbol op, IOperation place, ExpressionSyntax[] sides)
        {
            var (to, value) = (sides[0], sides[1..]);
            if (!op.IsStatic)
            {
                if (!Discarded(use)) throw Unnamed(use.Syntax, op, "is used for its value: write it as a statement of its own");
                return SyntaxFactory.InvocationExpression(
                        SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, to, SyntaxFactory.IdentifierName(Name(op))), Arguments(value))
                    .WithAdditionalAnnotations(Mark(op));
            }
            // a property is read by its getter and written by its setter, each once: what reaches it is what would run twice
            IEnumerable<IOperation>? reached = place is not IPropertyReferenceOperation { Property: var p } ? [place]
                : !Emitted(p) || p.RefKind == RefKind.None ? place.ChildOperations : null;
            if (reached?.All(r => r is IInstanceReferenceOperation || CppCodeGenerator.IsRepeatableRead((ExpressionSyntax)((r as IArgumentOperation)?.Value ?? r).Syntax, model)
                    && !r.DescendantsAndSelf().Any(d => d is IConversionOperation { OperatorMethod: not null })) != true)
                throw Unnamed(use.Syntax, op, "reads its target and writes it, so what reaches the target would be evaluated twice: bind that to a local first");
            if (place.Syntax.DescendantNodesAndSelf().Any(n => n is MemberBindingExpressionSyntax or ElementBindingExpressionSyntax
                    && !place.Syntax.Span.Contains(n.Ancestors().OfType<ConditionalAccessExpressionSyntax>().First().Span)))
                throw Unnamed(use.Syntax, op, "writes what `?.` reached, which the call would read outside it: test for null first");
            ExpressionSyntax stored = SyntaxFactory.AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, to,
                SyntaxFactory.Token(SyntaxKind.EqualsToken).WithLeadingTrivia(SyntaxFactory.Space).WithTrailingTrivia(SyntaxFactory.Space),
                Static(op, use.Syntax.SpanStart, [Flat(to), .. value]));
            return Discarded(use) ? stored : SyntaxFactory.ParenthesizedExpression(stored);
        }

        static bool Discarded(IOperation step) => step.Parent is IExpressionStatementOperation;

        InvocationExpressionSyntax Static(IMethodSymbol op, int at, params ExpressionSyntax[] operands)
            => SyntaxFactory.InvocationExpression(
                    SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, Named(op.ContainingType, at), SyntaxFactory.IdentifierName(Name(op))),
                    Arguments(operands))
                .WithAdditionalAnnotations(Mark(op));

        TypeSyntax Type(ITypeSymbol type, IOperation use) => SyntaxFactory.ParseTypeName(type.ToMinimalDisplayString(model, use.Syntax.SpanStart));

        // a type as what a member is reached through: `Outer.V` is a member access there, not a qualified name
        ExpressionSyntax Named(ITypeSymbol type, int at) => SyntaxFactory.ParseExpression(type.ToMinimalDisplayString(model, at));

        static ArgumentListSyntax Arguments(IEnumerable<ExpressionSyntax> values)
            => SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(values.Select(SyntaxFactory.Argument),
                values.Skip(1).Select(_ => SyntaxFactory.Token(SyntaxKind.CommaToken).WithTrailingTrivia(SyntaxFactory.Space))));

        static TranspileException Unnamed(SyntaxNode at, ISymbol op, string why)
            => new($"`{at}` at {at.GetLocation().GetLineSpan()} uses `{op.ToDisplayString()}`, which {why} (docs/dialect.md)");
    }
}
