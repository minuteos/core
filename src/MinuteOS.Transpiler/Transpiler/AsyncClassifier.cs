using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// FRONT-END facts about async methods and awaitables: is a method async at
/// all, and what ABI class does an awaited callee present (suspend intrinsic /
/// async_once / transpiled). The async SHAPE is no longer decided here - it
/// falls out of the per-body IR in the back end, with AsyncRealization as the
/// syntactic oracle for cross-body ABI questions. The one authoring-level
/// async decision, [Worker], is read by MemberMarkers.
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

    public static string SuspendKind(InvocationExpressionSyntax inv, SemanticModel model, TranspilerOptions options)
    {
        var m = (IMethodSymbol)model.GetSymbolInfo(inv).Symbol!;
        return options.TypeMap.SuspendIntrinsics[$"{m.ContainingType.ToDisplayString()}.{m.Name}"];
    }
}
