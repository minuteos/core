using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// FRONT-END facts about async methods and awaitables: is a method async at
/// all, and what ABI class does an awaited callee present (suspend intrinsic /
/// async_once / transpiled). The async SHAPE is never decided here - it is
/// derived from the per-body IR, cross-body questions included
/// (MiddleEnd.ShapeOf / SuspendsFrameless). The one authoring-level async
/// decision, [Worker], is read by MemberMarkers.
/// </summary>
static class AsyncClassifier
{
    /// <summary>A method the transpiler treats as async: marked async, or returning Task.</summary>
    public static bool IsAsync(MethodDeclarationSyntax method, SemanticModel model)
        => method.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword)) || ReturnsTask(method, model);

    public static bool ReturnsTask(MethodDeclarationSyntax method, SemanticModel model)
        => model.GetTypeInfo(method.ReturnType).Type is { Name: "Task" or "ValueTask" } t
        && t.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks";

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

    /// <summary>True if the method itself is a registered suspend intrinsic - a native
    /// primitive recognized at await sites, never transpiled (its body is a stub).</summary>
    public static bool IsIntrinsicDefinition(MethodDeclarationSyntax method, SemanticModel model, TranspilerOptions options)
        => model.GetDeclaredSymbol(method) is IMethodSymbol m
        && options.TypeMap.SuspendIntrinsics.ContainsKey($"{m.ContainingType.ToDisplayString()}.{m.Name}");

    /// <summary>Zero is how a Timeout says "none" (docs/abi-review.md), so a factory given a constant zero has written Infinite by another name.</summary>
    public static void ValidateTimeouts(SemanticModel model, SyntaxNode root)
    {
        foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            if (inv.ArgumentList.Arguments is [var ticks] && model.GetConstantValue(ticks.Expression) is { HasValue: true, Value: 0 or 0u or (byte)0 or (ushort)0 or '\0' }
                && model.GetSymbolInfo(inv).Symbol is IMethodSymbol { Name: "Ticks" or "Ms" or "Sec", ContainingType: var on }
                && on.ToDisplayString() == "MinuteOS.Timeout")
                throw new TranspileException(
                    $"`{inv}` at {inv.GetLocation().GetLineSpan()} is no timeout: zero encodes `Timeout.Infinite` - "
                    + "write `Timeout.Infinite`, or leave the timeout out (docs/abi-review.md)");
    }

    public static string SuspendKind(InvocationExpressionSyntax inv, SemanticModel model, TranspilerOptions options)
    {
        var m = (IMethodSymbol)model.GetSymbolInfo(inv).Symbol!;
        return options.TypeMap.SuspendIntrinsics[$"{m.ContainingType.ToDisplayString()}.{m.Name}"];
    }

    public static bool TryGetSuspendIntrinsic(InvocationExpressionSyntax inv, SemanticModel model,
        TranspilerOptions options, out string kind)
    {
        kind = "";
        if (model.GetSymbolInfo(inv).Symbol is not IMethodSymbol m) return false;
        return options.TypeMap.SuspendIntrinsics.TryGetValue($"{m.ContainingType.ToDisplayString()}.{m.Name}", out kind!);
    }

    // A suspend intrinsic's TypeMap kind ("DelayMilliseconds") names the
    // scheduler result kind (Delay/Sleep) and the constexpr Timeout factory
    // that raw-encodes its argument AT THE AWAIT SITE - unit conversions fold
    // at compile time and the scheduler decodes exactly one time format.
    public static (string Result, string? Factory) SuspendLowering(string kind) => kind switch
    {
        "DelayTimeout" => ("Delay", null),                 // the argument IS a Timeout
        "SleepTimeout" => ("Sleep", null),
        "DelayUntil" => ("Delay", "Absolute"),
        "SleepUntil" => ("Sleep", "Absolute"),
        "DelayTicks" => ("Delay", "Ticks"),
        "SleepTicks" => ("Sleep", "Ticks"),
        "DelaySeconds" => ("Delay", "Seconds"),
        "SleepSeconds" => ("Sleep", "Seconds"),
        "DelayMilliseconds" => ("Delay", "Milliseconds"),
        "SleepMilliseconds" => ("Sleep", "Milliseconds"),
        _ => throw new TranspileException($"unknown suspend intrinsic kind '{kind}'"),
    };

    // A callee is "transpiled" if it is an async method defined in the source we are
    // transpiling; anything imported from a reference assembly (native C++) is not.
    public static bool IsTranspiledCallee(InvocationExpressionSyntax inv, SemanticModel model)
    {
        if (model.GetSymbolInfo(inv).Symbol is not IMethodSymbol m)
            throw new TranspileException(
                $"Could not resolve awaited callee '{inv.Expression}' at {inv.GetLocation().GetLineSpan()}");
        // Any Task-returning method defined in this compilation presents the
        // transpiled AsyncFrame& ABI - including bare-Task forwarders without
        // the async keyword (IsAsync is false for those). Native stubs
        // ([CppName] members/types) keep the native AsyncFrame** ABI.
        if (m.DeclaringSyntaxReferences.Length == 0) return false;
        if (MemberMarkers.CppName(m) != null || MemberMarkers.CppName(m.ContainingType) != null) return false;
        if (m.IsAsync) return true;
        return m.DeclaringSyntaxReferences[0].GetSyntax() is MethodDeclarationSyntax decl
            && IsAsync(decl, model.Compilation.GetSemanticModel(decl.SyntaxTree));
    }

    // The ABI class of a bare-Task forward: a middle-end fact - the walk
    // validates it when it closes the state (a native child or an unsupported
    // return is a hole in the program, failed loud at the source; must agree
    // with the oracle's AllForwardsFrameless). The spelling of each class is
    // the back end's (ForwardReturnParts).
    public static (ForwardKind Kind, InvocationExpressionSyntax? Inv) ClassifyForward(
        ExpressionSyntax expr, SemanticModel model, TranspilerOptions options)
    {
        if (expr is InvocationExpressionSyntax inv && model.GetSymbolInfo(inv).Symbol is IMethodSymbol m)
        {
            if (IsSuspendIntrinsic(inv, model, options))
                return (ForwardKind.Intrinsic, inv);
            if (m is { Name: "FromResult", ContainingType.Name: "Task" or "ValueTask" })
                return (ForwardKind.FromResult, inv);
            // An async_once intrinsic is a frameless call - nothing to link.
            if (IsAsyncOnce(m))
                return (ForwardKind.AsyncOnce, inv);
            // A native async child - a metadata method or a [CppName] stub - has
            // no transpiled linkage to pass through: v2 has no native async ABI.
            if (m.ReturnType.Name is "Task" or "ValueTask"
                && (m.DeclaringSyntaxReferences.Length == 0
                    || MemberMarkers.CppName(m) != null || MemberMarkers.CppName(m.ContainingType) != null))
                throw new TranspileException(
                    $"forwarding to a native method '{inv.Expression}' at {inv.GetLocation().GetLineSpan()} is not supported - "
                    + "v2 has no native async ABI; a bare Task-returning method must forward to transpiled source, "
                    + "a suspend intrinsic, or an [AsyncOnce] wait");
            // A transpiled async child: our call linkage passes straight through,
            // so the child completes directly into the original caller.
            if (m.DeclaringSyntaxReferences.Length > 0 && (m.IsAsync || m.ReturnType.Name is "Task" or "ValueTask"))
                return (ForwardKind.Transpiled, inv);
        }
        if (model.GetSymbolInfo(expr).Symbol is { Name: "CompletedTask" })
            return (ForwardKind.CompletedTask, null);

        throw new TranspileException(
            $"unsupported Task return at {expr.GetLocation().GetLineSpan()} - a bare Task-returning "
            + "method must forward to an async method, a suspend intrinsic, or Task.FromResult/CompletedTask");
    }
}

/// <summary>The ABI class of a bare-Task forward (AsyncClassifier.ClassifyForward).</summary>
enum ForwardKind { Intrinsic, FromResult, AsyncOnce, Transpiled, CompletedTask }
