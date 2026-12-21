using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// The collector's interrupt fence (docs/gc.md). A collection runs with
/// interrupts ENABLED: a minuteOS interrupt does the least work that hands
/// off to a task, and masking interrupts for a mark phase of indeterminate
/// length would trade that away. What keeps the marker sound instead is that
/// nothing running in interrupt context can move a collected pointer under it
/// - a handler that copies a pointer from a slot the marker has not reached
/// into one it has already passed hides a live object, which the sweep then
/// frees.
///
/// So, program-wide: in code reachable from a [Handler] (every vector but
/// reset, which is the program's own entry), no store to a collected-pointer
/// slot and no collected allocation. Reads are free - marking writes header
/// bits only, never object fields. Soundness over precision: a call the walk
/// cannot follow (a delegate or function pointer, interface dispatch) is
/// rejected in that code, virtual calls fan out to every override, and
/// lambdas and local functions count as part of the body that holds them.
/// </summary>
static class InterruptContract
{
    // Slot 1 is the reset vector: thread mode, the root of the whole program.
    private const int ResetSlot = 1;

    private sealed record Reach(IMethodSymbol Method, Reach? Via);

    public static void Validate(CSharpCompilation compilation)
    {
        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var work = new Queue<Reach>();
        Dictionary<IMethodSymbol, List<IMethodSymbol>>? overriders = null;

        void Enqueue(IMethodSymbol m, Reach? via)
        {
            m = (m.ReducedFrom ?? m).OriginalDefinition;
            if (seen.Add(m)) work.Enqueue(new Reach(m, via));
        }

        // A statically bound callee joins the walk; dynamic dispatch within
        // the program fans out to every override; anything else that could
        // run arbitrary code stops the proof.
        void Edge(IMethodSymbol m, SyntaxNode at, Reach from)
        {
            if (m.MethodKind is MethodKind.DelegateInvoke or MethodKind.FunctionPointerSignature
                || m.ContainingType?.TypeKind == TypeKind.Interface)
                throw Unfollowable(at, from);
            Enqueue(m, from);
            if (m.IsVirtual || m.IsAbstract || m.IsOverride)
            {
                overriders ??= Overriders(compilation);
                if (overriders.TryGetValue(Slot(m), out var all))
                    foreach (var o in all) Enqueue(o, from);
            }
        }

        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var md in tree.GetCompilationUnitRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
                if (IsInterrupt(md, model) && model.GetDeclaredSymbol(md) is IMethodSymbol root)
                    Enqueue(root, null);
        }

        while (work.Count > 0)
        {
            var reach = work.Dequeue();
            var m = reach.Method;
            // a native stub is a leaf: native code is the trust boundary, and
            // fence 3 keeps collected types off it
            if (MemberMarkers.CppName(m) != null || MemberMarkers.CppName(m.ContainingType) != null) continue;
            foreach (var body in Bodies(m, compilation, r => Enqueue(r, reach)))
                Scan(body, compilation.GetSemanticModel(body.SyntaxTree), reach, Edge);
        }
    }

    private static void Scan(SyntaxNode body, SemanticModel model, Reach reach, Action<IMethodSymbol, SyntaxNode, Reach> edge)
    {
        foreach (var n in body.DescendantNodesAndSelf())
        {
            switch (n)
            {
                case AssignmentExpressionSyntax asg
                    when MemberMarkers.IsCollectedPointer(model.GetTypeInfo(asg.Left).Type)
                        && model.GetSymbolInfo(asg.Left).Symbol is not
                            (ILocalSymbol { RefKind: RefKind.None } or IParameterSymbol { RefKind: RefKind.None }):
                    throw new TranspileException(
                        $"store to collected pointer `{asg.Left}` at {asg.GetLocation().GetLineSpan()} runs in interrupt "
                        + $"context ({Chain(reach)}) - interrupts stay enabled during a collection, and a handler that "
                        + "moves a collected pointer while the collector is marking can hide a live object from it. "
                        + "Interrupt code may read collected objects but never store their pointers: signal a task "
                        + "and store there (docs/gc.md, the interrupt fence)");
                case BaseObjectCreationExpressionSyntax oc when MemberMarkers.IsCollected(model.GetTypeInfo(oc).Type):
                    throw new TranspileException(
                        $"`new {model.GetTypeInfo(oc).Type!.Name}` at {oc.GetLocation().GetLineSpan()} is reachable from "
                        + $"interrupt context ({Chain(reach)}) - the collected arena is not interrupt-safe and the "
                        + "allocation may suspend; signal a task and allocate there (docs/gc.md, the interrupt fence)");
            }
            if (n is not ExpressionSyntax e) continue;
            // an indirect call, recognized by what is being invoked (a function
            // pointer call carries no method symbol to recognize it by)
            if (e is InvocationExpressionSyntax call
                && model.GetTypeInfo(call.Expression).Type is { TypeKind: TypeKind.Delegate or TypeKind.FunctionPointer })
                throw Unfollowable(call, reach);
            switch (model.GetSymbolInfo(e).Symbol)
            {
                case IMethodSymbol m: edge(m, e, reach); break;
                case IPropertySymbol p:
                    if (p.GetMethod != null) edge(p.GetMethod, e, reach);
                    if (p.SetMethod != null) edge(p.SetMethod, e, reach);
                    break;
                case null when e is InvocationExpressionSyntax:
                    throw new TranspileException(
                        $"call `{e}` at {e.GetLocation().GetLineSpan()} runs in interrupt context ({Chain(reach)}) and "
                        + "does not resolve - the interrupt fence must see every callee (docs/gc.md)");
            }
            if (model.GetConversion(e) is { IsUserDefined: true, MethodSymbol: { } conv })
                edge(conv, e, reach);
        }
    }

    private static TranspileException Unfollowable(SyntaxNode at, Reach from)
        => new($"call `{at}` at {at.GetLocation().GetLineSpan()} runs in interrupt context ({Chain(from)}) and "
            + "cannot be followed (a delegate, a function pointer or interface dispatch) - the interrupt "
            + "fence must see every callee to prove no collected pointer is stored there (docs/gc.md)");

    // The syntax a method runs: its own declaration, and for a constructor the
    // instance initializers of its type plus the base constructor it chains to.
    internal static IEnumerable<SyntaxNode> Bodies(IMethodSymbol m, CSharpCompilation compilation, Action<IMethodSymbol> also)
    {
        foreach (var r in m.DeclaringSyntaxReferences)
            yield return r.GetSyntax();
        if (m.MethodKind != MethodKind.Constructor) yield break;

        foreach (var r in m.ContainingType.DeclaringSyntaxReferences)
            if (r.GetSyntax() is TypeDeclarationSyntax td)
                foreach (var member in td.Members)
                    switch (member)
                    {
                        case FieldDeclarationSyntax f when !f.Modifiers.Any(SyntaxKind.StaticKeyword) && !f.Modifiers.Any(SyntaxKind.ConstKeyword):
                            foreach (var v in f.Declaration.Variables)
                                if (v.Initializer != null) yield return v.Initializer;
                            break;
                        case PropertyDeclarationSyntax { Initializer: { } init } p when !p.Modifiers.Any(SyntaxKind.StaticKeyword):
                            yield return init;
                            break;
                    }
        bool chains = m.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ConstructorDeclarationSyntax { Initializer: not null });
        if (!chains && m.ContainingType.BaseType is { SpecialType: not SpecialType.System_Object } b)
        {
            // C# takes the one with no parameters where there is one
            var bare = b.InstanceConstructors.Where(c => c.Parameters.IsEmpty).ToList();
            foreach (var implied in bare.Count > 0 ? bare : b.InstanceConstructors.Where(TakesNothing))
                also(implied);
        }
    }

    internal static bool TakesNothing(IMethodSymbol built) => built.Parameters.All(p => p.IsOptional || p.IsParams);

    internal static bool IsInterrupt(MethodDeclarationSyntax md, SemanticModel model)
        => HandlerSlot(md, model) is { } slot && slot != ResetSlot;

    private static int? HandlerSlot(MethodDeclarationSyntax md, SemanticModel model)
    {
        foreach (var list in md.AttributeLists)
            foreach (var attr in list.Attributes)
                if (model.GetTypeInfo(attr).Type?.ToDisplayString() == "MinuteOS.Attributes.HandlerAttribute")
                    // an unreadable slot is still a handler: -1 is never reset
                    return attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression is { } a
                        && model.GetConstantValue(a).Value is int slot ? slot : -1;
        return null;
    }

    // The virtual slot a method occupies: the declaration at the top of its override chain.
    internal static IMethodSymbol Slot(IMethodSymbol m)
    {
        m = m.OriginalDefinition;
        while (m.OverriddenMethod is { } up) m = up.OriginalDefinition;
        return m;
    }

    internal static Dictionary<IMethodSymbol, List<IMethodSymbol>> Overriders(CSharpCompilation compilation)
    {
        var map = new Dictionary<IMethodSymbol, List<IMethodSymbol>>(SymbolEqualityComparer.Default);
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetCompilationUnitRoot().DescendantNodes())
            {
                var syms = node switch
                {
                    MethodDeclarationSyntax md => new[] { model.GetDeclaredSymbol(md) as IMethodSymbol },
                    PropertyDeclarationSyntax pd when model.GetDeclaredSymbol(pd) is IPropertySymbol p => new[] { p.GetMethod, p.SetMethod },
                    IndexerDeclarationSyntax id when model.GetDeclaredSymbol(id) is IPropertySymbol p => new[] { p.GetMethod, p.SetMethod },
                    _ => Array.Empty<IMethodSymbol?>(),
                };
                foreach (var s in syms)
                    if (s is { IsOverride: true })
                    {
                        var slot = Slot(s);
                        if (!map.TryGetValue(slot, out var list)) map[slot] = list = new();
                        list.Add(s);
                    }
            }
        }
        return map;
    }

    // "[Handler] `Platform.Tick` -> `Queue.Push`": the path that puts the code in interrupt context.
    private static string Chain(Reach r)
    {
        var names = new List<string>();
        for (Reach? x = r; x != null; x = x.Via)
            names.Add($"`{x.Method.ContainingType?.Name}.{x.Method.Name}`");
        names.Reverse();
        return "[Handler] " + string.Join(" -> ", names);
    }
}
