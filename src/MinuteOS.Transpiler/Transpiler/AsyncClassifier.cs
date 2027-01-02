using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// FRONT-END facts about async methods and awaitables: is a method async at
/// all, and what ABI class does an awaited callee present (suspend intrinsic /
/// async_once / transpiled). The async SHAPE is never decided here - it is
/// derived from the per-body IR (MiddleEnd.ShapeOf). The one authoring-level async
/// decision, [Worker], is read by MemberMarkers.
/// </summary>
static class AsyncClassifier
{
    /// <summary>A method the transpiler treats as async: marked async, or returning Task.</summary>
    public static bool IsAsync(MethodDeclarationSyntax method, SemanticModel model)
        => method.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword)) || ReturnsTask(method, model);

    public static bool ReturnsTask(MethodDeclarationSyntax method, SemanticModel model)
        => IsTask(model.GetTypeInfo(method.ReturnType).Type);

    /// <summary>`Task.FromResult`: a task that is complete, with the value given.</summary>
    public static bool IsFromResult(ISymbol? called) => called is IMethodSymbol { Name: "FromResult", ContainingType.Name: "Task" or "ValueTask" };

    public static bool IsTask(ITypeSymbol? type)
        => type is { Name: "Task" or "ValueTask" } && type.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks";

    public static bool IsSuspendIntrinsic(InvocationExpressionSyntax inv, SemanticModel model, TranspilerOptions options)
        => model.GetSymbolInfo(inv).Symbol is IMethodSymbol m
        && options.TypeMap.SuspendIntrinsics.ContainsKey($"{m.ContainingType.ToDisplayString()}.{m.Name}");

    /// <summary>A native async_once function (AsyncFrame& ABI - called with the
    /// awaiter's frame, never re-called), marked by the reference generator.</summary>
    public static bool IsAsyncOnce(IMethodSymbol? m)
        => m != null
        && m.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.AsyncOnceAttribute");

    /// <summary>True if the method itself is a registered suspend intrinsic - a native
    /// primitive recognized at await sites, never transpiled (its body is a stub).</summary>
    public static bool IsIntrinsicDefinition(MethodDeclarationSyntax method, SemanticModel model, TranspilerOptions options)
        => model.GetDeclaredSymbol(method) is IMethodSymbol m
        && options.TypeMap.SuspendIntrinsics.ContainsKey($"{m.ContainingType.ToDisplayString()}.{m.Name}");

    /// <summary>A task is no object: the call is the activation, and only an await or a forwarding return hands it the linkage it continues through (docs/async-lowering/README.md).</summary>
    public static void ValidateTasks(SemanticModel model, SyntaxNode root, TranspilerOptions options)
    {
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            var isAsync = method.Modifiers.Any(SyntaxKind.AsyncKeyword);
            var at = method.Identifier.GetLocation().GetLineSpan();
            if (isAsync && model.GetTypeInfo(method.ReturnType).Type?.SpecialType == SpecialType.System_Void)
                throw new TranspileException(
                    $"`async void {method.Identifier.Text}` at {at} can be neither awaited nor started as a task - declare it `async Task`");
            if (isAsync && model.GetDeclaredSymbol(method) is { IsStatic: false, ContainingType.TypeKind: TypeKind.Struct })
                throw new TranspileException(
                    $"`async {method.Identifier.Text}` at {at} is a method of a struct: C# runs it on a copy it keeps, and a frame has only the "
                    + "address of the struct, which may be gone by the time it resumes - make it `static` and pass what it needs (docs/async-lowering/README.md)");
            // its entry, its frame and its states would each be a template: only a class's type parameters reach them yet
            if (method.TypeParameterList != null && IsAsync(method, model) && !MemberMarkers.IsNativeStub(method, model))
                throw new TranspileException(
                    $"`{method.Identifier.Text}{method.TypeParameterList}` at {at} is a generic method that returns a task, which is not supported yet: "
                    + "give the type parameter to its class, or write the method once for each type (docs/async-lowering/README.md)");
            if (!isAsync && MemberMarkers.IsWorker(method, model))
                throw new TranspileException(
                    $"`[Worker] {method.Identifier.Text}` at {at} is not `async`: a worker is an `async` method run on a stack of its own "
                    + "(docs/workers.md) - declare it `async`, or drop the attribute");
        }

        foreach (var node in root.DescendantNodes())
        {
            var (type, name) = model.GetDeclaredSymbol(node) switch
            {
                ILocalSymbol l => (l.Type, l.Name),
                IFieldSymbol f => (f.Type, f.Name),
                IParameterSymbol p => (p.Type, p.Name),
                IPropertySymbol p => (p.Type, p.Name),
                IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion } m => (m.ReturnType, "operator"),
                // a method returns a task, not something a task is kept in
                IMethodSymbol { MethodKind: MethodKind.Ordinary, ReturnType: var returned } m when !IsTask(returned) => (returned, m.Name),
                _ => (null, null),
            };
            if (HoldsTask(type)) throw new TranspileException(Held(name!, node));
        }

        // innermost first: of a task and what it is wrapped in, the task is the one to name
        foreach (var e in root.DescendantNodes().OfType<ExpressionSyntax>().Reverse())
        {
            if (e.Parent is MemberAccessExpressionSyntax whose && whose.Name == e) continue;
            var inv = e as InvocationExpressionSyntax;
            var called = inv == null ? null : model.GetSymbolInfo(inv).Symbol as IMethodSymbol;
            if (called is { Name: "Run", ContainingType: var on } && on.ToDisplayString() == "MinuteOS.KernelTask")
                ValidateStart(inv!, model);
            // a name of the type is no task, and a call given a task as a type argument would hold one
            var task = model.GetSymbolInfo(e).Symbol is not ITypeSymbol
                && (inv != null && IsSuspendIntrinsic(inv, model, options) || HoldsTask(model.GetTypeInfo(e).Type)
                    || called != null && called.TypeArguments.Any(HoldsTask));
            if (!task || inv != null && inv.Parent is AwaitExpressionSyntax)
                continue;
            var whole = e;
            while (whole.Parent is ExpressionSyntax up) whole = up;
            var awaitable = inv != null && (IsSuspendIntrinsic(inv, model, options) || IsTask(model.GetTypeInfo(inv).Type))
                && !called!.TypeArguments.Any(HoldsTask);
            // a returned expression that is no call is ClassifyForward's to refuse, in its own words
            if (whole.Parent is ReturnStatementSyntax or ArrowExpressionClauseSyntax && (whole == e ? awaitable || inv == null : whole is not InvocationExpressionSyntax)
                && whole.FirstAncestorOrSelf<SyntaxNode>(n => n is MemberDeclarationSyntax or AnonymousFunctionExpressionSyntax) is MethodDeclarationSyntax forwarder
                && ReturnsTask(forwarder, model) && !forwarder.Modifiers.Any(SyntaxKind.AsyncKeyword))
                continue;
            throw new TranspileException(awaitable
                ? $"`{inv}` at {inv.GetLocation().GetLineSpan()} is a task that is not awaited where it is called - write `await` directly in front of the call, "
                    + "return it from a method that returns a task and is not `async`, or start a method as a task with `KernelTask.Run`: "
                    + "a task cannot be kept, passed on or left to run by itself"
                : Held($"{e}", e));
        }
    }

    private static string Held(string what, SyntaxNode at)
        => $"`{what}` at {at.GetLocation().GetLineSpan()} would hold a task: a task is no object, only a method returns one "
            + "(docs/async-lowering/README.md) - `await` the call where it is made";

    // A delegate that returns a task holds none.
    private static bool HoldsTask(ITypeSymbol? type) => type switch
    {
        IArrayTypeSymbol array => HoldsTask(array.ElementType),
        IPointerTypeSymbol pointer => HoldsTask(pointer.PointedAtType),
        INamedTypeSymbol { TypeKind: not TypeKind.Delegate } named => IsTask(named) || named.TypeArguments.Any(HoldsTask),
        _ => false,
    };

    // _drTaskRun calls the named method on the object it is given: a method of anything else would run on the wrong one.
    private static void ValidateStart(InvocationExpressionSyntax run, SemanticModel model)
    {
        var given = ((Microsoft.CodeAnalysis.Operations.IInvocationOperation)model.GetOperation(run)!).Arguments.OrderBy(a => a.Parameter!.Ordinal).ToList();
        var (obj, named) = ((ExpressionSyntax)given[0].Value.Syntax, (ExpressionSyntax)given[1].Value.Syntax);
        static ExpressionSyntax Bare(ExpressionSyntax e) => e switch
        {
            ParenthesizedExpressionSyntax p => Bare(p.Expression),
            PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } sure => Bare(sure.Operand),
            CastExpressionSyntax cast => Bare(cast.Expression),
            _ => e,
        };
        var receiver = Bare(named) is MemberAccessExpressionSyntax of ? Bare(of.Expression) : null;
        var objType = model.GetTypeInfo(obj).Type;
        bool Inherits(ITypeSymbol? from, ITypeSymbol holder)
            => from != null && (SymbolEqualityComparer.Default.Equals(from.OriginalDefinition, holder.OriginalDefinition) || Inherits(from.BaseType, holder));
        if (model.GetSymbolInfo(named).Symbol is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method
            || (method.IsStatic ? !Inherits(objType, method.ContainingType)
                : receiver == null ? Bare(obj) is not ThisExpressionSyntax : !SyntaxFactory.AreEquivalent(receiver, Bare(obj))))
            throw new TranspileException(
                $"`{named}` at {named.GetLocation().GetLineSpan()} is not a method of `{obj}`: `KernelTask.Run` starts a method of the object "
                + "it is given as a task - name that method (`KernelTask.Run(x, x.Method)`)");
        // C# reaches the object once for itself and once more for an instance method of it, _drTaskRun once
        bool Plain(ExpressionSyntax e) => Bare(e) switch
        {
            ThisExpressionSyntax => true,
            MemberAccessExpressionSyntax of => model.GetSymbolInfo(of).Symbol is IFieldSymbol && (model.GetSymbolInfo(of.Expression).Symbol is ITypeSymbol || Plain(of.Expression)),
            var name => model.GetSymbolInfo(name).Symbol is ILocalSymbol or IParameterSymbol or IFieldSymbol,
        };
        bool converts = Microsoft.CodeAnalysis.Operations.OperationExtensions.DescendantsAndSelf(given[0].Value)
            .Any(op => op is Microsoft.CodeAnalysis.Operations.IConversionOperation { OperatorMethod: not null });
        if (!method.IsStatic && (converts || !Plain(obj)))
            throw new TranspileException(
                $"`{obj}` at {obj.GetLocation().GetLineSpan()} is reached for the object and again for its method in C#, and once by the spawn: "
                + "it has to be a name - `this`, a local, a parameter, a field (docs/async-lowering/README.md)");
    }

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
    // return is a hole in the program, failed loud at the source). The spelling of each class is
    // the back end's (ForwardReturnParts).
    public static (ForwardKind Kind, InvocationExpressionSyntax? Inv) ClassifyForward(
        ExpressionSyntax expr, SemanticModel model, TranspilerOptions options)
    {
        if (expr is InvocationExpressionSyntax inv && model.GetSymbolInfo(inv).Symbol is IMethodSymbol m)
        {
            if (IsSuspendIntrinsic(inv, model, options))
                return (ForwardKind.Intrinsic, inv);
            if (IsFromResult(m))
                return (ForwardKind.FromResult, inv);
            // An async_once intrinsic is a frameless call: it takes no linkage.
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
        if (model.GetSymbolInfo(expr).Symbol is { Name: "CompletedTask" } completed && IsTask(completed.ContainingType))
            return (ForwardKind.CompletedTask, null);

        throw new TranspileException(
            $"unsupported Task return at {expr.GetLocation().GetLineSpan()} - a bare Task-returning "
            + "method must forward to an async method, a suspend intrinsic, or Task.FromResult/CompletedTask");
    }
}

/// <summary>The ABI class of a bare-Task forward (AsyncClassifier.ClassifyForward).</summary>
enum ForwardKind { Intrinsic, FromResult, AsyncOnce, Transpiled, CompletedTask }
