using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// How much machinery a transpiled async method needs.
/// A method needs no frame (no pool allocation) when no state must survive a
/// suspension - either it never suspends, or its only suspension is a tail suspend
/// (nothing runs after it, so the caller's next2 continuation just completes).
/// </summary>
enum AsyncShape
{
    /// <summary>Needs a frame: state crosses a suspension, or multiple/non-tail awaits.</summary>
    Framed,
    /// <summary>No await at all - runs synchronously and returns Complete inline.</summary>
    NoSuspend,
    /// <summary>A single suspend-intrinsic await in tail position - returns the wait directly.</summary>
    TailSuspend,
    /// <summary>Not marked async but returns a Task - forwards the returned task (frameless).</summary>
    Forward,
}

static class AsyncClassifier
{
    /// <summary>A method the transpiler treats as async: marked async, or returning Task.</summary>
    public static bool IsAsync(MethodDeclarationSyntax method, SemanticModel model)
        => method.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword)) || ReturnsTask(method, model);

    public static bool ReturnsTask(MethodDeclarationSyntax method, SemanticModel model)
        => model.GetTypeInfo(method.ReturnType).Type is { Name: "Task" or "ValueTask" } t
        && t.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks";

    public static AsyncShape Classify(MethodDeclarationSyntax method, SemanticModel model, TranspilerOptions options)
    {
        // Awaits inside a nested lambda or local function belong to that body, not
        // to this method, so the walk must not descend into them.
        var awaits = method.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
            .OfType<AwaitExpressionSyntax>().ToList();
        if (awaits.Count == 0)
        {
            // Marked async with no await runs synchronously.
            if (method.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword)))
                return AsyncShape.NoSuspend;
            // A bare Task-returning method forwards. If every returned task is
            // frameless-forwardable (a transpiled child, an intrinsic, or a completed-task
            // factory) it forwards frameless; forwarding to a native child needs a frame.
            return AllForwardsFrameless(method, model, options) ? AsyncShape.Forward : AsyncShape.Framed;
        }

        // A single suspend-intrinsic await in tail position needs nothing after it,
        // so no frame is required. Two spellings reach here: a void
        // `await Delay(...);` as the last statement, and an arrow body
        // `=> await Delay(...)`.
        if (awaits.Count == 1 && SoleTailAwait(method) is InvocationExpressionSyntax inv
            && IsSuspendIntrinsic(inv, model, options))
            return AsyncShape.TailSuspend;

        return AsyncShape.Framed;
    }

    // The invocation of the single await that forms the method's tail (last
    // statement or arrow body), or null if the await is not in tail position.
    private static InvocationExpressionSyntax? SoleTailAwait(MethodDeclarationSyntax method)
    {
        ExpressionSyntax? tail = method.ExpressionBody?.Expression
            ?? (method.Body is { Statements: [.., ExpressionStatementSyntax last] } ? last.Expression : null);
        return tail is AwaitExpressionSyntax { Expression: InvocationExpressionSyntax inv } ? inv : null;
    }

    // Every returned task in a bare Task-returning method can be forwarded without a
    // frame (a native async child can't - it needs a callee slot, hence a frame).
    private static bool AllForwardsFrameless(MethodDeclarationSyntax method, SemanticModel model, TranspilerOptions options)
    {
        foreach (var expr in ForwardedExpressions(method))
        {
            if (expr is InvocationExpressionSyntax inv && model.GetSymbolInfo(inv).Symbol is IMethodSymbol m)
            {
                if (IsSuspendIntrinsic(inv, model, options)) continue;
                if (m is { Name: "FromResult", ContainingType.Name: "Task" or "ValueTask" }) continue;
                if (IsAsyncOnce(m)) continue;                            // AsyncFrame& native: caller passthrough
                // A [CppName] stub is a native entity even though it has C# syntax;
                // only a genuinely transpiled child forwards without a frame. This
                // must agree with IsTranspiledCallee in the emitter.
                if (MemberMarkers.CppName(m) == null && MemberMarkers.CppName(m.ContainingType) == null
                    && m.DeclaringSyntaxReferences.Length > 0) continue;   // transpiled child
                return false;                                            // full-frame native child
            }
            // Task.CompletedTask and anything unrecognized stay on the frameless path
            // (the forward emitter fails loud on truly unsupported returns).
        }
        return true;
    }

    private static IEnumerable<ExpressionSyntax> ForwardedExpressions(MethodDeclarationSyntax method)
    {
        if (method.ExpressionBody != null)
            yield return method.ExpressionBody.Expression;
        if (method.Body != null)
            foreach (var r in method.Body.DescendantNodes().OfType<ReturnStatementSyntax>())
                if (r.Expression != null)
                    yield return r.Expression;
    }

    public static bool IsSuspendIntrinsic(InvocationExpressionSyntax inv, SemanticModel model, TranspilerOptions options)
        => model.GetSymbolInfo(inv).Symbol is IMethodSymbol m
        && options.TypeMap.SuspendIntrinsics.ContainsKey($"{m.ContainingType.ToDisplayString()}.{m.Name}");

    /// <summary>A native async_once function (AsyncFrame& ABI - called with the
    /// awaiter's frame, never re-called), marked by the reference generator.</summary>
    public static bool IsAsyncOnce(IMethodSymbol? m)
        => m != null
        && m.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.AsyncOnceAttribute");

    public static bool IsAsyncOnceCallee(InvocationExpressionSyntax inv, SemanticModel model)
        => IsAsyncOnceMethod(model.GetSymbolInfo(inv).Symbol as IMethodSymbol, model, depth: 0);

    // A frameless forwarder inherits its ultimate callee's ABI: awaiting a
    // forward whose target is an async_once fills OUR frame with the wait, so
    // the awaiter must register the leaf resume (_drSuspend) - exactly as if
    // it awaited the async_once directly. Follows arrow-forward chains.
    private static bool IsAsyncOnceMethod(IMethodSymbol? m, SemanticModel model, int depth)
    {
        if (m == null || depth > 4) return false;
        if (IsAsyncOnce(m)) return true;
        if (m.IsAsync || m.DeclaringSyntaxReferences.Length == 0) return false;
        if (m.DeclaringSyntaxReferences[0].GetSyntax() is not MethodDeclarationSyntax decl
            || decl.ExpressionBody?.Expression is not InvocationExpressionSyntax fwd)
            return false;
        var fwdModel = model.Compilation.GetSemanticModel(decl.SyntaxTree);
        if (!IsAsync(decl, fwdModel)) return false;
        return IsAsyncOnceMethod(fwdModel.GetSymbolInfo(fwd).Symbol as IMethodSymbol, fwdModel, depth + 1);
    }

    // A transpiled child that suspends without a frame of its own (a TailSuspend
    // `=> await Delay(...)`, or a bare-Task forward to a suspend intrinsic) does NOT
    // call _drSuspend itself - so the framed awaiter must register the leaf, exactly
    // as for an async_once. A Framed child allocates its own frame and self-registers,
    // so it returns false. Follows forward chains.
    public static bool SuspendsFrameless(IMethodSymbol? m, SemanticModel model, TranspilerOptions options, int depth = 0)
    {
        if (m == null || depth > 4 || m.DeclaringSyntaxReferences.Length == 0) return false;
        if (MemberMarkers.CppName(m) != null || IsAsyncOnce(m)) return false;
        if (m.DeclaringSyntaxReferences[0].GetSyntax() is not MethodDeclarationSyntax decl) return false;
        var dm = model.Compilation.GetSemanticModel(decl.SyntaxTree);
        switch (Classify(decl, dm, options))
        {
            case AsyncShape.TailSuspend:
                return true;
            case AsyncShape.Forward:
                foreach (var e in ForwardedExpressions(decl))
                    if (e is InvocationExpressionSyntax inv
                        && (IsSuspendIntrinsic(inv, dm, options)
                            || SuspendsFrameless(dm.GetSymbolInfo(inv).Symbol as IMethodSymbol, dm, options, depth + 1)))
                        return true;
                return false;
            default:
                return false;   // Framed self-registers; NoSuspend never suspends
        }
    }

    /// <summary>True if the method itself is a registered suspend intrinsic - a native
    /// primitive recognized at await sites, never transpiled (its body is a stub).</summary>
    public static bool IsIntrinsicDefinition(MethodDeclarationSyntax method, SemanticModel model, TranspilerOptions options)
        => model.GetDeclaredSymbol(method) is IMethodSymbol m
        && options.TypeMap.SuspendIntrinsics.ContainsKey($"{m.ContainingType.ToDisplayString()}.{m.Name}");

    public static string SuspendKind(InvocationExpressionSyntax inv, SemanticModel model, TranspilerOptions options)
    {
        var m = (IMethodSymbol)model.GetSymbolInfo(inv).Symbol!;
        return options.TypeMap.SuspendIntrinsics[$"{m.ContainingType.ToDisplayString()}.{m.Name}"];
    }
}
