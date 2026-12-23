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
    /// definitions have no transpiled bodies) - into the memoized cache. The
    /// emitters read it back through Get; where each body's text lands (header
    /// or .cpp) is the back end's placement decision, made later.</summary>
    public void BuildAll(CompilationUnitSyntax root)
    {
        var model = Model(root.SyntaxTree);
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (MemberMarkers.IsNativeStub(type, model)) continue;
            foreach (var member in type.Members)
                switch (member)
                {
                    case MethodDeclarationSyntax m when !MemberMarkers.IsNativeStub(m, model)
                        && !AsyncClassifier.IsIntrinsicDefinition(m, model, _options):
                        Get(m);
                        break;
                    case ConstructorDeclarationSyntax c:
                        Get(c);
                        break;
                    case PropertyDeclarationSyntax { AccessorList: not null } prop:
                        foreach (var accessor in prop.AccessorList.Accessors)
                            Get(accessor);
                        break;
                }
        }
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
    private List<INamedTypeSymbol>? _collected;

    /// <summary>Every [Collected] class in the program in type-index order
    /// (qualified name, ordinal): the index a header word carries, the
    /// allocation lowering names, and the emitted table lists - one source
    /// (docs/gc.md).</summary>
    public IReadOnlyList<INamedTypeSymbol> CollectedTypes
    {
        get
        {
            if (_collected != null) return _collected;
            var types = new List<INamedTypeSymbol>();
            foreach (var tree in _compilation.SyntaxTrees)
            {
                var model = Model(tree);
                foreach (var td in tree.GetCompilationUnitRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
                    if (model.GetDeclaredSymbol(td) is INamedTypeSymbol t && MemberMarkers.IsCollected(t)
                        && !types.Contains(t, SymbolEqualityComparer.Default))
                        types.Add(t);
            }
            return _collected = types.OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal).ToList();
        }
    }

    public int CollectedTypeIndex(INamedTypeSymbol t)
    {
        var types = CollectedTypes;
        for (int i = 0; i < types.Count; i++)
            if (SymbolEqualityComparer.Default.Equals(types[i], t)) return i;
        throw new InvalidOperationException($"{t} is not a [Collected] type");
    }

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

    // Memoized escape summaries (docs/memory.md Tier 0, cross-body): does the
    // value passed at (method, position) escape the callee's own body? Position
    // -1 is the receiver (`this`), 0.. a parameter. Tier-0 escape analysis
    // consults this so an owned object can flow through the calls that only borrow
    // it - used through its own methods, or passed to a function that keeps it
    // caged - instead of being rejected the moment a call touches it.
    private static readonly IEqualityComparer<(IMethodSymbol, int, bool)> s_keyCmp = new EscapeKeyComparer();
    private readonly Dictionary<(IMethodSymbol, int, bool), bool> _escapes = new(s_keyCmp);

    public bool Escapes(IMethodSymbol method, int position, bool held = false)
    {
        (method, position) = Unreduce(method, position);
        var key = ((IMethodSymbol)method.OriginalDefinition, position, held);
        return _escapes.TryGetValue(key, out var hit)
            ? hit
            : _escapes[key] = Escapes(method, position, held, new HashSet<(IMethodSymbol, int, bool)>(s_keyCmp));
    }

    // A reduced extension call (`x.Ext(a)`) presents the receiver as `this` and
    // its parameter list without it, but the declaration is a static method
    // whose first parameter IS the receiver: analyze that form, or the receiver
    // is never seen (a body stashing it reads as a borrow) and every argument
    // resolves one parameter off.
    private (IMethodSymbol, int) Unreduce(IMethodSymbol m, int position)
        => m.MethodKind == MethodKind.ReducedExtension && m.ReducedFrom is { } from ? (from, position + 1)
            : Extended(m) is { } member ? (member, position - 1) : (m, position);

    // An extension block's member called in static form is its implementation method: the member, with the block's parameter first.
    private IMethodSymbol? Extended(IMethodSymbol m)
        => m is { IsStatic: true, IsImplicitlyDeclared: true }
            && m.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is MethodDeclarationSyntax { Parent: ExtensionBlockDeclarationSyntax } written
            && Model(written.SyntaxTree).GetDeclaredSymbol(written) is { IsStatic: false } member ? member : null;

    // The chain set breaks call cycles: a cycle reaching no real escape does not
    // escape (the least fixpoint), and only the top-level answer - a property of
    // the whole call graph - is memoized, never an in-progress optimistic false.
    private bool Escapes(IMethodSymbol method, int position, bool held, HashSet<(IMethodSymbol, int, bool)> chain)
    {
        (method, position) = Unreduce(method, position);
        var m = (IMethodSymbol)method.OriginalDefinition;
        if (_escapes.TryGetValue((m, position, held), out var hit)) return hit;
        if (position < 0 && m.IsStatic) return false;
        if (m.ContainingType?.TypeKind == TypeKind.Interface) return true;
        // a virtual call may run any implementation of its slot: the join over them (docs/byref.md)
        if (m.IsVirtual || m.IsAbstract || m.IsOverride)
        {
            _overriders ??= InterruptContract.Overriders(_compilation);
            var slot = InterruptContract.Slot(m);
            return BodyEscapes(slot, position, held, chain)
                || (_overriders.TryGetValue(slot, out var all) && all.Any(o => BodyEscapes(o, position, held, chain)));
        }
        return BodyEscapes(m, position, held, chain);
    }

    private Dictionary<IMethodSymbol, List<IMethodSymbol>>? _overriders;

    private bool BodyEscapes(IMethodSymbol m, int position, bool held, HashSet<(IMethodSymbol, int, bool)> chain)
    {
        if (!chain.Add((m, position, held)) || m.IsAbstract) return false;
        EscapeOracle escapes = (c, p, h) => Escapes(c, p, h, chain);
        if (m.MethodKind == MethodKind.Constructor)
        {
            if (MemberMarkers.CppName(m.ContainingType) != null) return true;
            if (position >= 0)
                return !held || !Holds(m, position, escapes);
            if (ChainedCtorKeepsThis(m, chain)) return true;
            if (m.IsImplicitlyDeclared) return false;
        }
        // A native or unresolved target could stash the value behind an unseen
        // body, so it escapes conservatively - the analysis never guesses across
        // an opaque edge.
        if (MemberMarkers.CppName(m) != null)
            return true;
        if (CalleeBody(m) is not { } cb)
            return position >= 0 || !IsAutoAccessor(m);
        var model = Model(cb.Body.SyntaxTree);
        // an extension block's receiver is the block's parameter, not `this`
        if (position < 0)
            return m.ContainingType is { TypeKind: TypeKind.Extension, ExtensionParameter: { } receiver }
                ? TacEscape.ParameterEscapesBody(receiver, cb.Body, model, escapes)
                : TacEscape.ReceiverEscapesBody(cb.Body, model, escapes);
        if (position >= cb.Params.Count || model.GetDeclaredSymbol(cb.Params[position]) is not { } param)
            return true;
        return TacEscape.ParameterEscapesBody(param, cb.Body, model, escapes);
    }

    private bool ChainedCtorKeepsThis(IMethodSymbol ctor, HashSet<(IMethodSymbol, int, bool)> chain)
    {
        if (ctor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ConstructorDeclarationSyntax { Initializer: { } init })
            return Model(init.SyntaxTree).GetSymbolInfo(init).Symbol is not IMethodSymbol next || Escapes(next, -1, false, chain);
        // no initializer: the base constructor that takes no argument - the join over those that can
        return ctor.ContainingType.BaseType is { SpecialType: SpecialType.None } b
            && b.InstanceConstructors.Where(InterruptContract.TakesNothing).Any(c => Escapes(c, -1, false, chain));
    }

    // Whether a constructor only borrows the parameter or keeps it in borrow fields of the object it builds.
    private bool Holds(IMethodSymbol ctor, int position, EscapeOracle escapes)
    {
        // a struct is copied whole, and what it keeps with it
        if (!ctor.ContainingType.IsReferenceType
            || ctor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not ConstructorDeclarationSyntax decl
            || (decl.Body ?? (SyntaxNode?)decl.ExpressionBody) is not { } body || position >= decl.ParameterList.Parameters.Count)
            return false;
        var model = Model(decl.SyntaxTree);
        var param = model.GetDeclaredSymbol(decl.ParameterList.Parameters[position])!;
        // an argument can leave through `: base(p)`, outside the body the parameter walk reads
        if (decl.Initializer?.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Any(id => SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, param)) == true)
            return false;
        return TacEscape.ParameterHeld(param, body, model, escapes, f => BorrowField(f, escapes));
    }

    // A field whose value never leaves through it, so what a holder keeps there dies with the holder.
    private bool BorrowField(IFieldSymbol field, EscapeOracle escapes)
        => field.DeclaredAccessibility == Accessibility.Private
            && ObjectModel.IsPointer(field.Type)
            && field.ContainingType.DeclaringSyntaxReferences.All(r =>
                TacEscape.FieldOnlyBorrowed(field, r.GetSyntax(), Model(r.SyntaxTree), escapes));

    // A bodiless accessor of a transpiled auto-property only reads or writes its backing field.
    private static bool IsAutoAccessor(IMethodSymbol m)
        => m.AssociatedSymbol is IPropertySymbol auto
            && MemberMarkers.CppName(auto) == null && MemberMarkers.CppName(m.ContainingType) == null
            && m.ContainingType.GetMembers().OfType<IFieldSymbol>()
                .Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, auto));

    private readonly Dictionary<IMethodSymbol, bool> _quiet = new(SymbolEqualityComparer.Default);

    /// <summary>Whether a call to this method changes nothing an operand
    /// evaluated around it could read (docs/tac-ir.md, evaluation order): its
    /// body assigns only its own locals and value parameters, and calls only
    /// quiet methods.</summary>
    public bool Quiet(IMethodSymbol method)
        => _quiet.TryGetValue(method.OriginalDefinition, out var hit) ? hit
            : _quiet[method.OriginalDefinition] = Quiet(method, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));

    // The chain set breaks call cycles, as for Escapes: a cycle that changes nothing changes nothing.
    private bool Quiet(IMethodSymbol method, HashSet<IMethodSymbol> chain)
    {
        var m = method.OriginalDefinition;
        if (_quiet.TryGetValue(m, out var hit)) return hit;
        if (!chain.Add(m)) return true;
        if (m.IsAsync || m.IsVirtual || m.IsAbstract || m.IsOverride || m.MethodKind == MethodKind.Constructor
            || m.ContainingType?.TypeKind == TypeKind.Interface || MemberMarkers.CppName(m) != null)
            return false;
        // SlotBorrows.Ordered relies on it: what may empty a slot is never quiet, whatever the scan below sees (docs/handoff.md, C)
        if (HasSlots && Empties(m)) return false;
        if (CalleeBody(m) is not { } cb)
            // a native getter (a span's length, its indexer) only reads: the contract of docs/dialect.md
            return m.MethodKind == MethodKind.PropertyGet && (IsAutoAccessor(m) || m.IsExtern);
        var model = Model(cb.Body.SyntaxTree);
        return !cb.Body.DescendantNodesAndSelf().Any(n => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax
            || Stored(n) is { } target && !IsOwnLocal(model.GetSymbolInfo(target).Symbol)
            || n is ExpressionSyntax x && Calls(x, model).Any(callee => !Quiet(callee, chain)));
    }

    /// <summary>What a node stores into: an assignment's target, or what `++`/`--` steps.</summary>
    internal static ExpressionSyntax? Stored(SyntaxNode n) => n switch
    {
        AssignmentExpressionSyntax a => a.Left,
        PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PreIncrementExpression or (int)SyntaxKind.PreDecrementExpression } u => u.Operand,
        PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PostIncrementExpression or (int)SyntaxKind.PostDecrementExpression } u => u.Operand,
        _ => null,
    };

    /// <summary>A local or value parameter: storage only its own body names.</summary>
    internal static bool IsOwnLocal(ISymbol? s)
        => s is ILocalSymbol { RefKind: RefKind.None } or IParameterSymbol { RefKind: RefKind.None };

    /// <summary>The code an expression node itself calls: a method, an operator, a
    /// user conversion, a property's getter.</summary>
    internal static IEnumerable<IMethodSymbol> Calls(ExpressionSyntax x, SemanticModel model)
    {
        if (model.GetConversion(x).MethodSymbol is { } conversion) yield return conversion;
        switch (model.GetSymbolInfo(x).Symbol)
        {
            // a method's name is not a call: the invocation, operator or conversion node is
            case IMethodSymbol { MethodKind: not (MethodKind.BuiltinOperator or MethodKind.AnonymousFunction) } m
                when x is not (SimpleNameSyntax or MemberAccessExpressionSyntax):
                yield return m;
                break;
            // an instance [CppName] property is a duck-typed field
            case IPropertySymbol { GetMethod: { } getter } p when p.IsStatic || MemberMarkers.CppName(p) == null:
                yield return getter;
                break;
        }
    }

    private readonly Dictionary<IMethodSymbol, bool> _ownsReturn = new(SymbolEqualityComparer.Default);

    /// <summary>Whether a call to this method hands the caller an owner: pinned
    /// by [Owned], or INFERRED - every return of a pointer-returning sync body
    /// is a fresh `new` of the exact return type, a call to another owning
    /// method of the same type or an owner it holds by name (docs/memory.md Tier 1 slice 5). Bottom-up over
    /// the call graph; a cycle is pessimistically not owning (recursion keeps
    /// the explicit pin), so inference only ever legalizes programs that today
    /// fail loud - it never changes a compiling program's meaning.</summary>
    public bool OwnsReturn(IMethodSymbol? method)
    {
        if (method == null) return false;
        var m = Definition(method);
        if (_ownsReturn.TryGetValue(m, out var hit)) return hit;
        return _ownsReturn[m] = OwnsReturn(m, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));
    }

    private bool OwnsReturn(IMethodSymbol m, HashSet<IMethodSymbol> chain)
    {
        if (_ownsReturn.TryGetValue(m, out var hit)) return hit;
        if (MemberMarkers.IsOwnedReturn(m)) return true;
        // a caller may know it by a declaration that says nothing of an owner
        if (MemberMarkers.Declarations(m).Skip(1).Any()) return false;
        if (!chain.Add(m)) return false;
        if (m.IsAsync || m.MethodKind is not (MethodKind.Ordinary or MethodKind.LocalFunction)
            || m.IsVirtual || m.IsAbstract || m.IsOverride
            || !ObjectModel.IsPointer(m.ReturnType)
            || MemberMarkers.CppName(m) != null || MemberMarkers.ExternCName(m) != null)
            return false;
        var (body, arrow) = ProducerBody(m);
        if (body == null && arrow == null) return false;
        var tree = (body ?? (SyntaxNode)arrow!).SyntaxTree;
        var model = Model(tree);
        bool owns(IMethodSymbol c) => OwnsReturn((IMethodSymbol)c.OriginalDefinition, chain);
        if (arrow != null && !OwnedContract.ConformsAsOwnedReturn(arrow, m, model, owns))
            return false;
        if (body != null)
        {
            bool any = false;
            foreach (var r in body.DescendantNodes().OfType<ReturnStatementSyntax>())
            {
                if (TacEscape.InNestedCallable(r, body) || r.Expression is not { } e) continue;
                any = true;
                if (!OwnedContract.ConformsAsOwnedReturn(e, m, model, owns)) return false;
            }
            if (!any) return false;
        }
        return true;
    }

    private readonly Dictionary<IMethodSymbol, bool> _ownsNothing = new(SymbolEqualityComparer.Default);

    /// <summary>Whether an owning call may hand back nothing (docs/handoff.md): its receipt is released under a check.</summary>
    public bool OwnsNothing(IMethodSymbol method)
        => HasSlots && (_ownsNothing.TryGetValue(Definition(method), out var hit) ? hit
            : _ownsNothing[Definition(method)] = OwnsNothing(method, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default)));

    // The chain set breaks call cycles, as for Escapes: a cycle that reaches no take hands back what was made.
    private bool OwnsNothing(IMethodSymbol m, HashSet<IMethodSymbol> chain)
    {
        m = Definition(m);
        if (_ownsNothing.TryGetValue(m, out var hit)) return hit;
        if (MemberMarkers.IsTake(m) || Opaque(m)) return true;
        if (!chain.Add(m)) return false;
        foreach (var target in Targets(m))
        {
            var (body, arrow) = ProducerBody(target);
            if ((body ?? (SyntaxNode?)arrow) is not { } syntax) continue;
            var model = Model(syntax.SyntaxTree);
            var returned = arrow != null ? [arrow]
                : body!.DescendantNodes().OfType<ReturnStatementSyntax>().Where(r => !TacEscape.InNestedCallable(r, body)).Select(r => r.Expression);
            // an owner handed back by name is what its receipt was given
            if (returned.Select(e => e is IdentifierNameSyntax && model.GetSymbolInfo(e).Symbol is ILocalSymbol l ? OwnedContract.Receipt(l, model) : e)
                    .Any(e => e is InvocationExpressionSyntax && model.GetSymbolInfo(e).Symbol is IMethodSymbol callee
                        && OwnsReturn(callee) && OwnsNothing(callee, chain)))
                return true;
        }
        return false;
    }

    private static bool Opaque(IMethodSymbol m)
        => m.MethodKind == MethodKind.DelegateInvoke || m.ContainingType?.TypeKind == TypeKind.Interface;

    private IEnumerable<IMethodSymbol> Targets(IMethodSymbol m)
    {
        if (m.PartialImplementationPart is { } body) return [body];
        if (!(m.IsVirtual || m.IsAbstract || m.IsOverride)) return [m];
        _overriders ??= InterruptContract.Overriders(_compilation);
        var declared = InterruptContract.Slot(m);
        return _overriders.TryGetValue(declared, out var all) ? all.Prepend(declared) : [declared];
    }

    private bool? _hasSlots;

    /// <summary>Whether the program declares an owned slot (docs/handoff.md): without one no borrow ends early, and rule C is not asked.</summary>
    public bool HasSlots => _hasSlots ??= _compilation.SyntaxTrees.Any(tree =>
        tree.GetRoot().DescendantNodes().OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables)
            .Any(v => MemberMarkers.IsSlot(Model(tree).GetDeclaredSymbol(v) as IFieldSymbol)));

    private readonly Dictionary<IMethodSymbol, bool> _empties = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, bool> _yields = new(SymbolEqualityComparer.Default);

    private IMethodSymbol Definition(IMethodSymbol m)
        => (IMethodSymbol)(m.MethodKind == MethodKind.ReducedExtension && m.ReducedFrom is { } from ? from : Extended(m) ?? m).OriginalDefinition;

    /// <summary>Whether a call may empty a slot (docs/handoff.md, C). Code with no body here is trusted not to reach into one.</summary>
    public bool Empties(IMethodSymbol method)
        => _empties.TryGetValue(Definition(method), out var hit) ? hit
            : _empties[Definition(method)] = Empties(method, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));

    // The chain set breaks call cycles, as for Escapes: a cycle that empties nothing empties nothing.
    private bool Empties(IMethodSymbol m, HashSet<IMethodSymbol> chain)
    {
        m = Definition(m);
        if (_empties.TryGetValue(m, out var hit)) return hit;
        if (MemberMarkers.IsTake(m) || Opaque(m)) return true;
        if (!chain.Add(m)) return false;
        bool empties(IMethodSymbol callee) => Empties(callee, chain);
        foreach (var target in Targets(m))
        {
            bool inherited = false;
            foreach (var syntax in InterruptContract.Bodies(target, _compilation, chained => inherited |= empties(chained)))
                if (SlotBorrows.BodyEmpties(syntax, Model(syntax.SyntaxTree), empties)) return true;
            if (inherited) return true;
        }
        return false;
    }

    public bool Yields(IMethodSymbol method) => Yields(method, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default));

    private int _cuts;

    // A no found beneath a cut cycle may be the cut speaking, so it is kept only when none was cut (a 3x slower transpile without).
    private bool Yields(IMethodSymbol m, HashSet<IMethodSymbol> chain)
    {
        m = Definition(m);
        if (_yields.TryGetValue(m, out var hit)) return hit;
        if (Opaque(m)) return true;
        if (!chain.Add(m))
        {
            _cuts++;
            return false;
        }
        int cuts = _cuts;
        bool yields = Targets(m).Any(target => target.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).Any(body =>
            SlotBorrows.BodyYields(target, body, Model(body.SyntaxTree), callee => Yields(callee, chain), OwnsReturn)));
        chain.Remove(m);
        if (yields || chain.Count == 0 || cuts == _cuts) _yields[m] = yields;
        return yields;
    }

    // The syntax an inference reads: a method or local function's block body or
    // arrow expression (never accessors - a property that allocates should say
    // so at its declaration).
    private static (SyntaxNode? Body, ExpressionSyntax? Arrow) ProducerBody(IMethodSymbol m)
    {
        foreach (var r in m.DeclaringSyntaxReferences)
            switch (r.GetSyntax())
            {
                case MethodDeclarationSyntax d: return (d.Body, d.ExpressionBody?.Expression);
                case LocalFunctionStatementSyntax lf: return (lf.Body, lf.ExpressionBody?.Expression);
            }
        return (null, null);
    }

    // The body a callee analysis reads plus its parameter declarations: a method,
    // a constructor, or a property/indexer accessor - a property read/write desugars to a getter
    // or setter call, analyzed like any other method. An accessor with no source
    // body resolves to null: an auto-property's, which BodyEscapes reads as its
    // backing field, or a native stub, which escapes like any unseen callee.
    internal static (SyntaxNode Body, IReadOnlyList<ParameterSyntax> Params)? CalleeBody(IMethodSymbol m)
    {
        foreach (var r in m.DeclaringSyntaxReferences)
            switch (r.GetSyntax())
            {
                case MethodDeclarationSyntax d when (d.Body ?? (SyntaxNode?)d.ExpressionBody) is { } b:
                    return (b, d.ParameterList.Parameters);
                case ConstructorDeclarationSyntax c when (c.Body ?? (SyntaxNode?)c.ExpressionBody) is { } b:
                    return (b, c.ParameterList.Parameters);
                case AccessorDeclarationSyntax a when (a.Body ?? (SyntaxNode?)a.ExpressionBody) is { } b:
                    return (b, s_noParams);
                case PropertyDeclarationSyntax { ExpressionBody: { } e }:
                    return (e, s_noParams);
                case IndexerDeclarationSyntax { ExpressionBody: { } e }:
                    return (e, s_noParams);
                case ArrowExpressionClauseSyntax arrow:
                    return (arrow, s_noParams);
            }
        return null;
    }
    private static readonly IReadOnlyList<ParameterSyntax> s_noParams = System.Array.Empty<ParameterSyntax>();

    private sealed class EscapeKeyComparer : IEqualityComparer<(IMethodSymbol Method, int Position, bool Held)>
    {
        public bool Equals((IMethodSymbol Method, int Position, bool Held) a, (IMethodSymbol Method, int Position, bool Held) b)
            => a.Position == b.Position && a.Held == b.Held && SymbolEqualityComparer.Default.Equals(a.Method, b.Method);
        public int GetHashCode((IMethodSymbol Method, int Position, bool Held) k)
            => SymbolEqualityComparer.Default.GetHashCode(k.Method) * 397 ^ k.Position ^ (k.Held ? 1 << 30 : 0);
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
