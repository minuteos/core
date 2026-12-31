using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

/// <summary>
/// Reads the emit-policy attributes that override the default header/.cpp split:
/// [MinuteOS.Attributes.Constexpr] and [MinuteOS.Attributes.Inline] (plus the
/// built-in [MethodImpl(AggressiveInlining)]). A marked member is emitted with its
/// full body inline in the header (constexpr definitions and force-inline hints
/// must be visible there) rather than out-of-line in the .cpp.
/// </summary>
static class MemberMarkers
{
    public static bool IsConstexpr(MemberDeclarationSyntax member, SemanticModel model)
        => HasAttribute(member, model, Constexpr);

    public static bool IsConstexpr(ISymbol member) => member.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == Constexpr);

    private const string Constexpr = "MinuteOS.Attributes.ConstexprAttribute";

    public static bool IsInline(MemberDeclarationSyntax member, SemanticModel model)
        => HasAttribute(member, model, "MinuteOS.Attributes.InlineAttribute")
        || HasAggressiveInlining(member, model);

    /// <summary>A marked member is rendered in the header with its full body.</summary>
    public static bool ForcesHeaderBody(MemberDeclarationSyntax member, SemanticModel model)
        => IsConstexpr(member, model) || IsInline(member, model);

    /// <summary>An instance method that does not mutate the object: [Const] or a C#
    /// `readonly` method (struct). Emitted as a C++ const member function.</summary>
    public static bool IsConst(MethodDeclarationSyntax method, SemanticModel model)
        => !method.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword))
        && (HasAttribute(method, model, "MinuteOS.Attributes.ConstAttribute")
            || method.Modifiers.Any(m => m.IsKind(SyntaxKind.ReadOnlyKeyword)));

    // The field of the object itself that an expression is, or is part of by value: what a const member function may not change.
    private static IFieldSymbol? Root(ExpressionSyntax e, SemanticModel model)
    {
        while (e is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression })
            e = e is ParenthesizedExpressionSyntax p ? p.Expression : ((PostfixUnaryExpressionSyntax)e).Operand;
        return e switch
        {
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } own => Root(own.Name, model),
            MemberAccessExpressionSyntax ma when model.GetSymbolInfo(ma).Symbol is IFieldSymbol
                && Root(ma.Expression, model) is { } root
                && model.GetSymbolInfo(ma.Expression).Symbol is IFieldSymbol { Type: var held }
                && held.TypeKind != TypeKind.Pointer
                && !ObjectModel.IsPointer(held) => root,
            IdentifierNameSyntax id => model.GetSymbolInfo(id).Symbol as IFieldSymbol,
            _ => null,
        };
    }

    /// <summary>A field C++ declares `mutable`: one a getter hands out by `ref`, and an object created in place.</summary>
    public static bool IsMutable(IFieldSymbol field, Compilation compilation)
        => HandedOutByRef(field, compilation) || InlineMembers.CreatedType(field) != null && !InlineMembers.IsRaw(field);

    /// <summary>Whether a getter's own body changes its object in a way a C++ const member function cannot be written to: it stores to
    /// a field of the object, or through a setter of it, calls a member of it that is no const function, or gives it or a field of it
    /// to a `ref` or `out` parameter - the object being `this` or what it holds by value, with no `mutable` field on the way. Each is
    /// an error in a const function whatever else stands there, so only a getter that could not be const is found (docs/dialect.md).</summary>
    public static bool GetterChanges(IMethodSymbol? getter, Compilation compilation, HashSet<ISymbol>? chain = null)
    {
        if (getter is not { MethodKind: MethodKind.PropertyGet, IsStatic: false, AssociatedSymbol: IPropertySymbol { IsIndexer: false } property }
            || ObjectModel.NativeMember(property) || !(chain ??= new(SymbolEqualityComparer.Default)).Add(getter))
            return false;
        // a field C++ holds const in a const function: not a reference, not `mutable`, not the native side's to declare
        bool Held(IFieldSymbol field) => field is { IsStatic: false, RefKind: RefKind.None } && !ObjectModel.NativeMember(field) && !IsMutable(field, compilation);
        // the object: `this` as written or implied (not what an initializer or a `with` fills), or a field it holds by value
        bool Self(IOperation? at) => at switch
        {
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => true,
            IFieldReferenceOperation { Field: var field, Instance: var holder }
                => Held(field) && field.Type.TypeKind != TypeKind.Pointer && !ObjectModel.IsPointer(field.Type) && Self(holder),
            _ => false,
        };
        bool Place(IOperation? at) => at is IFieldReferenceOperation { Field: var field, Instance: var holder } && Held(field) && Self(holder);
        static IOperation? Stored(IOperation? op) => op switch
        {
            IAssignmentOperation { Target: var target } => target,
            IIncrementOrDecrementOperation { Target: var target } => target,
            _ => null,
        };
        // not what a lambda or a `nameof` holds: neither runs in the getter
        static IEnumerable<IOperation> Within(IOperation op)
            => op is IAnonymousFunctionOperation or ILocalFunctionOperation or INameOfOperation ? [] : op.ChildOperations.SelectMany(Within).Prepend(op);
        bool Constant(IMethodSymbol called) => called.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not MethodDeclarationSyntax written
            || compilation.GetSemanticModel(written.SyntaxTree) is var its && (IsNativeStub(written, its) || IsConst(written, its));
        foreach (var body in getter.DeclaringSyntaxReferences.Select(r => r.GetSyntax()))
        {
            var model = compilation.GetSemanticModel(body.SyntaxTree);
            // every operation of the body, those C# implies too (an extension's receiver is an argument with no syntax of its own)
            foreach (var op in body.DescendantNodesAndSelf().Select(n => model.GetOperation(n)).OfType<IOperation>().Where(root => root.Parent == null).SelectMany(Within))
            {
                switch (op)
                {
                    case IAssignmentOperation or IIncrementOrDecrementOperation when Stored(op) is var target && (Place(target)
                        || target is IPropertyReferenceOperation { Property: { IsStatic: false, RefKind: RefKind.None, SetMethod: not null, ContainingType.TypeKind: not TypeKind.Extension } set,
                            Instance: var of } && !ObjectModel.NativeMember(set) && Self(of)):
                        return true;
                    case IInvocationOperation { Instance: { } on, TargetMethod: { MethodKind: MethodKind.Ordinary, IsStatic: false } called } when Self(on) && !Constant(called):
                        return true;
                    case IPropertyReferenceOperation { Instance: { } on, Property.GetMethod: { } read } when Stored(op.Parent) != op && Self(on) && GetterChanges(read, compilation, chain):
                        return true;
                    case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out, Value: var given, Parent: IInvocationOperation { TargetMethod: var taker } }
                        when !ObjectModel.NativeMember(taker) && (Place(given) || Self(given)):
                        return true;
                }
            }
        }
        return false;
    }

    // A getter is a C++ const member function, so a field it hands out by `ref` - or one held
    // by value that it reaches through - is declared mutable. A pointer it holds needs nothing.
    public static bool HandedOutByRef(IFieldSymbol field, Compilation compilation)
    {
        return field.ContainingType.DeclaringSyntaxReferences
            .SelectMany(r => r.GetSyntax().ChildNodes())
            .SelectMany(p => p is PropertyDeclarationSyntax { ExpressionBody: { } arrow } ? [arrow]
                : p is IndexerDeclarationSyntax { ExpressionBody: { } indexed } ? [indexed]
                // an indexer BoundNames named is a `const` function as it was
                : p is MethodDeclarationSyntax named && IsConst(named, compilation.GetSemanticModel(named.SyntaxTree)) ? [named]
                : (p as BasePropertyDeclarationSyntax)?.AccessorList?.Accessors.Where(a => a.IsKind(SyntaxKind.GetAccessorDeclaration)) ?? Enumerable.Empty<SyntaxNode>())
            .SelectMany(getter => getter.DescendantNodes().OfType<RefExpressionSyntax>())
            .Any(r => SymbolEqualityComparer.Default.Equals(
                Root(r.Expression, compilation.GetSemanticModel(r.SyntaxTree)), field));
    }

    /// <summary>[ExternC]: a static method emitted as a free extern "C" function
    /// named by the C# identifier verbatim (the linker-facing libc/EABI surface).</summary>
    public static bool IsExternC(MemberDeclarationSyntax member, SemanticModel model)
        => HasAttribute(member, model, "MinuteOS.Attributes.ExternCAttribute");

    /// <summary>Whether a method's return is [Owned] - it transfers ownership of
    /// the returned pointer to the caller (docs/memory.md Tier 1). Accepts the
    /// marker on the method or on its return value (`[return: Owned]`).</summary>
    public static bool IsOwnedReturn(IMethodSymbol? m) => m != null && Declarations(m).Any(MarksReturn);

    internal static bool MarksReturn(IMethodSymbol m)
        => m.GetAttributes().Concat(m.GetReturnTypeAttributes()).Any(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.OwnedAttribute");

    /// <summary>A method and what it overrides or implements: a caller may know it by any of them (docs/memory.md, slice 5).</summary>
    internal static IEnumerable<IMethodSymbol> Declarations(IMethodSymbol m)
    {
        for (IMethodSymbol? at = m; at != null; at = at.OverriddenMethod)
        {
            yield return at;
            if (at.ContainingType is not { TypeKind: not TypeKind.Interface } t) continue;
            foreach (var declared in t.AllInterfaces.SelectMany(i => i.GetMembers().OfType<IMethodSymbol>()))
                if (SymbolEqualityComparer.Default.Equals(t.FindImplementationForInterfaceMember(declared), at)) yield return declared;
        }
    }

    /// <summary>Whether a parameter is [Owned] - the callee assumes the release
    /// obligation of the passed pointer; from the caller's frame the value
    /// escapes (docs/memory.md Tier 1 slice 4).</summary>
    public static bool IsOwnedParam(IParameterSymbol? p)
        => p != null && p.GetAttributes().Any(a =>
               a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.OwnedAttribute");

    public static bool IsByVal(ITypeSymbol? t)
        => t is INamedTypeSymbol n && n.GetAttributes().Any(a =>
               a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.ByValAttribute");

    /// <summary>Whether a class is [Collected] - its instances live in the
    /// collector's arena (docs/gc.md, memory.md Tier 2).</summary>
    public static bool IsCollected(ITypeSymbol? t)
        => t is INamedTypeSymbol n && n.GetAttributes().Any(a =>
               a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.CollectedAttribute");

    /// <summary>A pointer to a [Collected] class. The annotation is not
    /// consulted: on an expression it reflects nullable FLOW state (a `C?` the
    /// compiler knows is non-null reads as `C`), and a collected type never
    /// exists by value anyway - every declaration position is fenced - so any
    /// collected-typed storage or expression is the pointer.</summary>
    public static bool IsCollectedPointer(ITypeSymbol? t)
        => t is { IsReferenceType: true } && IsCollected(t);

    /// <summary>Whether a field is [Owned] - the object it points to belongs to
    /// the containing instance and is freed in its teardown (docs/memory.md
    /// Tier 1 slice 3).</summary>
    public static bool IsOwnedField(IFieldSymbol? f)
        => f != null && f.GetAttributes().Any(a =>
               a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.OwnedAttribute");

    /// <summary>An owned slot (docs/handoff.md). Of a [ByVal] class the `?` is what makes the field a pointer at all, so it marks none.</summary>
    public static bool IsSlot(IFieldSymbol? f)
        => IsOwnedField(f) && f!.Type.NullableAnnotation == NullableAnnotation.Annotated && ObjectModel.IsReferenceClass(f.Type);

    public static bool IsTake(IMethodSymbol? m) => m is { Name: "Take" } && m.ContainingType?.ToDisplayString() == "MinuteOS.Own";

    /// <summary>Whether releasing a value of this type must release members
    /// first - the type (or its base chain) has [Owned] fields, or embeds an
    /// inline member whose type does (docs/byref.md), so its class carries the
    /// __drop/__release pair the header emits.</summary>
    public static bool NeedsDrop(ITypeSymbol? type)
        => type != null
        && (NeedsDrop(type.BaseType)
            || type.GetMembers().OfType<IFieldSymbol>().Any(f => IsOwnedField(f) || InlineNeedsDrop(f)));

    /// <summary>An embedded member the container's teardown descends into. A
    /// static one is immortal and never torn down.</summary>
    public static bool InlineNeedsDrop(IFieldSymbol f)
        => !f.IsStatic && NeedsDrop(InlineMembers.CreatedType(f));

    /// <summary>The flat C symbol an [ExternC] callee resolves to, or null.</summary>
    public static string? ExternCName(ISymbol? symbol)
        => symbol != null && symbol.GetAttributes().Any(a =>
               a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.ExternCAttribute")
           ? symbol.Name : null;

    /// <summary>The exact C++ name from [CppName("...")] on a symbol, or null.</summary>
    public static string? CppName(ISymbol? symbol)
    {
        if (symbol == null) return null;
        foreach (var a in symbol.GetAttributes())
            if (a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.CppNameAttribute"
                && a.ConstructorArguments is [{ Value: string name }])
                return name;
        return null;
    }

    /// <summary>The exact C++ type from [CppType("...")] on a parameter, or null.
    /// C# async methods cannot take pointer parameters; they travel as nint with
    /// the emitted type pinned back to the pointer.</summary>
    public static string? CppTypeOf(ParameterSyntax param, SemanticModel model)
    {
        foreach (var list in param.AttributeLists)
            foreach (var attr in list.Attributes)
                if (model.GetTypeInfo(attr).Type?.ToDisplayString() == "MinuteOS.Attributes.CppTypeAttribute"
                    && attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression is { } argExpr
                    && model.GetConstantValue(argExpr).Value is string s)
                    return s;
        return null;
    }

    /// <summary>A body that is a single `return <expr>;` is semantically an arrow
    /// body: emit it inline in the header (the compiler chooses to inline), matching
    /// a C++ method defined in the class body, rather than one-per-.cpp. Restricted
    /// to value returns - a void expression-statement body is left out-of-line, since
    /// it may reference runtime helpers (e.g. _drTaskRun) not visible in the header.
    /// Excludes packed-return methods, which need their impl/wrapper split, and
    /// methods with an [Owned] parameter: their exit owes that parameter's
    /// release, which only the built body carries - the header's shortcut
    /// renders the bare return expression and would drop it, leaking the
    /// argument on every call.</summary>
    public static bool IsInlinableBody(MethodDeclarationSyntax method, SemanticModel model)
        => method.Body is { Statements: [ReturnStatementSyntax { Expression: not null }] }
        && PackedWords(model.GetTypeInfo(method.ReturnType).Type) is null
        && !method.ParameterList.Parameters.Any(p => model.GetDeclaredSymbol(p) is IParameterSymbol ps && IsOwnedParam(ps));

    /// <summary>A body with nothing to emit: no statement, and no [Owned] parameter, whose release only the built body places.</summary>
    public static bool IsEmptyBody(BaseMethodDeclarationSyntax member, SemanticModel model)
        => member.Body is { Statements.Count: 0 }
        && !member.ParameterList.Parameters.Any(p => model.GetDeclaredSymbol(p) is IParameterSymbol ps && IsOwnedParam(ps));

    /// <summary>[Exception]: a kernel exception type (DECLARE/DEFINE_EXCEPTION).</summary>
    public static bool IsException(MemberDeclarationSyntax member, SemanticModel model)
        => HasAttribute(member, model, "MinuteOS.Attributes.ExceptionAttribute");

    /// <summary>[Exception] check on a resolved type symbol.</summary>
    public static bool IsExceptionType(ITypeSymbol? type)
        => type != null && type.GetAttributes().Any(a =>
            a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.ExceptionAttribute");

    /// <summary>The [Used]/[Weak]/[Section] placement a member's *definition* carries
    /// (the in-class declaration stays clean). Detection only - the backend spells
    /// these into an attribute prefix (see <see cref="CppBackend.Placement"/>).</summary>
    public static (bool Used, bool Weak, string? Section) PlacementParts(
        MemberDeclarationSyntax member, SemanticModel model)
    {
        bool used = HasAttribute(member, model, "MinuteOS.Attributes.UsedAttribute");
        bool weak = HasAttribute(member, model, "MinuteOS.Attributes.WeakAttribute");
        string? section = null;
        foreach (var list in member.AttributeLists)
            foreach (var attr in list.Attributes)
                if (model.GetTypeInfo(attr).Type?.ToDisplayString() == "MinuteOS.Attributes.SectionAttribute"
                    && attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression is { } arg
                    && model.GetConstantValue(arg).Value is string s)
                    section = s;
        return (used, weak, section);
    }

    /// <summary>[RegisterFields(prefix)] on a type: the CMSIS define prefix its
    /// members lower through (&lt;prefix&gt;_F_Pos / _Msk), or null.</summary>
    public static string? RegisterFieldsPrefix(ITypeSymbol? type)
    {
        if (type == null) return null;
        foreach (var a in type.GetAttributes())
            if (a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.RegisterFieldsAttribute"
                && a.ConstructorArguments is [{ Value: string prefix }])
                return prefix;
        return null;
    }

    /// <summary>[Structural]: a C#-only constraint interface, never emitted.</summary>
    public static bool IsStructural(InterfaceDeclarationSyntax iface, SemanticModel model)
        => HasAttribute(iface, model, "MinuteOS.Attributes.StructuralAttribute");

    /// <summary>[IfDefined(macro)] on a member: the macro to gate its emission with
    /// `#if macro` / `#endif`, or null.</summary>
    public static string? IfDefined(MemberDeclarationSyntax member, SemanticModel model)
    {
        foreach (var list in member.AttributeLists)
            foreach (var attr in list.Attributes)
                if (model.GetTypeInfo(attr).Type?.ToDisplayString() == "MinuteOS.Attributes.IfDefinedAttribute"
                    && attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression is { } e
                    && model.GetConstantValue(e).Value is string macro)
                    return macro;
        return null;
    }

    /// <summary>[DeferInline]: an ALWAYS_INLINE method defined after every type in the file.</summary>
    public static bool IsDeferInline(MemberDeclarationSyntax member, SemanticModel model)
        => HasAttribute(member, model, "MinuteOS.Attributes.DeferInlineAttribute");

    /// <summary>The [CppMacro(name, body, ifDefined?)] definitions on a type, in order.</summary>
    public static IEnumerable<(string Name, string Body, string? IfDefined)> CppMacros(
        MemberDeclarationSyntax member, SemanticModel model)
    {
        foreach (var list in member.AttributeLists)
            foreach (var attr in list.Attributes)
                if (model.GetTypeInfo(attr).Type?.ToDisplayString() == "MinuteOS.Attributes.CppMacroAttribute"
                    && attr.ArgumentList?.Arguments is [{ } a0, { } a1, ..] args)
                {
                    var name = model.GetConstantValue(a0.Expression).Value as string;
                    var body = model.GetConstantValue(a1.Expression).Value as string;
                    if (name == null || body == null) continue;
                    var ifDef = args.Count > 2 ? model.GetConstantValue(args[2].Expression).Value as string : null;
                    yield return (name, body, ifDef);
                }
    }

    /// <summary>[Union]: the class's instance data fields emit inside an anonymous union.</summary>
    public static bool IsUnion(MemberDeclarationSyntax member, SemanticModel model)
        => HasAttribute(member, model, "MinuteOS.Attributes.UnionAttribute");

    /// <summary>[Bitfield(bits)] on a field: the bit width, or null.</summary>
    public static int? Bitfield(FieldDeclarationSyntax field, SemanticModel model)
    {
        foreach (var list in field.AttributeLists)
            foreach (var attr in list.Attributes)
                if (model.GetTypeInfo(attr).Type?.ToDisplayString() == "MinuteOS.Attributes.BitfieldAttribute"
                    && attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression is { } e
                    && model.GetConstantValue(e).Value is int bits)
                    return bits;
        return null;
    }

    /// <summary>Every [Peripheral(name, base)] on a member, in source order - an
    /// indexed peripheral (I2C1/I2C2/…) declares one per numbered instance.</summary>
    public static IEnumerable<(string Name, string Base)> Peripherals(MemberDeclarationSyntax member, SemanticModel model)
    {
        foreach (var list in member.AttributeLists)
            foreach (var attr in list.Attributes)
                if (model.GetTypeInfo(attr).Type?.ToDisplayString() == "MinuteOS.Attributes.PeripheralAttribute"
                    && attr.ArgumentList?.Arguments is [{ } a0, { } a1]
                    && model.GetConstantValue(a0.Expression).Value is string name
                    && model.GetConstantValue(a1.Expression).Value is string @base)
                    yield return (name, @base);
    }

    /// <summary>[Worker] - the stackful linear lowering for an async method.</summary>
    public static bool IsWorker(MemberDeclarationSyntax member, SemanticModel model)
        => HasAttribute(member, model, "MinuteOS.Attributes.WorkerAttribute");

    /// <summary>The C++ header from [Include("...")] on a symbol, or null.</summary>
    public static string? IncludeOf(ISymbol? symbol)
    {
        if (symbol == null) return null;
        foreach (var a in symbol.GetAttributes())
            if (a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.IncludeAttribute"
                && a.ConstructorArguments is [{ Value: string path }])
                return path;
        return null;
    }

    /// <summary>A declaration that only *names* a native entity ([CppName] member/type,
    /// [AsyncOnce] stub) - referenced by generated code but never itself emitted.</summary>
    public static bool IsNativeStub(MemberDeclarationSyntax member, SemanticModel model)
    {
        // A field/event declares its symbol on the variable declarator, not the
        // member node - GetDeclaredSymbol(FieldDeclarationSyntax) is null.
        var sym = member is BaseFieldDeclarationSyntax { Declaration.Variables: [var v, ..] }
            ? model.GetDeclaredSymbol(v)
            : model.GetDeclaredSymbol(member);
        if (CppName(sym) != null) return true;
        if (sym is IMethodSymbol m && AsyncClassifier.IsAsyncOnce(m)) return true;
        // members inside a [CppName] stub type are part of the stub
        for (var t = sym?.ContainingType; t != null; t = t.ContainingType)
            if (CppName(t) != null) return true;
        return false;
    }

    /// <summary>A [Packed(words)] value class: out-of-line methods returning it get
    /// the Packed&lt;T, N&gt; impl + ALWAYS_INLINE unpack wrapper split. Returns the
    /// size in words, or null when the type is not packed.</summary>
    public static int? PackedWords(ITypeSymbol? type)
    {
        var a = type?.GetAttributes().FirstOrDefault(
            a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.PackedAttribute");
        if (a == null) return null;
        return a.ConstructorArguments is [{ Value: int n }] ? n : 2;
    }

    // The static holder class of an extension method, or null when it is not an
    // extension. A classic `this`-parameter extension lives directly in the holder;
    // a C# 14 extension block is a nested Extension type, so the holder is its
    // container. Call sites lower `recv.M(a)` to `holder::M(recv, a)`.
    public static INamedTypeSymbol? ExtensionHolder(IMethodSymbol m)
        => m.MethodKind == MethodKind.ReducedExtension ? m.ContainingType
         : m.ContainingType is { TypeKind: TypeKind.Extension } ext ? ext.ContainingType
         : null;

    /// <summary>The validated [Packed] word count of a method's by-value return:
    /// null when the return is not packed (a nullable/pointer return needs none),
    /// the word count when supported, and a fail-loud throw WITH the source
    /// location on an unsupported width (only 2 words are emittable). The one
    /// place the width is validated - three emission sites share it.</summary>
    public static int? ValidatedPackedWords(MethodDeclarationSyntax method, SemanticModel model)
    {
        if (ObjectModel.IsPointer(method.ReturnType, model)) return null;
        var words = PackedWords(model.GetTypeInfo(method.ReturnType).Type);
        if (words is int and not 2)
            throw new TranspileException(
                $"[Packed({words})]: only 2-word packed returns are supported at {method.ReturnType.GetLocation().GetLineSpan()}");
        return words;
    }

    /// <summary>[ConstPointer] on a parameter: C# cannot express pointer-to-const.</summary>
    public static bool IsConstPointer(ParameterSyntax p, SemanticModel model)
        => model.GetDeclaredSymbol(p) is IParameterSymbol ps
        && ps.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.ConstPointerAttribute");

    /// <summary>The C++ operator symbol from [Operator("...")] on a method, or null.</summary>
    public static string? OperatorToken(MethodDeclarationSyntax method, SemanticModel model)
    {
        foreach (var list in method.AttributeLists)
            foreach (var attr in list.Attributes)
                if (model.GetTypeInfo(attr).Type?.ToDisplayString() == "MinuteOS.Attributes.OperatorAttribute"
                    && attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression is { } argExpr
                    && model.GetConstantValue(argExpr).Value is string s)
                    return s;
        return null;
    }

    /// <summary>The C++ names of the types named by [Friend(typeof(X))] on a type.</summary>
    public static IEnumerable<string> FriendTypes(MemberDeclarationSyntax type, SemanticModel model)
    {
        foreach (var list in type.AttributeLists)
            foreach (var attr in list.Attributes)
                if (model.GetTypeInfo(attr).Type?.ToDisplayString() == "MinuteOS.Attributes.FriendAttribute"
                    && attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression is TypeOfExpressionSyntax tof
                    && model.GetTypeInfo(tof.Type).Type is { } ts)
                    yield return ts.ToDisplayString().Replace(".", "::");
    }

    private static bool HasAttribute(MemberDeclarationSyntax member, SemanticModel model, string fullName)
    {
        foreach (var list in member.AttributeLists)
            foreach (var attr in list.Attributes)
                if (model.GetTypeInfo(attr).Type?.ToDisplayString() == fullName)
                    return true;
        return false;
    }

    private static bool HasAggressiveInlining(MemberDeclarationSyntax member, SemanticModel model)
    {
        foreach (var list in member.AttributeLists)
            foreach (var attr in list.Attributes)
            {
                if (model.GetTypeInfo(attr).Type?.ToDisplayString() != "System.Runtime.CompilerServices.MethodImplAttribute")
                    continue;
                // MethodImplOptions.AggressiveInlining, by name in any argument.
                if (attr.ArgumentList?.Arguments.Any(a => a.ToString().Contains("AggressiveInlining")) == true)
                    return true;
            }
        return false;
    }

    /// <summary>Deconstructs `throw new ExType(value)` for an [Exception] type;
    /// null value expression means 0. The type stays syntax - its C++ spelling
    /// is a print-time decision (MapType at the render sites).</summary>
    public static (TypeSyntax Type, ExpressionSyntax? Value)? ExceptionParts(ThrowStatementSyntax t, SemanticModel model)
    {
        if (t.Expression is ObjectCreationExpressionSyntax oc
            && IsExceptionType(model.GetTypeInfo(oc.Type).Type))
            return (oc.Type, oc.ArgumentList?.Arguments.FirstOrDefault()?.Expression);
        return null;
    }

    // The dialect has no dispose semantics, so a `using` declaration would silently
    // leak; reject it everywhere a local declaration is lowered.
    public static void RejectUsingDeclaration(LocalDeclarationStatementSyntax local)
    {
        if (local.UsingKeyword.IsKind(SyntaxKind.UsingKeyword))
            throw new TranspileException(
                $"`using` declarations are not supported at {local.GetLocation().GetLineSpan()} - the dialect has no dispose semantics");
    }
}
