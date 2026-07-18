using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// How the C++ back end realizes an async body's continuation structure.
/// A method needs no frame (no pool allocation) when no state must survive a
/// suspension - either it never suspends, or its only suspension is a tail suspend
/// (nothing runs after it, so the caller's next2 continuation just completes).
/// </summary>
enum AsyncShape
{
    /// <summary>Needs a frame: a suspension with a real continuation.</summary>
    Framed,
    /// <summary>No suspension at all - runs synchronously and returns Complete inline.</summary>
    NoSuspend,
    /// <summary>A sole suspend-intrinsic await with an empty continuation - returns the wait directly.</summary>
    TailSuspend,
    /// <summary>Not marked async but returns a Task - forwards the returned task (frameless).</summary>
    Forward,
}

/// <summary>
/// The syntactic realization oracle - BACK-END code. The realization of a body
/// being emitted falls out of its built IR (CppImplementationGenerator.
/// DeriveRealization); this oracle predicts the same answer from syntax alone,
/// which is what cross-body questions need: the header declares a callee's
/// frame friendship, and an awaiter must know whether its callee self-registers
/// (SuspendsFrameless), before/without building that callee's IR. The emitter
/// asserts both answers agree - the realization IS the ABI, so a disagreement
/// is an internal inconsistency, failed loud.
/// </summary>
static class AsyncRealization
{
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

        // A single suspend-intrinsic await with an empty continuation needs no
        // frame. The empty-continuation spellings: a void `await Delay(...);` as
        // the last statement (possibly under trailing bare blocks - scope, not
        // flow), a `return await Delay(...);` tail (the resume completes with 0),
        // and an arrow body `=> await Delay(...)`.
        if (awaits.Count == 1 && SoleTailAwait(method) is InvocationExpressionSyntax inv
            && AsyncClassifier.IsSuspendIntrinsic(inv, model, options))
            return AsyncShape.TailSuspend;

        return AsyncShape.Framed;
    }

    // The invocation of the single await that forms the method's tail (last
    // statement or arrow body), or null if the await has a continuation.
    private static InvocationExpressionSyntax? SoleTailAwait(MethodDeclarationSyntax method)
    {
        ExpressionSyntax? tail = method.ExpressionBody?.Expression;
        if (tail == null && method.Body != null)
        {
            StatementSyntax? last = method.Body.Statements.LastOrDefault();
            while (last is BlockSyntax b) last = b.Statements.LastOrDefault();
            tail = last switch
            {
                ExpressionStatementSyntax es => es.Expression,
                ReturnStatementSyntax r => r.Expression,
                _ => null,
            };
        }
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
                if (AsyncClassifier.IsSuspendIntrinsic(inv, model, options)) continue;
                if (m is { Name: "FromResult", ContainingType.Name: "Task" or "ValueTask" }) continue;
                if (AsyncClassifier.IsAsyncOnce(m)) continue;            // AsyncFrame& native: caller passthrough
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

    // A transpiled child that suspends without a frame of its own (a TailSuspend
    // `=> await Delay(...)`, or a bare-Task forward to a suspend intrinsic) does NOT
    // call _drSuspend itself - so the framed awaiter must register the leaf, exactly
    // as for an async_once. A Framed child allocates its own frame and self-registers,
    // so it returns false. Follows forward chains.
    public static bool SuspendsFrameless(IMethodSymbol? m, SemanticModel model, TranspilerOptions options, int depth = 0)
    {
        if (m == null || depth > 4 || m.DeclaringSyntaxReferences.Length == 0) return false;
        if (MemberMarkers.CppName(m) != null || AsyncClassifier.IsAsyncOnce(m)) return false;
        if (m.DeclaringSyntaxReferences[0].GetSyntax() is not MethodDeclarationSyntax decl) return false;
        var dm = model.Compilation.GetSemanticModel(decl.SyntaxTree);
        switch (Classify(decl, dm, options))
        {
            case AsyncShape.TailSuspend:
                return true;
            case AsyncShape.Forward:
                foreach (var e in ForwardedExpressions(decl))
                    if (e is InvocationExpressionSyntax inv
                        && (AsyncClassifier.IsSuspendIntrinsic(inv, dm, options)
                            || SuspendsFrameless(dm.GetSymbolInfo(inv).Symbol as IMethodSymbol, dm, options, depth + 1)))
                        return true;
                return false;
            default:
                return false;   // Framed self-registers; NoSuspend never suspends
        }
    }
}
