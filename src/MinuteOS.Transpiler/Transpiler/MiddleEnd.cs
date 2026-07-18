using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// The program-wide middle end: builds and memoizes every body's analyzed IR,
/// on demand, across files. Cross-body questions - a callee's realization, its
/// frame friendship, whether it suspends without self-registering - are
/// answered from built IRs, the one source of truth; there is no syntactic
/// realization oracle to keep in agreement.
/// </summary>
sealed class MiddleEnd
{
    private readonly CSharpCompilation _compilation;
    private readonly TranspilerOptions _options;
    private readonly ThrowAnalyzer? _throwAnalysis;
    private readonly Dictionary<SyntaxTree, SemanticModel> _models = new();
    private readonly Dictionary<SyntaxNode, BuiltBody?> _built = new();
    // The demand chain: every mid-build member here initiated (or is) a build
    // demanded from a transpiled-await site - the cycle-breaking evidence.
    private readonly HashSet<SyntaxNode> _building = new();

    public MiddleEnd(CSharpCompilation compilation, TranspilerOptions options, ThrowAnalyzer? throwAnalysis)
    {
        _compilation = compilation;
        _options = options;
        _throwAnalysis = throwAnalysis;
    }

    private SemanticModel Model(SyntaxTree tree)
        => _models.TryGetValue(tree, out var m) ? m : _models[tree] = _compilation.GetSemanticModel(tree);

    /// <summary>Builds every body in the file any emission could consume -
    /// scoped by FRONT-END facts alone (native stubs and suspend-intrinsic
    /// definitions have no transpiled bodies). Where each body's text lands -
    /// header or .cpp - is the back end's placement decision, made later.</summary>
    public Dictionary<SyntaxNode, BuiltBody> BuildAll(CompilationUnitSyntax root)
    {
        var model = Model(root.SyntaxTree);
        var map = new Dictionary<SyntaxNode, BuiltBody>();
        void Try(SyntaxNode member)
        {
            if (Get(member) is BuiltBody built) map[member] = built;
        }
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (MemberMarkers.IsNativeStub(type, model)) continue;
            foreach (var member in type.Members)
                switch (member)
                {
                    case MethodDeclarationSyntax m when !MemberMarkers.IsNativeStub(m, model)
                        && !AsyncClassifier.IsIntrinsicDefinition(m, model, _options):
                        Try(m);
                        break;
                    case ConstructorDeclarationSyntax c:
                        Try(c);
                        break;
                    case OperatorDeclarationSyntax o:
                        Try(o);
                        break;
                    case PropertyDeclarationSyntax { AccessorList: not null } prop:
                        foreach (var accessor in prop.AccessorList.Accessors)
                            Try(accessor);
                        break;
                }
        }
        return map;
    }

    /// <summary>The member's built body, building it on demand (memoized). A
    /// fresh builder per build: a demand-build fired mid-walk must not disturb
    /// the demanding builder's state.</summary>
    public BuiltBody? Get(SyntaxNode member)
    {
        if (_built.TryGetValue(member, out var b)) return b;
        _building.Add(member);
        var built = new BodyIrBuilder(Model(member.SyntaxTree), _options, _throwAnalysis, this).Build(member);
        _building.Remove(member);
        // The mid-build sentinel (ShapeOf) answered a cross-body query for this
        // member with Framed on the reasoning that a member reached mid-build sits
        // on a transpiled-await demand chain, so it awaits a transpiled callee and
        // is provably Framed. Assert it, so a future realization category or a new
        // build-time ShapeOf caller that breaks the reasoning fails loud here
        // rather than as a silent wrong ABI answer (a dropped leaf, a hang).
        if (_sentinelServed.Remove(member) && built?.Shape is { } s and not AsyncShape.Framed)
            throw new TranspileException(
                $"internal: {member.GetLocation().GetLineSpan()} was resolved Framed mid-build but finalized {s}");
        return _built[member] = built;
    }

    /// <summary>The derived realization of a method's body (null for workers
    /// and sync bodies - they have no async realization to pick). A member
    /// currently mid-build is Framed: it sits on the demand chain of a
    /// transpiled await, so it awaits a transpiled callee - and a tail
    /// suspend's sole await is an intrinsic, never a transpiled callee.</summary>
    public AsyncShape? ShapeOf(SyntaxNode decl)
    {
        if (!_building.Contains(decl)) return Get(decl)?.Shape;
        _sentinelServed.Add(decl);   // Get asserts this member finalizes Framed
        return AsyncShape.Framed;
    }
    // Members served the mid-build Framed sentinel, checked against their final
    // realization when the build completes (Get).
    private readonly HashSet<SyntaxNode> _sentinelServed = new();

    /// <summary>A transpiled child that suspends without a frame of its own (a
    /// TailSuspend, or a bare-Task forward chain ending in a suspend
    /// intrinsic) does NOT call _drSuspend itself - so the framed awaiter must
    /// register the leaf, exactly as for an async_once. A Framed child
    /// allocates its own frame and self-registers. Follows forward chains,
    /// reading each link's forwards off its built IR's DrForward closes.</summary>
    private readonly Dictionary<IMethodSymbol, bool> _framelessMemo = new(SymbolEqualityComparer.Default);

    // Memoized: a callee awaited at many sites is analyzed once, not once per
    // site. The forward-chain descent shares one chain set (the cycle break);
    // only this top-level answer - a property of the callee's forward graph -
    // is cached, so an in-progress cycle-break false is never memoized.
    public bool SuspendsFrameless(IMethodSymbol? m)
    {
        if (m == null) return false;
        if (_framelessMemo.TryGetValue(m, out var hit)) return hit;
        return _framelessMemo[m] = SuspendsFrameless(m, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
    }

    private bool SuspendsFrameless(IMethodSymbol? m, HashSet<IMethodSymbol> chain)
    {
        // A forward cycle (m forwards, eventually, back to itself) never reaches a
        // suspend intrinsic, so it never suspends frameless - the chain set breaks
        // it soundly, and unlike a fixed depth cap it cannot truncate a long-but-
        // real chain into a wrong `false` (a dropped suspension leaf, a hang).
        if (m == null || !chain.Add(m)) return false;
        if (MemberMarkers.CppName(m) != null || AsyncClassifier.IsAsyncOnce(m)) return false;
        if (BodyDeclaration(m) is not MethodDeclarationSyntax decl) return false;
        switch (ShapeOf(decl))
        {
            case AsyncShape.TailSuspend:
                return true;
            case AsyncShape.Forward:
                var model = Model(decl.SyntaxTree);
                foreach (var state in Get(decl)!.Ir.States)
                    foreach (var instr in state)
                        if (instr.Term is DrForward { Expr: InvocationExpressionSyntax inv }
                            && (AsyncClassifier.IsSuspendIntrinsic(inv, model, _options)
                                || SuspendsFrameless(model.GetSymbolInfo(inv).Symbol as IMethodSymbol, chain)))
                            return true;
                return false;
            default:
                return false;   // Framed self-registers; NoSuspend never suspends
        }
    }

    // The declaration carrying the body: for a partial method that is the
    // implementing part, not the bodiless defining part DeclaringSyntaxReferences
    // may list first (whose empty IR would misclassify the callee's realization).
    private static MethodDeclarationSyntax? BodyDeclaration(IMethodSymbol m)
    {
        foreach (var r in m.DeclaringSyntaxReferences)
            if (r.GetSyntax() is MethodDeclarationSyntax { } d && (d.Body != null || d.ExpressionBody != null))
                return d;
        return null;
    }
}
