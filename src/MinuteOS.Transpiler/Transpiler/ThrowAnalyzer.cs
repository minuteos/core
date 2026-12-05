using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// Whole-program can-throw analysis. Kernel exceptions are async-result values
/// and only async methods can throw (the sync generator rejects `throw`), so
/// "can this awaited call ever deliver an exception result" is a transitive
/// closure over the await/forward graph, seeded by methods containing a
/// `throw` statement or a [Collected] allocation (which the kernel fails with
/// an exception when the arena is exhausted). The emitter elides the exception-propagation checks at
/// await sites whose callee cannot throw.
///
/// Soundness over precision: anything the analysis cannot pin down - an
/// unresolved symbol, a virtual/abstract/interface callee (any override could
/// throw), a native-marked method - is treated as throwing, so elision never
/// drops a live propagation path.
/// </summary>
sealed class ThrowAnalyzer
{
    private readonly HashSet<IMethodSymbol> _canThrow;
    private readonly TranspilerOptions _options;

    private ThrowAnalyzer(HashSet<IMethodSymbol> canThrow, TranspilerOptions options)
    {
        _canThrow = canThrow;
        _options = options;
    }

    public static ThrowAnalyzer Build(Compilation compilation, TranspilerOptions options)
    {
        // Per async method: does the body throw directly, and which methods do
        // its awaits (and, for bare-Task methods, its returned tasks) call.
        var direct = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var edges = new Dictionary<IMethodSymbol, List<IMethodSymbol>>(SymbolEqualityComparer.Default);

        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var decl in tree.GetCompilationUnitRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                if (!AsyncClassifier.IsAsync(decl, model)) continue;
                if (model.GetDeclaredSymbol(decl) is not IMethodSymbol sym) continue;

                // Awaits/throws inside a nested lambda or local function belong
                // to that body, not to this method (the classifier's rule).
                var nodes = decl.DescendantNodes(
                    n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).ToList();

                // a [Collected] allocation delivers the kernel's GcExhausted
                // exception when a full collection leaves no room (docs/gc.md)
                if (nodes.OfType<ThrowStatementSyntax>().Any()
                    || nodes.Any(n => BodyIrBuilder.IsCollectedNew(n, model)))
                    direct.Add(sym);

                var callees = new List<IMethodSymbol>();
                foreach (var n in nodes)
                {
                    // awaited calls, and every returned task of a bare-Task
                    // method (lowered as a forward or a return-await)
                    var inv = n switch
                    {
                        AwaitExpressionSyntax { Expression: InvocationExpressionSyntax i } => i,
                        ReturnStatementSyntax { Expression: InvocationExpressionSyntax i }
                            when !decl.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword)) => i,
                        ArrowExpressionClauseSyntax { Expression: InvocationExpressionSyntax i }
                            when !decl.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword)) => i,
                        _ => null,
                    };
                    if (inv != null && model.GetSymbolInfo(inv).Symbol is IMethodSymbol callee)
                        callees.Add(callee);
                }
                edges[sym] = callees;
            }
        }

        // Fixpoint: a method can throw when its body throws or any awaited
        // callee can (Query handles the conservative cases and cycles resolve
        // to their true value by iteration).
        var canThrow = new HashSet<IMethodSymbol>(direct, SymbolEqualityComparer.Default);
        var analyzer = new ThrowAnalyzer(canThrow, options);
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (m, callees) in edges)
                if (!canThrow.Contains(m) && callees.Any(analyzer.CanThrow))
                {
                    canThrow.Add(m);
                    changed = true;
                }
        }
        return analyzer;
    }

    /// <summary>Can an await of this callee ever deliver an exception result?</summary>
    public bool CanThrow(IMethodSymbol? m)
    {
        if (m == null) return true;                                    // unresolved
        m = m.OriginalDefinition;
        // the never-throwing intrinsics: scheduler suspends, async_once waits,
        // completed-task factories
        if (_options.TypeMap.SuspendIntrinsics.ContainsKey($"{m.ContainingType.ToDisplayString()}.{m.Name}"))
            return false;
        if (AsyncClassifier.IsAsyncOnce(m)) return false;
        if (m is { Name: "FromResult", ContainingType.Name: "Task" or "ValueTask" }) return false;
        // dynamic dispatch: any override could throw - stay conservative until
        // a whole-program override closure is worth its weight
        if (m.IsVirtual || m.IsAbstract || m.IsOverride
            || m.ContainingType.TypeKind == TypeKind.Interface)
            return true;
        // a transpiled method is in the table; anything else (native-marked,
        // metadata-only) is not analyzable
        return _canThrow.Contains(m)
            || m.DeclaringSyntaxReferences.Length == 0
            || MemberMarkers.CppName(m) != null || MemberMarkers.CppName(m.ContainingType) != null;
    }
}
