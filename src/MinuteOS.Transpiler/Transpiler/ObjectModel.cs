using Microsoft.CodeAnalysis;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

/// <summary>Which C++ shape a C# type takes (docs/dialect.md): the one place that reads the `?` of a type,
/// so that the class's own model can decide instead (docs/byref.md, the flip).</summary>
static class ObjectModel
{
    /// <summary>A reference class (docs/byref.md): every class this program declares, unless [ByVal] or part of a native stub.</summary>
    public static bool IsReferenceClass(ITypeSymbol? t)
        => t?.OriginalDefinition is INamedTypeSymbol { TypeKind: TypeKind.Class } c
        && c.DeclaringSyntaxReferences.Length > 0 && !MemberMarkers.IsByVal(c) && !Native(c);

    /// <summary>An interface and the interfaces its C++ class derives from: those the program declares, as far as a native or a
    /// `[Structural]` one does not stand between. Nothing for one that is not emitted itself.</summary>
    internal static IEnumerable<INamedTypeSymbol> Derived(INamedTypeSymbol from)
        => from.DeclaringSyntaxReferences.IsEmpty || Native(from) || MemberMarkers.IsStructural(from) ? [] : from.Interfaces.SelectMany(Derived).Prepend(from);

    /// <summary>Whether a member has the signature of another, which in a type derived from the other's C# has it hide and C++ override.</summary>
    private static bool Hides(ISymbol own, ISymbol other)
    {
        static IReadOnlyList<IParameterSymbol>? Takes(ISymbol of) => of switch
        {
            IPropertySymbol { ExplicitInterfaceImplementations.IsEmpty: true } p => p.Parameters,
            IMethodSymbol { MethodKind: MethodKind.Ordinary, ExplicitInterfaceImplementations.IsEmpty: true } m => m.Parameters,
            _ => null,
        };
        return !own.IsStatic && own.Kind == other.Kind && Takes(own) is { } mine && Takes(other) is { } theirs && mine.Count == theirs.Count
            && mine.Zip(theirs).All(x => x.First.RefKind == x.Second.RefKind && SymbolEqualityComparer.Default.Equals(x.First.Type, x.Second.Type));
    }

    private static IEnumerable<INamedTypeSymbol> Chain(INamedTypeSymbol from)
    {
        for (INamedTypeSymbol? at = from; at is { SpecialType: SpecialType.None }; at = at.BaseType) yield return at;
    }

    internal static bool Native(INamedTypeSymbol? c) => c != null && (MemberMarkers.CppName(c) != null || Native(c.ContainingType));

    /// <summary>A member the native side declares: a `[CppName]`, a member of a native type or of a `[Structural]` shape, one a reference brings. Never emitted.</summary>
    internal static bool NativeMember(ISymbol? member)
    {
        var of = (member as IMethodSymbol)?.AssociatedSymbol ?? (member as IFieldSymbol)?.AssociatedSymbol ?? member;
        return of != null && (MemberMarkers.CppName(of) != null || Native(of.ContainingType) || of.DeclaringSyntaxReferences.IsEmpty && !of.IsImplicitlyDeclared
            || of.ContainingType?.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.StructuralAttribute") == true);
    }

    /// <summary>A name whose worth is not C#'s to say: one the native side declares, a constant - a local one too - whose value is made of what is
    /// foreign, and, if they count, a gated one, which has its value but may not be there at all. <paramref name="chars"/> says
    /// whether what C# and a one-byte `char` count differently is foreign too.</summary>
    internal static bool Foreign(ISymbol? named, Compilation compilation, bool gated = true, bool chars = true, HashSet<ISymbol>? seen = null)
    {
        if (named is INamedTypeSymbol type) return Native(type);
        if (named is not (IFieldSymbol or ILocalSymbol { HasConstantValue: true })) return false;
        // a constant a reference brings is the framework's: C#'s value of it is the value
        if (NativeMember(named) && !named.DeclaringSyntaxReferences.IsEmpty) return true;
        if (gated && named.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.IfDefinedAttribute")) return true;
        if (named is IFieldSymbol { HasConstantValue: false } || !(seen ??= new(SymbolEqualityComparer.Default)).Add(named)) return false;
        return named.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).Any(declared => declared switch
        {
            VariableDeclaratorSyntax { Initializer.Value: var value } => Made(value),
            EnumMemberDeclarationSyntax { EqualsValue.Value: var value } => Made(value),
            // an enum member with no value written is one more than the member before it
            EnumMemberDeclarationSyntax => named.ContainingType.GetMembers().OfType<IFieldSymbol>()
                .TakeWhile(m => !SymbolEqualityComparer.Default.Equals(m, named)).LastOrDefault() is { } before && Foreign(before, compilation, gated, chars, seen),
            _ => false,
        });

        bool Made(ExpressionSyntax value)
        {
            var model = compilation.GetSemanticModel(value.SyntaxTree);
            return Read(value).Any(n => Foreign(n, model, gated, chars, seen));
        }
    }

    /// <summary>A piece of an expression whose worth is not C#'s to say: a foreign name, `sizeof(char)`, which C# counts in
    /// UTF-16 units, or a `char` that is no byte (docs/dialect.md).</summary>
    internal static bool Foreign(SyntaxNode written, SemanticModel model, bool gated = true, bool chars = true, HashSet<ISymbol>? seen = null)
        => chars && (written is SizeOfExpressionSyntax size && model.GetTypeInfo(size.Type).Type?.SpecialType == SpecialType.System_Char
                || written is ExpressionSyntax value && NoByte(value, model))
            || Foreign(model.GetSymbolInfo(written).Symbol, model.Compilation, gated, chars, seen);

    /// <summary>A constant `char` of the program that one UTF-8 byte cannot be: a value past 255, or a character past ASCII
    /// written as itself and not as the byte `\x` names. What the native side declares is written by name, whatever its stub says.</summary>
    internal static bool NoByte(ExpressionSyntax written, SemanticModel model)
        => model.GetTypeInfo(written).Type?.SpecialType == SpecialType.System_Char && model.GetConstantValue(written) is { HasValue: true, Value: char c }
            && (c > 0xFF || c > 0x7F && written is LiteralExpressionSyntax literal && !literal.Token.Text.StartsWith("'\\x"))
            && !(model.GetSymbolInfo(written).Symbol is var named && NativeMember(named) && !Library(named));

    /// <summary>A member of the .NET library, which is not there when the program runs: its value, where C# knows one, is all that stands for it.</summary>
    internal static bool Library(ISymbol? member)
        => member is { DeclaringSyntaxReferences.IsEmpty: true, IsImplicitlyDeclared: false }
            && member.ContainingNamespace?.ToDisplayString() is { } from && (from == "System" || from.StartsWith("System."));

    /// <summary>The operations of what is emitted: an attribute's arguments and a native stub's body are not.</summary>
    internal static IEnumerable<IOperation> Emitted(SemanticModel model, SyntaxNode root)
        => root.DescendantNodes().Select(n => model.GetOperation(n)).OfType<IOperation>().Where(op => op is { Parent: null } and not IAttributeOperation)
            .Where(op => !NativeMember(model.GetDeclaredSymbol(op.Syntax) ?? model.GetEnclosingSymbol(op.Syntax.SpanStart)))
            .SelectMany(op => op.DescendantsAndSelf());

    /// <summary>A hierarchy has one model: a derived object is its base, so both copy or neither does.</summary>
    public static void Validate(SemanticModel model, SyntaxNode root)
    {
        foreach (var decl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(decl) is not INamedTypeSymbol t || Native(t)) continue;
            // a `[Packed]` class is handed over as the words it is made of, and one that dispatches is more than its words: it has a vtable
            static bool Dispatched(ISymbol m) => !m.IsStatic && m is IMethodSymbol or IPropertySymbol && (m.IsVirtual || m.IsAbstract || m.IsOverride);
            if (MemberMarkers.PackedWords(t) != null && !IsReferenceClass(t) && (Chain(t).SelectMany(c => c.GetMembers()).FirstOrDefault(Dispatched)
                    ?? t.AllInterfaces.SelectMany(Derived).SelectMany(i => i.GetMembers()).FirstOrDefault(Dispatched)) is { } dispatched)
                throw new TranspileException(
                    $"`{t.Name}` at {decl.Identifier.GetLocation().GetLineSpan()} is `[Packed]` and dispatches (`{dispatched.ToDisplayString()}`): "
                    + "C++ copies a class with a vtable by its constructors, not as words - drop one of the two (docs/dialect.md)");
            // the constructor C# makes for a class that declares none calls the base's with nothing, and C# takes one of `params` alone
            // for that: C++ has none to call without arguments, and here no call is written for Lists to refuse
            if (t.InstanceConstructors.Any(c => c.IsImplicitlyDeclared) && t.BaseType is { DeclaringSyntaxReferences.IsEmpty: false } from && !Native(from)
                && from.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared).ToList() is { Count: > 0 } bases && !bases.Any(c => c.Parameters.All(p => p.HasExplicitDefaultValue)))
                throw new TranspileException(
                    $"`{t.Name}` at {decl.Identifier.GetLocation().GetLineSpan()} declares no constructor, and the one C# makes for it constructs `{from.Name}` with nothing, "
                    + $"which only a `params` constructor of `{from.Name}` takes: C++ has none to call without arguments - declare one that names the base's (`: base(...)`) (docs/dialect.md)");
            // what replaces a native's member is found by the native's name for it, which is the only one its header has
            if (t.GetMembers().Select(m => (m, over: (m as IMethodSymbol is { MethodKind: MethodKind.Ordinary } method ? method.OverriddenMethod : null) ?? (ISymbol?)(m as IPropertySymbol)?.OverriddenProperty))
                    .FirstOrDefault(x => x.over != null && NativeMember(x.over) && MemberMarkers.CppName(x.over) is { } named && named != x.m.Name) is { m: { } replaces, over: { } natives })
                throw new TranspileException(
                    $"`{replaces.ToDisplayString()}` at {replaces.Locations[0].GetLineSpan()} replaces `{natives.ToDisplayString()}`, which the native calls "
                    + $"`{MemberMarkers.CppName(natives)}`: C++ would not take it for that one - name both `{MemberMarkers.CppName(natives)}` (docs/dialect.md)");
            if (MemberMarkers.IsCollected(t)) continue;
            // the nearest base that has a model of its own; the collected domain closes its hierarchy in its own words
            var b = t.BaseType;
            while (b != null && Native(b)) b = b.BaseType;
            if (b is { DeclaringSyntaxReferences.Length: > 0 } && !MemberMarkers.IsCollected(b) && IsReferenceClass(t) != IsReferenceClass(b))
                throw new TranspileException(
                    $"`{t.Name}` at {decl.Identifier.GetLocation().GetLineSpan()} is {Named(t)} and derives from `{b.Name}`, "
                    + $"{Named(b)} - a hierarchy has one object model: mark both [ByVal] or neither (docs/byref.md)");
            // `a == b` on a reference is identity
            if (IsReferenceClass(t)
                && decl.Members.FirstOrDefault(m => m is OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax) is { } op)
                throw new TranspileException(
                    $"operator at {op.GetLocation().GetLineSpan()} is declared on `{t.Name}`, a reference class - a reference "
                    + "is an identity, not a value to compute with: mark the class [ByVal] (docs/byref.md)");
        }
        static string Named(ITypeSymbol t) => IsReferenceClass(t) ? "a reference class" : "a [ByVal] class";

        // what C++ has no form of for a view: judged where it is emitted, as a native stub's body is whatever made the C# compile
        foreach (var op in Emitted(model, root))
        {
            if (op is ISwitchOperation { Value: { Type.SpecialType: SpecialType.System_String } over })
                throw new TranspileException(
                    $"`switch ({over.Syntax})` at {over.Syntax.GetLocation().GetLineSpan()} picks by a string, and a C++ `switch` picks by a number: compare it with `==` (docs/dialect.md)");
            if (op is ICoalesceOperation { Value.Type.SpecialType: SpecialType.System_String } or ICoalesceAssignmentOperation { Target.Type.SpecialType: SpecialType.System_String })
                throw new TranspileException(
                    $"`{op.Syntax}` at {op.Syntax.GetLocation().GetLineSpan()} picks by whether a string is `null`, and nothing tests a view in place: compare it with `== null` (docs/dialect.md)");

            // a conversion a native declares is C++'s own, written as nothing: one into a type of the program is none there, where every
            // constructor is `explicit`
            if (op is IConversionOperation { OperatorMethod: { } declared, Type: INamedTypeSymbol { DeclaringSyntaxReferences.IsEmpty: false } into } converted
                && NativeMember(declared) && !Native(into) && !IsPointer(converted.Type))
                throw new TranspileException(
                    $"`{converted.Operand.Syntax}` at {converted.Operand.Syntax.GetLocation().GetLineSpan()} is converted by `{declared.ToDisplayString()}`, which a native declares "
                    + $"into `{into.Name}`, a type of the program: C++ has no such conversion - declare it in `{into.Name}`, or construct the value (docs/dialect.md)");

            // C++ has `%` for integers alone, and the core brings no library to take a real's remainder with
            if (op is IBinaryOperation { OperatorKind: BinaryOperatorKind.Remainder, OperatorMethod: null, Type.SpecialType: SpecialType.System_Single or SpecialType.System_Double }
                or ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Remainder, OperatorMethod: null, Type.SpecialType: SpecialType.System_Single or SpecialType.System_Double })
                throw new TranspileException(
                    $"`{op.Syntax}` at {op.Syntax.GetLocation().GetLineSpan()} takes the remainder of a real, which C++ has no operator for: write it out with `/` and a cast (docs/dialect.md)");

            // What meets a native is its header's to say: a value handed to one (an argument, as it stands: CppCodeGenerator.Given;
            // a store to its member) and a value one gives.
            static bool ToNative(IOperation value) => value.Parent switch
            {
                IArgumentOperation { Parameter.ContainingSymbol: var taker } => NativeMember(taker),
                ISimpleAssignmentOperation stored => stored.Value == value && FromNative(stored.Target),
                // one of a native's `params`, or what a choice or a conversion hands on
                IArrayInitializerOperation { Parent: IArrayCreationOperation { IsImplicit: true } listed } => ToNative(listed),
                IConditionalOperation chosen => chosen.Condition != value && ToNative(chosen),
                IConversionOperation { IsImplicit: true } or IParenthesizedOperation => ToNative(value.Parent),
                _ => false,
            };
            static bool FromNative(IOperation? value) => value switch
            {
                IConversionOperation made => FromNative(made.Operand),
                IMemberReferenceOperation read => NativeMember(read.Member),
                IInvocationOperation called => NativeMember(called.TargetMethod),
                _ => false,
            };

            // an array is a span: a value, empty by `default`, with nothing to be null or to tell two apart by
            static bool Array(IOperation? of) => (of is IConversionOperation { IsImplicit: true, Conversion.IsUserDefined: false } made ? made.Operand : of)?.Type is IArrayTypeSymbol;
            if (op is IConversionOperation { Type: IArrayTypeSymbol, Operand: ILiteralOperation { ConstantValue: { HasValue: true, Value: null } } none, Parent: not IPatternOperation } given
                && !ToNative(given))
                throw new TranspileException(
                    $"`null` at {none.Syntax.GetLocation().GetLineSpan()} is given for an array, which is a span and never null: write `default` for the empty one (docs/dialect.md)");
            if (op is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, OperatorMethod: null } same
                    && (Array(same.LeftOperand) || Array(same.RightOperand)) && !FromNative(same.LeftOperand) && !FromNative(same.RightOperand)
                || op is ICoalesceOperation { Value: var picked } && Array(picked) && !FromNative(picked)
                || op is ICoalesceAssignmentOperation { Target: var filled } && Array(filled) && !FromNative(filled))
                throw new TranspileException(
                    $"`{op.Syntax}` at {op.Syntax.GetLocation().GetLineSpan()} asks whether an array is `null` or the same as another, and an array is a span, "
                    + "a value that is neither: test its `Length` (docs/dialect.md)");

            // `object` is a pointer to anything: a value has no object to point at, and C++ makes none (no boxing). What a join of
            // strings takes is the join's to refuse.
            static bool Value(ITypeSymbol? of) => of is { IsValueType: true } or { SpecialType: SpecialType.System_String } or IArrayTypeSymbol;
            if (op is IConversionOperation { Type.SpecialType: SpecialType.System_Object, Operand.Type: var boxed } box && Value(boxed) && !(box.IsImplicit && ToNative(box)) && !FromNative(box.Operand)
                && box.Parent is not (IBinaryOperation { Type.SpecialType: SpecialType.System_String } or ICompoundAssignmentOperation { Type.SpecialType: SpecialType.System_String }
                    or IInterpolationOperation))
                throw new TranspileException(
                    $"`{box.Operand.Syntax}` at {box.Operand.Syntax.GetLocation().GetLineSpan()} is a value taken as an `object`, which is a pointer here: "
                    + "there is no boxing - hand over a class, or the value as its own type (docs/dialect.md)");
            if (op is IConversionOperation { Operand: { Type.SpecialType: SpecialType.System_Object } held, Type: var unboxed } && Value(unboxed) && !FromNative(held))
                throw new TranspileException(
                    $"`{op.Syntax}` at {op.Syntax.GetLocation().GetLineSpan()} takes a value out of an `object`, which is a pointer here: there is no boxing (docs/dialect.md)");
        }

        // an array is never null, so nothing the program emits is declared as one that may be
        foreach (var maybe in root.DescendantNodes().OfType<NullableTypeSyntax>().Where(n => n.ElementType is ArrayTypeSyntax))
            if (!maybe.Ancestors().OfType<MemberDeclarationSyntax>().Any(m => MemberMarkers.IsNativeStub(m, model) || m is InterfaceDeclarationSyntax shape && MemberMarkers.IsStructural(shape, model)))
                throw new TranspileException(
                    $"`{maybe}` at {maybe.GetLocation().GetLineSpan()} is an array that may be `null`, and an array is a span, which never is: write `{maybe.ElementType}` (docs/dialect.md)");

        // C++ has C#'s mapping of an interface's members only where the class that lists the interface declares what implements them, and
        // derives from it once: a member a base class brings is no override of the interface's, a second way to an interface is a second
        // base, and a member with the signature of one an interface derives is that one's override, which C# has it hide
        foreach (var decl in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(d => d is ClassDeclarationSyntax or InterfaceDeclarationSyntax))
        {
            if (model.GetDeclaredSymbol(decl) is not INamedTypeSymbol lists || Native(lists)) continue;
            // a `[CppName]` member is a native's stand-in and is not declared: of an interface the program emits there would be nothing to call
            if (lists.TypeKind == TypeKind.Interface && !MemberMarkers.IsStructural(lists)
                && lists.GetMembers().FirstOrDefault(m => !m.IsStatic && m is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol && MemberMarkers.CppName(m) != null) is { } stub)
                throw new TranspileException(
                    $"`{stub.ToDisplayString()}` at {stub.Locations[0].GetLineSpan()} is a native's stand-in (`[CppName]`) in an interface the program declares: "
                    + "C++ would have no such member to call through it - drop the name, or mark the interface `[Structural]` (docs/dialect.md)");
            var through = new Dictionary<INamedTypeSymbol, INamedTypeSymbol>(SymbolEqualityComparer.Default);
            for (var above = lists.BaseType; above != null; above = above.BaseType)
                foreach (var brought in above.Interfaces.SelectMany(Derived)) through.TryAdd(brought, lists.BaseType!);
            foreach (var listed in lists.Interfaces.Where(i => Derived(i).Any()))
                foreach (var reached in Derived(listed).Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default))
                {
                    if (!through.TryAdd(reached, listed))
                        throw new TranspileException(
                            $"`{lists.Name}` at {decl.Identifier.GetLocation().GetLineSpan()} derives from `{reached.Name}` twice, through `{through[reached].Name}` and `{listed.Name}`: "
                            + "C++ would have two of it - derive from it once (docs/dialect.md)");
                    foreach (var member in reached.GetMembers().Where(m => !m.IsStatic && m is IPropertySymbol or IMethodSymbol { MethodKind: MethodKind.Ordinary }))
                    {
                        if (lists.TypeKind == TypeKind.Class && lists.FindImplementationForInterfaceMember(member) is { ContainingType: { TypeKind: TypeKind.Class } from } inherited
                            && !SymbolEqualityComparer.Default.Equals(from, lists))
                            throw new TranspileException(
                                $"`{lists.Name}` at {decl.Identifier.GetLocation().GetLineSpan()} leaves `{reached.Name}.{member.Name}` to `{inherited.ToDisplayString()}`, which it inherits: "
                                + $"C++ takes a member for an interface's only in the class that lists the interface - declare it in `{lists.Name}` (docs/dialect.md)");
                        if (lists.TypeKind == TypeKind.Interface && lists.GetMembers(member.Name).FirstOrDefault(own => Hides(own, member)) is { } hides)
                            throw new TranspileException(
                                $"`{hides.ToDisplayString()}` at {hides.Locations[0].GetLineSpan()} hides `{member.ToDisplayString()}`, which C# keeps apart from it and C++ would take it to replace: "
                                + "give one of them another name (docs/dialect.md)");
                    }
                }
        }

        // an interface is an abstract class in C++, and so is an abstract `[ByVal]` class, which nothing holds: what is declared of one is a pointer to it. A native member's
        // types are its header's; a type argument is the pointer wherever a template says `T?`, which none of the library does - one
        // that is itself a base or a constraint is no class at all.
        foreach (var named in root.DescendantNodes().OfType<TypeSyntax>())
        {
            bool holds = named.Parent switch
            {
                ParameterSyntax or FunctionPointerParameterSyntax or VariableDeclarationSyntax or ArrayTypeSyntax or RefTypeSyntax => true,
                TypeArgumentListSyntax { Parent: GenericNameSyntax of } => model.GetSymbolInfo(of).Symbol is INamedTypeSymbol { DeclaringSyntaxReferences.IsEmpty: true }
                    && !of.Ancestors().Any(a => a is BaseListSyntax or TypeParameterConstraintClauseSyntax),
                MethodDeclarationSyntax m => m.ReturnType == named,
                OperatorDeclarationSyntax o => o.ReturnType == named,
                ConversionOperatorDeclarationSyntax c => c.Type == named,
                BasePropertyDeclarationSyntax p => p.Type == named,
                _ => false,
            };
            if (holds && named is not NullableTypeSyntax && !named.IsVar
                && model.GetTypeInfo(named).Type is INamedTypeSymbol { DeclaringSyntaxReferences.IsEmpty: false } held
                && (held.TypeKind == TypeKind.Interface || held is { TypeKind: TypeKind.Class, IsAbstract: true, IsStatic: false } && !IsReferenceClass(held))
                && !Native(held) && !MemberMarkers.IsStructural(held) && !(named.Parent is ParameterSyntax pinned && MemberMarkers.CppTypeOf(pinned, model) != null)
                && !(named.FirstAncestorOrSelf<MemberDeclarationSyntax>() is { } member && MemberMarkers.IsNativeStub(member, model)))
                throw new TranspileException(
                    $"`{named}` at {named.GetLocation().GetLineSpan()} is {(held.TypeKind == TypeKind.Interface ? "an interface" : "an abstract class")}, "
                    + $"which nothing holds by value: write `{named}?` (docs/byref.md)");
        }

        // a `string` pinned to a C++ type is a C string, which an argument is told to be (CppCodeGenerator.Given) and nothing that reads it here can take
        foreach (var pinned in root.DescendantNodes().OfType<ParameterSyntax>())
            if (model.GetDeclaredSymbol(pinned) is { Type: { SpecialType: SpecialType.System_String } or IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_String } } taken
                && MemberMarkers.CppTypeOf(pinned, model) is { } pin
                && !(pinned.Parent?.Parent is MethodDeclarationSyntax or ConstructorDeclarationSyntax && !pinned.Modifiers.Any(SyntaxKind.ThisKeyword) && taken.RefKind == RefKind.None
                    && (NativeMember(taken.ContainingSymbol) ? taken.Type.SpecialType == SpecialType.System_String || taken.IsParams
                        : taken.ContainingSymbol.IsExtern && taken.Type.SpecialType == SpecialType.System_String)))
                throw new TranspileException(
                    $"`{pinned}` at {pinned.GetLocation().GetLineSpan()} pins a `string` to `{pin}`: a C string is what a `string` parameter of a native stub's or an `extern` "
                    + "method or constructor takes by value, or a stub's `params string[]`, and a string is a view everywhere else (docs/dialect.md)");

        foreach (var node in root.DescendantNodes())
        {
            if (node is not (TypeSyntax or ExpressionSyntax) or IdentifierNameSyntax { IsVar: true }) continue;
            var type = model.GetTypeInfo(node);
            if (Optional(type.Type) || Optional(type.ConvertedType))
                throw new TranspileException(
                    $"`{node}` at {node.GetLocation().GetLineSpan()} {(Optional(type.Type) ? "is" : "is taken as")} a nullable value type - "
                    + "the dialect has none: what a value is emitted as has no room for `null` (docs/dialect.md)");
            if (node.Kind() is SyntaxKind.AddExpression or SyntaxKind.AddAssignmentExpression && type.Type?.SpecialType == SpecialType.System_String
                && model.GetSymbolInfo(node).Symbol is IMethodSymbol { MethodKind: MethodKind.BuiltinOperator } && !model.GetConstantValue(node).HasValue)
                throw new TranspileException(
                    $"`{node}` at {node.GetLocation().GetLineSpan()} joins strings as the program runs - "
                    + "a string is a view of bytes that already stand somewhere, and the joined ones have nowhere to stand (docs/dialect.md)");
        }
        static bool Optional(ITypeSymbol? t) => t?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
    }

    // The nodes of an expression that its value is read from: not what a `nameof` names.
    private static IEnumerable<SyntaxNode> Read(ExpressionSyntax expr)
        => expr.DescendantNodesAndSelf(n => n is not InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } });

    /// <summary>Whether an expression can be written as its value: a C# constant all of whose worth is C#'s to say.</summary>
    public static bool IsValue(ExpressionSyntax expr, SemanticModel model)
        => model.GetConstantValue(expr) is { HasValue: true, Value: not null } && model.GetTypeInfo(expr).Type != null
            && !Read(expr).Any(n => Foreign(n, model));

    /// <summary>A string C# knows whole, which is written as its value wherever it is read: a constant string, or no string at all,
    /// whose worth is C#'s to say - not a native constant, whatever its stub puts in its place.</summary>
    public static bool WholeString(ExpressionSyntax expr, SemanticModel model)
        => model.GetConstantValue(expr) is { HasValue: true, Value: var value } && model.GetTypeInfo(expr) is var info
            && (value is string || value == null && (info.Type ?? info.ConvertedType)?.SpecialType == SpecialType.System_String)
            && !Read(expr).Any(n => Foreign(n, model));

    /// <summary>A reference held through a pointer: `T?`, a reference class, or a type parameter that can only be one.</summary>
    public static bool IsPointer(ITypeSymbol? t)
        => t is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated } || IsReferenceClass(t) || IsReference(t);

    /// <summary>A type parameter constrained to a reference class: its argument is already the pointer.</summary>
    public static bool IsReference(ITypeSymbol? t) => t is ITypeParameterSymbol p && p.ConstraintTypes.Any(IsReferenceClass);

    /// <summary>A view (docs/byref.md): a `ref struct`, or a type parameter that may be one.</summary>
    public static bool IsView(ITypeSymbol? t) => t is { IsRefLikeType: true } or ITypeParameterSymbol { AllowsRefLikeType: true };

    /// <summary>A class or struct held by value: not a pointer, a scalar or an enum.</summary>
    public static bool IsByValueObject(ITypeSymbol t)
        => t.NullableAnnotation != NullableAnnotation.Annotated && t.SpecialType == SpecialType.None
        && t.TypeKind is TypeKind.Class or TypeKind.Struct && !IsReferenceClass(t);

    /// <summary>Whether what is declared with this type is a pointer: `T?`, or a reference class however spelled.</summary>
    public static bool IsPointer(TypeSyntax declared, SemanticModel model)
        => declared is NullableTypeSyntax || IsReferenceClass(model.GetTypeInfo(declared).Type);

    public static TypeSyntax Pointee(TypeSyntax declared) => declared is NullableTypeSyntax n ? n.ElementType : declared;

    /// <summary>The object a pointer points at.</summary>
    public static ITypeSymbol Pointee(ITypeSymbol pointer) => pointer.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
}
