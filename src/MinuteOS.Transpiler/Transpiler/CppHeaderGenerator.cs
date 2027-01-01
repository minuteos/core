using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MinuteOS.Transpiler;

class CppHeaderGenerator
{
    // [Inline] lowers to the backend's always-inline attribute directly (not a
    // macro), so generated headers need no prelude to define it.
    private string AlwaysInline => _options.Backend.AlwaysInline;

    private readonly TranspilerOptions _options;
    private readonly CppTypeMapper _typeMapper;
    private SemanticModel _model;              // current tree's model (swapped when merging partials)
    private readonly SemanticModel _fileModel; // the model of the file being emitted
    private readonly Dictionary<SyntaxTree, SemanticModel> _modelCache = new();
    private readonly StringBuilder _header = new();
    private StringBuilder _body = new();
    // the header's text, in runs of one namespace: a body placed below every type goes back into the namespace of its class
    private readonly List<(string Namespace, StringBuilder Text)> _blocks = new();
    private string _namespace = "";
    // the types this header defines and has not finished, and those it is writing, outermost first
    private readonly HashSet<ISymbol> _unfinished = new(SymbolEqualityComparer.Default);
    private readonly List<ISymbol> _writing = new();
    private readonly HashSet<ISymbol> _held = new(SymbolEqualityComparer.Default);
    // which types the text being written cannot name: a constant of one is written as its value. None, for a body placed below.
    private Func<INamedTypeSymbol, bool>? _unnameable;
    // the constants written so far: text C++ reads in place cannot name one of a class being written that comes later in it
    private readonly HashSet<ISymbol> _declared = new(SymbolEqualityComparer.Default);
    private bool _inPlace;
    private string? _ifDefined;
    private readonly HashSet<string> _includes = new();
    private int _indent;
    private bool _inGenericType;   // emitting a class template: members are header-inline
    private string _outerClasses = "";   // qualification for nested types (Pipe::Iterator)

    public CppHeaderGenerator(TranspilerOptions options, CppTypeMapper typeMapper, SemanticModel model)
    {
        _options = options;
        _typeMapper = typeMapper;
        _model = _fileModel = model;
        _modelCache[model.SyntaxTree] = model;
    }

    // The semantic model for a node's tree (a partial's members may live in another
    // file). Swapping _model also invalidates the cached expression renderer, which
    // binds a model at creation.
    private SemanticModel ModelFor(SyntaxTree tree)
    {
        if (!_modelCache.TryGetValue(tree, out var m))
            _modelCache[tree] = m = _fileModel.Compilation.GetSemanticModel(tree);
        return m;
    }
    private void UseModel(SemanticModel m) { if (!ReferenceEquals(m, _model)) { _model = m; _expr = null; } }

    /// <summary>Source path -> generated header path for every file in the batch,
    /// so references to types ported in other files resolve to their headers.</summary>
    public IReadOnlyDictionary<string, string>? SourceHeaders { get; set; }

    /// <summary>Prints a member's built body (the middle end's IR) for inline
    /// placement in the header - wired by CppEmitter to the implementation
    /// generator's printer, so header and .cpp bodies share the one path. The
    /// skip set names statements whose print moved elsewhere (the constexpr
    /// ctor's init-list hoist).</summary>
    public Func<SyntaxNode, int, IParameterSymbol?, IReadOnlySet<SyntaxNode>?, string>? BuiltBodyRenderer { get; init; }

    /// <summary>A member's IR-derived realization (MiddleEnd.ShapeOf) - the
    /// header declares frame friendship from it.</summary>
    public Func<SyntaxNode, AsyncShape?>? ShapeOf { get; init; }

    // Set while emitting a [Peripheral] subclass view, where an extension method's
    // receiver becomes `this` and is dropped from its parameter list.
    private bool _peripheralView;

    // The receiver parameter of the C# 14 extension block whose member is currently
    // being emitted; prepended to the member's parameter list, which turns the member
    // into a static holder method (the block itself emits nothing).
    private ParameterSyntax? _extensionReceiver;

    /// <summary>The owned-return oracle (MiddleEnd.OwnsReturn) - the header's
    /// inline expression renders consult the same inference the .cpp bodies do
    /// (docs/memory.md Tier 1 slice 5).</summary>
    public Func<IMethodSymbol, bool>? OwnsReturnOracle { get; init; }
    public EscapeOracle? EscapesOracle { get; init; }
    public Func<IMethodSymbol, bool>? QuietOracle { get; init; }

    /// <summary>Whether the program declares an owned slot (MiddleEnd.HasSlots).</summary>
    public bool Slots { get; init; }

    // Partial declarations from other files that merged into a class emitted here;
    // their type references must contribute includes to this header too.
    private readonly List<(SyntaxNode node, SemanticModel model)> _mergedForeign = new();
    private readonly List<(MethodDeclarationSyntax m, SemanticModel model)> _externC = new();

    // [ExternC] is the linker-facing surface: a plain static, non-async,
    // non-generic method with an out-of-line body - anything else has no single
    // flat C symbol to pin.
    private void ValidateExternC(MethodDeclarationSyntax method)
    {
        string? why =
            !HasModifier(method, SyntaxKind.StaticKeyword) ? "must be static"
            : method.Body == null ? "requires a statement body"
            : AsyncClassifier.IsAsync(method, _model) ? "cannot be async"
            : method.TypeParameterList != null || _inGenericType ? "cannot be generic"
            : MemberMarkers.ForcesHeaderBody(method, _model) || MemberMarkers.IsDeferInline(method, _model)
                ? "cannot be [Inline]/[Constexpr]/[DeferInline]"
            : null;
        if (why != null)
            throw new TranspileException(
                $"[ExternC] {method.Identifier.Text} {why} at {method.GetLocation().GetLineSpan()}");
    }

    // Set when a [Packed] split was emitted: the header carries the two-word
    // register-return helpers (self-contained, ODR-guarded across headers).
    private bool _needsPackedHelpers;

    private void EmitPackedHelpers(StringBuilder header)
    {
        header.AppendLine("""
            // Two-word register return without template machinery: one 64-bit scalar
            // on 32-bit targets (AAPCS returns fundamental 64-bit types in r0/r1),
            // the plain word pair on 64-bit (a register pair under SysV/AAPCS64).
            #ifndef MINUTE_PACKED2
            #define MINUTE_PACKED2
            #if UINTPTR_MAX == 0xFFFFFFFFu
            typedef uint64_t __minute_packed2;
            constexpr __minute_packed2 __minute_pack2(uintptr_t w0, uintptr_t w1)
                { return w0 | ((uint64_t)w1 << 32); }
            #else
            struct __minute_packed2 { uintptr_t w0, w1; };
            constexpr __minute_packed2 __minute_pack2(uintptr_t w0, uintptr_t w1)
                { return { w0, w1 }; }
            #endif
            #endif
            """);
        header.AppendLine();
    }

    private void TrackCrossFileIncludes(CompilationUnitSyntax root)
    {
        var self = root.SyntaxTree.FilePath;
        TrackIncludesIn(root, _model, self);
        // type arguments written into a call are named in the C++, as the types they map to
        foreach (var written in root.DescendantNodes().OfType<GenericNameSyntax>().Where(g => _model.GetSymbolInfo(g).Symbol is IMethodSymbol))
            foreach (var argument in written.TypeArgumentList.Arguments)
                if (_model.GetTypeInfo(argument).Type is { } named) _typeMapper.MapType(named, _includes);
        // Members merged in from other-file partials emit into this header, so a
        // cross-file type they reference (e.g. a merged CH() returning TimChannel)
        // needs its header included here, not just in the file it was written in.
        foreach (var (node, model) in _mergedForeign)
            TrackIncludesIn(node, model, self);
    }

    private void TrackIncludesIn(SyntaxNode within, SemanticModel model, string self)
    {
        // a type written in an emitted body is named by its C++, as the type the map gives it
        foreach (var written in within.DescendantNodes().OfType<TypeSyntax>().Where(t => !t.IsVar && t.Ancestors().Any(a => a is BlockSyntax or ArrowExpressionClauseSyntax)
                     && !t.Ancestors().OfType<MemberDeclarationSyntax>().Any(m => MemberMarkers.IsNativeStub(m, model))))
            if (model.GetSymbolInfo(written).Symbol is ITypeSymbol type)
                _typeMapper.MapType(type, _includes);

        // a string is written as the view it is (CppString), whether or not anything names its type
        foreach (var said in within.DescendantNodes(n => n is not AttributeListSyntax && !(n is MemberDeclarationSyntax m && MemberMarkers.IsNativeStub(m, model))).OfType<ExpressionSyntax>())
            if (model.GetTypeInfo(said) is var info && (info.Type ?? info.ConvertedType) is { SpecialType: SpecialType.System_String } view)
                _typeMapper.MapType(view, _includes);

        foreach (var id in within.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var symbol = model.GetSymbolInfo(id).Symbol;

            // [Include] on a referenced native stub names the header it lives in.
            if (MemberMarkers.IncludeOf(symbol) is string native)
                _includes.Add(native);
            // what the type map maps is declared by the header the map names for it
            if (symbol is IMethodSymbol called && _typeMapper.Map.Functions.TryGetValue($"{called.ContainingType.ToDisplayString()}.{called.Name}", out var function))
                TrackInclude(function);

            if (SourceHeaders == null) continue;
            // A plain type reference needs the header declaring that type; an
            // extension call (`x.M()`) references only the method, so pull the header
            // that declares its holder class instead.
            var owner = symbol as INamedTypeSymbol
                ?? (symbol is IMethodSymbol m ? MemberMarkers.ExtensionHolder(m) : null);
            if (owner == null) continue;
            foreach (var r in owner.DeclaringSyntaxReferences)
            {
                var path = r.SyntaxTree.FilePath;
                if (path != self && SourceHeaders.TryGetValue(path, out var h))
                    _includes.Add(h);
            }
        }
    }

    /// <summary>Resolves a type syntax to its symbol and maps it to C++.</summary>
    private string MapType(TypeSyntax syntax)
    {
        // T? on a user class is a pointer (T*); object/string carry their own null
        // representation (void*/Span), so the annotation adds no extra pointer.
        if (syntax is NullableTypeSyntax n && _model.GetTypeInfo(n.ElementType).Type is { IsReferenceType: true, SpecialType: SpecialType.None } pointee)
            return ObjectModel.IsPointer(pointee) ? MapType(n.ElementType) : MapType(n.ElementType) + "*";
        if (syntax is RefTypeSyntax r)
            return MapType(r.Type) + "&";
        var symbol = _model.GetTypeInfo(syntax).Type;
        if (symbol == null || symbol is IErrorTypeSymbol)
            throw new TranspileException(
                $"Could not resolve type '{syntax}' at {syntax.GetLocation().GetLineSpan()}");
        return _typeMapper.MapType(_typeMapper.Written(syntax, symbol), _includes);
    }

    public string Generate(CompilationUnitSyntax root, string baseName)
    {
        _header.Clear();
        _blocks.Clear();
        Open("");
        _includes.Clear();
        _needsPackedHelpers = false;
        _includes.Add("cstdint");
        _includes.Add("cstddef");

        _unfinished.Clear();
        _declared.Clear();
        foreach (var type in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            if (DefinedHere(type) && _model.GetDeclaredSymbol(type) is { } defined) _unfinished.Add(defined);
        var units = Units(root.Members, "").ToList();
        EmitForwardDeclarations(units);
        foreach (var (ns, type) in Ordered(units))
        {
            Open(ns);
            GenerateType(type);
        }
        FlushDeferredInline();
        TrackCrossFileIncludes(root);
        var text = new StringBuilder();
        foreach (var (ns, block) in _blocks)
        {
            if (block.Length == 0) continue;
            if (ns != "") text.AppendLine($"namespace {ns}").AppendLine("{");
            text.Append(block);
            if (ns != "") text.AppendLine("}");
        }
        if (CppCodeGenerator.UsesAbiFloor(text.ToString(), Slots))
            _includes.Add(_options.AsyncAbiInclude);
        if (CppCodeGenerator.UsesEither(text.ToString()))
            _includes.Add(CppCodeGenerator.EitherInclude);

        // Write header
        _header.AppendLine("/*");
        _header.AppendLine($" * {baseName}.h");
        _header.AppendLine(" *");
        _header.AppendLine(" * Auto-generated from C# by minute-cs");
        _header.AppendLine(" */");
        _header.AppendLine();
        _header.AppendLine("#pragma once");
        _header.AppendLine();

        foreach (var inc in _includes.OrderBy(i => i))
        {
            _header.AppendLine($"#include <{inc}>");
        }

        _header.AppendLine();
        if (_needsPackedHelpers)
            EmitPackedHelpers(_header);
        _header.Append(text);

        return _header.ToString();
    }

    // Writing goes on in a namespace: in the block before, when that is the same one.
    private void Open(string ns)
    {
        _namespace = ns;
        if (_blocks.Count > 0 && _blocks[^1].Text.Length == 0) _blocks.RemoveAt(_blocks.Count - 1);
        if (_blocks.Count == 0 || _blocks[^1].Namespace != ns) _blocks.Add((ns, new StringBuilder()));
        _body = _blocks[^1].Text;
    }

    // A type written in parts is defined once, by the header of its primary part.
    private TypeDeclarationSyntax Primary(TypeDeclarationSyntax type) => MemberMarkers.Primary(_model.GetDeclaredSymbol(type)) ?? type;

    private List<ClassDeclarationSyntax> Partials(ClassDeclarationSyntax cls)
        => _model.GetDeclaredSymbol(cls)?.DeclaringSyntaxReferences
            .Select(r => r.GetSyntax()).OfType<ClassDeclarationSyntax>().ToList() ?? new() { cls };

    // Every part's members, each to be read with its own file's model; a part of another file brings that file's includes.
    private List<(MemberDeclarationSyntax m, SemanticModel model, ParameterSyntax? recv)> Members(TypeDeclarationSyntax type)
    {
        var parts = _model.GetDeclaredSymbol(type)?.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<TypeDeclarationSyntax>().ToList() ?? [type];
        foreach (var part in parts.Where(p => p.SyntaxTree != _fileModel.SyntaxTree)) _mergedForeign.Add((part, ModelFor(part.SyntaxTree)));
        return parts.SelectMany(p => p.Members.Select(m => (m, ModelFor(p.SyntaxTree), (ParameterSyntax?)null))).ToList();
    }

    private bool DefinedHere(BaseTypeDeclarationSyntax type)
        => !MemberMarkers.IsNativeStub(type, _model) && (type is not TypeDeclarationSyntax parted || Primary(parted) == parted);

    // The header's top-level types, each with its namespace (C++17 nested form for dotted and nested names).
    private static IEnumerable<(string Namespace, BaseTypeDeclarationSyntax Type)> Units(SyntaxList<MemberDeclarationSyntax> members, string ns)
    {
        foreach (var member in members)
            if (member is BaseNamespaceDeclarationSyntax inner)
                foreach (var unit in Units(inner.Members, (ns == "" ? "" : ns + "::") + inner.Name.ToString().Replace(".", "::")))
                    yield return unit;
            else if (member is BaseTypeDeclarationSyntax type)
                yield return (ns, type);
    }

    // Definitions as written, but each after the types it needs defined first (docs/transpiler-architecture.md, "Where a header's text stands").
    private List<(string Namespace, BaseTypeDeclarationSyntax Type)> Ordered(List<(string Namespace, BaseTypeDeclarationSyntax Type)> units)
    {
        var same = SymbolEqualityComparer.Default;
        // a type written in parts is ordered by its primary part, which defines it
        var here = new Dictionary<ISymbol, int>(same);
        for (int at = 0; at < units.Count; at++)
            if (DefinedHere(units[at].Type)) here.TryAdd(_model.GetDeclaredSymbol(units[at].Type)!, at);
        var needs = here.Keys.ToDictionary(t => t, t => Needs((INamedTypeSymbol)t), same);
        var mentions = here.Keys.ToDictionary(t => t, t => Mentions((INamedTypeSymbol)t, here.Keys), same);
        var fixedPlace = here.Keys.Where(t => Brings((INamedTypeSymbol)t)).ToHashSet(same);
        HashSet<ISymbol> Reached(ISymbol from)
        {
            var seen = new HashSet<ISymbol>(same);
            void Follow(ISymbol t) { foreach (var n in needs[t]) if (here.ContainsKey(n) && seen.Add(n)) Follow(n); }
            Follow(from);
            return seen;
        }
        var reached = here.Keys.ToDictionary(t => t, Reached, same);

        var ordered = new List<(string, BaseTypeDeclarationSyntax)>();
        var (begun, done) = (new HashSet<int>(), new HashSet<int>());
        void Place(int at)
        {
            if (!begun.Add(at)) return;
            if (_model.GetDeclaredSymbol(units[at].Type) is { } type && here.TryGetValue(type, out int first) && first == at)
                foreach (var (needed, other) in here.OrderBy(h => h.Value))
                    // types that need each other stay as written
                    if (reached[type].Contains(needed) && !reached[needed].Contains(type)) Ahead(needed, other);
            ordered.Add(units[at]);
            done.Add(at);
        }
        // A type goes ahead of its place only if it names nothing it passes, and what it names goes first if it can: no need tells all a
        // type rests on, and this is what keeps a header that compiled compiling.
        bool Ahead(ISymbol type, int at)
        {
            if (begun.Contains(at)) return done.Contains(at);
            if (fixedPlace.Contains(type) || mentions[type].Native) return false;
            foreach (var (passed, before) in here.OrderBy(h => h.Value))
                if (before < at && !done.Contains(before) && (fixedPlace.Contains(passed) || mentions[type].Types.Contains(passed) && !Ahead(passed, before))) return false;
            Place(at);
            return true;
        }
        for (int at = 0; at < units.Count; at++) Place(at);
        return ordered;
    }

    // C++ reads a macro and a C name in order, whatever they name: a type that brings one, or nests one that does, keeps its place and nothing passes it.
    private static bool Brings(INamedTypeSymbol type) => type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString()
            is "MinuteOS.Attributes.CppMacroAttribute" or "MinuteOS.Attributes.PeripheralAttribute")
        || type.GetMembers().Any(m => MemberMarkers.ExternCName(m) != null) || type.GetTypeMembers().Any(Brings);

    // C++ reads a class in order: a nested type goes ahead of the first member that declares with it, if it names nothing it passes.
    private List<(MemberDeclarationSyntax m, SemanticModel model, ParameterSyntax? recv)> NestedAhead(
        List<(MemberDeclarationSyntax m, SemanticModel model, ParameterSyntax? recv)> members)
    {
        var writing = _model;
        var ordered = members.ToList();
        // a member declares with the types its declaration writes: not with its bodies, values, sizes and attributes, nor with what a task brings,
        // and not at all where it is not written as declared
        bool Declares(SyntaxNode n) => n is not (BlockSyntax or ArrowExpressionClauseSyntax or AccessorListSyntax or ConstructorInitializerSyntax
            or EqualsValueClauseSyntax or AttributeListSyntax or BracketedArgumentListSyntax or TypeParameterConstraintClauseSyntax)
            && !(n.Parent is MethodDeclarationSyntax { ReturnType: var result } && n == result && AsyncClassifier.IsTask(_model.GetTypeInfo(result).Type))
            && !(n is MemberDeclarationSyntax member && (MemberMarkers.IfDefined(member, _model) != null || MemberMarkers.IsNativeStub(member, _model)
                || member is MethodDeclarationSyntax method && (MemberMarkers.IsExternC(method, _model) || AsyncClassifier.IsIntrinsicDefinition(method, _model, _options))
                || member is BaseTypeDeclarationSyntax type && (MemberMarkers.IsException(type, _model) || _model.GetDeclaredSymbol(type)?.DeclaringSyntaxReferences.Length > 1)))
            && !(n is ParameterSyntax given && MemberMarkers.CppTypeOf(given, _model) != null);
        static bool Body(SyntaxNode n) => n is BlockSyntax or ArrowExpressionClauseSyntax or ConstructorInitializerSyntax
            && n.Parent is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or AccessorDeclarationSyntax;
        // a type written in parts is written where one of them stands: it keeps its place
        static INamedTypeSymbol? Nested((MemberDeclarationSyntax m, SemanticModel model, ParameterSyntax? recv) x)
            => x.m is BaseTypeDeclarationSyntax and not ExtensionBlockDeclarationSyntax
                && x.model.GetDeclaredSymbol(x.m) is INamedTypeSymbol { DeclaringSyntaxReferences.Length: 1 } type ? type : null;
        HashSet<SyntaxNode> done = [];

        bool Ahead((MemberDeclarationSyntax m, SemanticModel model, ParameterSyntax? recv) nested, int to, HashSet<SyntaxNode> begun)
        {
            int at = ordered.IndexOf(nested);
            if (at <= to || done.Contains(nested.m)) return true;
            if (Nested(nested) is not { } type || !begun.Add(nested.m) || Brings(type)) return false;
            var passed = ordered.GetRange(to, at - to);
            if (passed.Any(p => p.m is BaseTypeDeclarationSyntax && p.model.GetDeclaredSymbol(p.m) is INamedTypeSymbol between && Brings(between))) return false;
            int Passed(ISymbol? named) => named == null ? -1
                : passed.FindIndex(p => named.DeclaringSyntaxReferences.Any(r => p.m.SyntaxTree == r.SyntaxTree && p.m.Span.Contains(r.Span)));
            var spelled = passed.SelectMany(p => p.m.DescendantNodesAndSelf().SelectMany(n => n switch
            {
                BaseTypeDeclarationSyntax t => [t.Identifier.Text], MethodDeclarationSyntax f => [f.Identifier.Text], PropertyDeclarationSyntax f => [f.Identifier.Text],
                VariableDeclaratorSyntax f => [f.Identifier.Text], EnumMemberDeclarationSyntax f => [f.Identifier.Text], _ => Array.Empty<string>(),
            })).ToHashSet();
            var first = new HashSet<int>();
            UseModel(nested.model);
            foreach (var n in nested.m.DescendantNodes())
            {
                // what an attribute spells as text may name what is passed
                if (n is AttributeArgumentSyntax { Expression: var text } && _model.GetConstantValue(text).Value is string words
                    && System.Text.RegularExpressions.Regex.Matches(words, @"\w+").Any(word => spelled.Contains(word.Value))) return false;
                if (n is not ExpressionSyntax e) continue;
                var of = Bound(e);
                // where the native side has a say, C++ text stands that nothing here reads
                if (of != null && (MemberMarkers.CppName(of) != null || ObjectModel.Foreign(of, _model.Compilation, chars: false) || ObjectModel.Native(of.ContainingType))) return false;
                // C++ reads a function's body with every class around it complete: a member named there need not be declared yet
                if (of is not ITypeSymbol && Passed(of) is >= 0 and var member && Nested(passed[member]) == null && !n.Ancestors().Any(Body)) return false;
                // a type named anywhere may be one it holds: that one goes first
                foreach (var held in Named(e).Concat(Parts(of as ITypeSymbol ?? of?.ContainingType)))
                {
                    if (Passed(held) is not (>= 0 and var by)) continue;
                    if (Nested(passed[by]) == null) return false;
                    first.Add(by);
                }
            }
            var needed = first.Select(by => passed[by]).ToList();
            if (!needed.All(need => Ahead(need, to, begun))) return false;
            ordered.Remove(nested);
            ordered.Insert(needed.Select(need => ordered.IndexOf(need) + 1).Append(to).Max(), nested);
            done.Add(nested.m);
            return true;
        }

        foreach (var nested in members.Where(x => Nested(x) != null))
        {
            var type = Nested(nested)!;
            int at = ordered.IndexOf(nested);
            int first = ordered.FindIndex(0, at, other =>
            {
                UseModel(other.model);
                return Declares(other.m) && other.m.DescendantNodes(Declares).OfType<TypeSyntax>()
                    .Any(written => Declares(written) && Parts(_model.GetTypeInfo(written).Type).Any(part => SymbolEqualityComparer.Default.Equals(part.OriginalDefinition, type)));
            });
            if (first < 0) continue;
            var asWritten = ordered.ToList();
            done = [];
            if (!Ahead(nested, first, [])) ordered = asWritten;
        }
        UseModel(writing);
        return ordered;
    }

    // Every type of the header that a type's text names in any way, a type spelled as text in an attribute included; and whether it names
    // anything native: what stands for that in C++ is text nothing here reads, so the type may rest on anything.
    private (HashSet<ISymbol> Types, bool Native) Mentions(INamedTypeSymbol type, IEnumerable<ISymbol> here)
    {
        var mentions = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        bool native = false;
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            UseModel(ModelFor(reference.SyntaxTree));
            foreach (var node in reference.GetSyntax().DescendantNodes())
            {
                if (node is AttributeArgumentSyntax { Expression: var spelled } && _model.GetConstantValue(spelled).Value is string text)
                    mentions.UnionWith(here.Where(t => System.Text.RegularExpressions.Regex.IsMatch(text, $@"\b{t.Name}\b")));
                if (node is not ExpressionSyntax named) continue;
                foreach (var mentioned in Named(named))
                {
                    var outer = mentioned;
                    while (outer.ContainingType != null) outer = outer.ContainingType;
                    mentions.Add(outer.OriginalDefinition);
                }
                native |= _model.GetSymbolInfo(named).Symbol is { } of && (MemberMarkers.CppName(of) != null || ObjectModel.Native(of as INamedTypeSymbol ?? of.ContainingType));
            }
        }
        UseModel(_fileModel);
        mentions.Remove(type);
        return (mentions, native);
    }

    // What a type's text cannot be compiled without a definition of, as far as that is plain (docs/transpiler-architecture.md, "Where a header's text stands").
    private HashSet<ISymbol> Needs(INamedTypeSymbol type)
    {
        var needs = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        void Need(INamedTypeSymbol? needed)
        {
            if (needed == null || ObjectModel.Native(needed)) return;
            while (needed.ContainingType != null) needed = needed.ContainingType;
            needs.Add(needed.OriginalDefinition);
        }
        // a written type names an enum, which must be declared, or a type nested in another, which that one's definition declares
        void Declared(ITypeSymbol? written)
        {
            foreach (var part in Parts(written))
                if (part.TypeKind == TypeKind.Enum || part.ContainingType != null) Need(part);
        }
        // what is laid out in the type: a base or a value, and what a class template of those holds of its arguments
        var laid = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        void Laid(INamedTypeSymbol? of)
        {
            Need(of);
            if (of is { IsGenericType: true } && laid.Add(of))
                foreach (var field in of.GetMembers().OfType<IFieldSymbol>())
                    if (!field.IsStatic && field.RefKind == RefKind.None
                        && !field.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MinuteOS.Attributes.IfDefinedAttribute"))
                        Holds(field.Type);
        }
        void Holds(ITypeSymbol? value)
        {
            if (value is INamedTypeSymbol of && ObjectModel.IsByValueObject(of)) Laid(of);
        }

        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            var declared = (BaseTypeDeclarationSyntax)reference.GetSyntax();
            UseModel(ModelFor(declared.SyntaxTree));
            // an exception is declared by a macro and a `[Structural]` interface not at all; a class derives from what its primary part lists
            if (MemberMarkers.IsException(declared, _model) || declared is InterfaceDeclarationSyntax shape && MemberMarkers.IsStructural(shape, _model)) continue;
            if (declared is InterfaceDeclarationSyntax || declared is ClassDeclarationSyntax derived && Primary(derived) == derived)
                foreach (var @base in declared.BaseList?.Types ?? default) Laid(_model.GetTypeInfo(@base.Type).Type as INamedTypeSymbol);
            bool holder = declared is ClassDeclarationSyntax cls && HasModifier(cls, SyntaxKind.StaticKeyword) && MemberMarkers.Peripherals(cls, _model).Any();
            // a body that is written in the class and cannot be placed below
            bool Stays(MemberDeclarationSyntax member) => member switch
            {
                OperatorDeclarationSyntax kept => kept.ExpressionBody != null,
                MethodDeclarationSyntax method => !MemberMarkers.IsDeferInline(method, _model) && (holder || MemberMarkers.IsConstexpr(method, _model)
                    || MemberMarkers.OperatorToken(method, _model) != null && (method.ExpressionBody != null || method.Ancestors().OfType<TypeDeclarationSyntax>().Any(t => t.TypeParameterList != null))),
                ConstructorDeclarationSyntax or IndexerDeclarationSyntax => MemberMarkers.IsConstexpr(member, _model),
                _ => false,
            };
            // a class written `T?`, or a reference class: a struct written `T?` is still a value
            bool Pointer(TypeSyntax written) => _model.GetTypeInfo(written).Type is { IsReferenceType: true } && ObjectModel.IsPointer(written, _model);
            // what the text uses: a member of a type, a type by value, a pointer as its base
            void Uses(SyntaxNode text)
            {
                foreach (var used in text.DescendantNodes(n => n is not AttributeListSyntax && (n is not ExpressionSyntax e || !ExprGen.IsValue(e))).OfType<ExpressionSyntax>())
                {
                    // `var` is whatever initializes it
                    if (ExprGen.IsValue(used) || used is IdentifierNameSyntax { IsVar: true }) continue;
                    var of = _model.GetSymbolInfo(used).Symbol;
                    // a type's name alone is no use by value: a qualifier, a type argument, the `T` of a `T?`; before a native member it is not written at all
                    if (of is ITypeSymbol named)
                    {
                        if (!(used.Parent is MemberAccessExpressionSyntax access && access.Expression == used && ObjectModel.NativeMember(_model.GetSymbolInfo(access).Symbol)))
                            Declared(named);
                        continue;
                    }
                    if (of is IMethodSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol && !ObjectModel.NativeMember(of)) Need(of.ContainingType);
                    var conversion = _model.GetConversion(used);
                    Need(conversion.MethodSymbol?.ContainingType);
                    var (value, handed) = (_model.GetTypeInfo(used).Type, _model.GetTypeInfo(used).ConvertedType);
                    // `object` is no base in C++: a pointer compared with `null` stays what it is
                    if (conversion is { IsImplicit: true, IsReference: true, IsIdentity: false } && handed?.SpecialType == SpecialType.None) Need(value as INamedTypeSymbol);
                    // the pointer model says what an expression is, where its type does not; what is reached through a `ref` is not held
                    if (of is not (IParameterSymbol { RefKind: not RefKind.None } or ILocalSymbol { RefKind: not RefKind.None })
                        && !used.AncestorsAndSelf().TakeWhile(a => a is ExpressionSyntax).Any(a => a.Parent is ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.RefKeyword or (int)SyntaxKind.OutKeyword })
                        && !Held.IsPointer(used, _model))
                        Holds(value);
                }
            }
            void Members(SyntaxList<MemberDeclarationSyntax> members, bool template)
            {
                foreach (var member in members)
                {
                    // not written, or not for sure: a native stub, a gated member, a suspend intrinsic's definition, what an interface does not declare
                    if (MemberMarkers.IsNativeStub(member, _model) || MemberMarkers.IfDefined(member, _model) != null
                        || member is MethodDeclarationSyntax unwritten && AsyncClassifier.IsIntrinsicDefinition(unwritten, _model, _options)
                        || member.Parent is InterfaceDeclarationSyntax && !OfInterface(member))
                        continue;
                    // C++ takes a narrower return for a replacement's only where it sees that class derive from the one replaced
                    if ((_model.GetDeclaredSymbol(member) switch
                        {
                            IMethodSymbol { OverriddenMethod: { } over } by => (by.ReturnType, over.ReturnType),
                            IPropertySymbol { OverriddenProperty: { } over } by => (by.Type, over.Type),
                            _ => default,
                        }) is (INamedTypeSymbol narrowed, { } replaced) && !SymbolEqualityComparer.Default.Equals(narrowed, replaced))
                        Laid(narrowed);
                    if (Stays(member))
                    {
                        Uses(member);
                        // it is defined in the class, so what it takes and gives by value is laid out there
                        var signature = _model.GetDeclaredSymbol(member) as IMethodSymbol;
                        foreach (var parameter in signature?.Parameters ?? [])
                            if (parameter.RefKind is RefKind.None or RefKind.In) Holds(parameter.Type);
                        if (signature is { RefKind: RefKind.None }) Holds(signature.ReturnType);
                    }
                    switch (member)
                    {
                        case TypeDeclarationSyntax nested:
                            // an extension block's receiver is a parameter of each of its members
                            if (nested is ExtensionBlockDeclarationSyntax { ParameterList.Parameters: [{ Type: { } receiver } self] } && MemberMarkers.CppTypeOf(self, _model) == null
                                && nested.Members.Any(m => MemberMarkers.IfDefined(m, _model) == null))
                                Declared(_model.GetTypeInfo(receiver).Type);
                            foreach (var @base in nested.BaseList?.Types ?? default) Laid(_model.GetTypeInfo(@base.Type).Type as INamedTypeSymbol);
                            Members(nested.Members, template || nested.TypeParameterList != null);
                            break;
                        case EnumDeclarationSyntax values:
                            foreach (var value in values.Members.Select(v => v.EqualsValue).OfType<EqualsValueClauseSyntax>()) Uses(value);
                            break;
                        case BaseFieldDeclarationSyntax field:
                            Declared(_model.GetTypeInfo(field.Declaration.Type).Type);
                            foreach (var variable in field.Declaration.Variables)
                            {
                                if (_model.GetDeclaredSymbol(variable) is not IFieldSymbol symbol) continue;
                                // a static's raw storage is sized in the .cpp
                                if (!(InlineMembers.IsRaw(symbol) && symbol.IsStatic)) Need(InlineMembers.CreatedType(symbol));
                                // a static is only declared in its class, unless it is defined there: a constant
                                bool defined = !symbol.IsStatic || symbol.IsConst || MemberMarkers.IsConstexpr(symbol);
                                if (defined && symbol.RefKind == RefKind.None) Holds(symbol.Type);
                                if (defined && variable.Initializer != null) Uses(variable.Initializer);
                            }
                            break;
                        case PropertyDeclarationSyntax property:
                            Declared(_model.GetTypeInfo(property.Type).Type);
                            if (IsAutoProperty(property) && member.Parent is not InterfaceDeclarationSyntax && !Pointer(property.Type)) Holds(_model.GetTypeInfo(property.Type).Type);
                            if (property.Initializer != null) Uses(property.Initializer);
                            break;
                        case BaseMethodDeclarationSyntax or IndexerDeclarationSyntax:
                            if (member is MethodDeclarationSyntax method && !AsyncClassifier.IsAsync(method, _model)) Declared(_model.GetTypeInfo(method.ReturnType).Type);
                            if (member is IndexerDeclarationSyntax indexer) Declared(_model.GetTypeInfo(indexer.Type).Type);
                            var parameters = member is IndexerDeclarationSyntax indexed ? indexed.ParameterList.Parameters : ((BaseMethodDeclarationSyntax)member).ParameterList.Parameters;
                            foreach (var parameter in parameters)
                            {
                                if (parameter.Type != null && MemberMarkers.CppTypeOf(parameter, _model) == null) Declared(_model.GetTypeInfo(parameter.Type).Type);
                                if (parameter.Default != null) Uses(parameter.Default);
                            }
                            break;
                    }
                }
            }
            if (declared is EnumDeclarationSyntax own)
                foreach (var value in own.Members.Select(v => v.EqualsValue).OfType<EqualsValueClauseSyntax>()) Uses(value);
            else
                Members(((TypeDeclarationSyntax)declared).Members, ((TypeDeclarationSyntax)declared).TypeParameterList != null);
        }
        UseModel(_fileModel);
        needs.Remove(type);
        return needs;
    }

    private void GenerateType(BaseTypeDeclarationSyntax type)
    {
        var symbol = _model.GetDeclaredSymbol(type)!;
        _writing.Add(symbol);
        _unnameable = Later;
        switch (type)
        {
            case ClassDeclarationSyntax cls:
                GenerateClass(cls);
                break;

            case StructDeclarationSyntax str:
                GenerateStruct(str);
                break;

            case EnumDeclarationSyntax en:
                GenerateEnum(en);
                break;

            case InterfaceDeclarationSyntax iface:
                GenerateInterface(iface);
                break;
        }
        _writing.RemoveAt(_writing.Count - 1);
        if (DefinedHere(type)) _unfinished.Remove(symbol);
    }

    // Classes reference each other (return types, friends) regardless of the order
    // they are defined in, so every class of the header is forward-declared first, an interface as the class it is.
    private void EmitForwardDeclarations(List<(string Namespace, BaseTypeDeclarationSyntax Type)> units)
    {
        var declared = units.Where(u => u.Type is ClassDeclarationSyntax or StructDeclarationSyntax
                && !MemberMarkers.IsNativeStub(u.Type, _model) && !MemberMarkers.IsException(u.Type, _model)
            || u.Type is InterfaceDeclarationSyntax shape && !MemberMarkers.IsStructural(shape, _model)).ToList();
        if (declared.Count < 2) return;   // nothing can be out of order
        foreach (var (ns, type) in declared)
        {
            if (ns != _namespace)
            {
                if (_body.Length > 0) _body.AppendLine();
                Open(ns);
            }
            // an interface is written as a plain class, whatever type parameters it has
            var template = type is InterfaceDeclarationSyntax ? "" : TemplatePrefix(((TypeDeclarationSyntax)type).TypeParameterList);
            WriteLine($"{template}{(type is StructDeclarationSyntax ? "struct" : "class")} {type.Identifier.Text};");
        }
        _body.AppendLine();
    }

    private void GenerateClass(ClassDeclarationSyntax cls)
    {
        var entered = _model;   // a type nested in a part from another file is written with that file's model, and hands it back
        // A [CppName] type is a native stub - referenced, never emitted.
        if (MemberMarkers.IsNativeStub(cls, _model)) return;

        // A static class of extension methods marked [Peripheral] is a driver: its
        // extension methods on the CMSIS register block become a synthesized
        // layout-compatible subclass (the `_RTC : RTC_TypeDef` idiom, now implicit),
        // plus the accessor macro. The underscore type survives only as this emission.
        if (cls.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword))
            && MemberMarkers.Peripherals(cls, _model).Any())
        {
            GenerateExtensionPeripheral(cls);
            return;
        }

        // [Exception] emits the kernel exception declaration macro.
        if (MemberMarkers.IsException(cls, _model))
        {
            _includes.Add("kernel/kernel.h");
            WriteLine($"DECLARE_EXCEPTION({cls.Identifier.Text});");
            return;
        }

        // Partial class: emit once at the primary declaration (the one with the base
        // clause) and merge every partial's members in - a generated driver type
        // (accessors + generated methods) composes with a hand-written partial's
        // behaviour on one type. Members from another file render with that file's model.
        if (cls != Primary(cls)) return;   // emitted at the primary; skip here
        var partials = Partials(cls);
        var memberSets = partials.Select(d => (decl: d, model: ModelFor(d.SyntaxTree))).ToList();
        foreach (var s in memberSets)
            if (s.decl.SyntaxTree != _fileModel.SyntaxTree)
                _mergedForeign.Add((s.decl, s.model));

        WriteXmlDocComment(cls);

        // Base names go through the type mapper - a raw C# name would leak dotted
        // namespaces, generic arguments, and [CppName] remaps into the base clause.
        var baseClause = BaseClause(cls);

        // A class template: all members are defined inline in the header (a template
        // member cannot be split to the .cpp without explicit instantiation).
        var outerGeneric = _inGenericType;
        _inGenericType = outerGeneric || cls.TypeParameterList != null;
        var tmpl = TemplatePrefix(cls.TypeParameterList);
        var qualifiedName = _outerClasses + cls.Identifier.Text;
        var outerSaved = _outerClasses;
        _outerClasses = qualifiedName + "::";

        // [Peripheral]: the accessor macro precedes the class (as in the originals),
        // so it is available inside the class body too (e.g. GPIO_P(n) in GPIOPort::A).
        // CM_PERIPHERAL comes from lib-arm (via base.h); the class is forward-declared
        // above when the file has several types, so the macro's cast resolves.
        // one accessor per [Peripheral] (repeat it for an indexed driver: TIM1..TIM17
        // all cast to this one nameable reference type), gathered across partials.
        var accessors = memberSets.SelectMany(s => MemberMarkers.Peripherals(s.decl, s.model)).ToList();
        foreach (var (name, @base) in accessors)
        {
            WriteLine($"#undef {name.Split('(')[0]}");
            WriteLine($"#define {name}\tCM_PERIPHERAL({qualifiedName}, {@base})");
        }
        if (accessors.Count > 0) _body.AppendLine();

        WriteLine($"{tmpl}class {cls.Identifier.Text}{baseClause}");
        WriteLine("{");

        // [Union]: the instance data fields overlay each other in an anonymous union,
        // emitted first (private, as in the originals). They are then skipped by the
        // normal access-grouped member emission below.
        HashSet<MemberDeclarationSyntax> unionFields = new();
        if (MemberMarkers.IsUnion(cls, _model))
        {
            // the fields are one member, whatever access each was written with: C#'s public ones are read from outside
            WriteLine("public:");
            _indent++;
            unionFields = EmitUnion(cls);
            _indent--;
        }

        // Group members by access, across all partials (each carries its own model).
        // A C# 14 extension block contributes its members as static holder members
        // with the block's receiver prepended (recv) - see GenerateParameterList.
        var publicMembers = new List<(MemberDeclarationSyntax m, SemanticModel model, ParameterSyntax? recv)>();
        var privateMembers = new List<(MemberDeclarationSyntax m, SemanticModel model, ParameterSyntax? recv)>();

        void Classify(MemberDeclarationSyntax m, SemanticModel model, ParameterSyntax? recv)
        {
            // internal maps to public: C++ has no assembly visibility, and internal
            // members are reachable from the rest of the ported codebase. An extension
            // member with no access modifier is public (unlike a class member).
            if (HasModifier(m, SyntaxKind.PublicKeyword) || HasModifier(m, SyntaxKind.ProtectedKeyword)
                || HasModifier(m, SyntaxKind.InternalKeyword)
                || (recv != null && !HasModifier(m, SyntaxKind.PrivateKeyword)))
                publicMembers.Add((m, model, recv));
            else
                privateMembers.Add((m, model, recv));
        }

        foreach (var (decl, model) in memberSets)
            foreach (var m in decl.Members)
            {
                if (m is ExtensionBlockDeclarationSyntax ext)
                {
                    var recv = ext.ParameterList?.Parameters.FirstOrDefault();
                    foreach (var em in ext.Members) Classify(em, model, recv);
                    continue;
                }
                if (unionFields.Contains(m)) continue;
                Classify(m, model, null);
            }

        // Auto-properties need a private backing field, declared below (not inline with
        // the accessors, which may be public). A [CppName] stub property emits no
        // accessors, so a backing field would be a dead layout-changing member.
        var autoProps = memberSets.SelectMany(s => s.decl.Members.OfType<PropertyDeclarationSyntax>()
            .Where(p => IsAutoProperty(p) && !MemberMarkers.IsNativeStub(p, s.model))
            .Select(p => (p, s.model))).ToList();
        var around = (_layout, _united);
        _layout = Layout(publicMembers.Concat(privateMembers), autoProps);
        _united = unionFields.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables)
            .Select(v => _model.GetDeclaredSymbol(v)).OfType<ISymbol>().ToHashSet(SymbolEqualityComparer.Default);

        if (publicMembers.Count > 0)
        {
            WriteLine("public:");
            _indent++;
            InOrder(publicMembers, x => { UseModel(x.model); _extensionReceiver = x.recv; GenerateClassMember(x.m, qualifiedName); });
            _extensionReceiver = null;
            UseModel(entered);
            _indent--;
        }

        // The collector's tables (docs/gc.md) name a collected class's fields and
        // any class's static collected-pointer slots in their initializers - C#
        // fields default to private, so such a class befriends the table struct.
        if (memberSets.Any(s => s.model.GetDeclaredSymbol(s.decl) is INamedTypeSymbol gt
                && (MemberMarkers.IsCollected(gt)
                    || gt.GetMembers().OfType<IFieldSymbol>().Any(f => f.IsStatic && MemberMarkers.IsCollectedPointer(f.Type)))))
        {
            _indent++;
            WriteLine("friend struct GcTables;");
            _indent--;
        }

        var typeSymbol = memberSets[0].model.GetDeclaredSymbol(memberSets[0].decl) as INamedTypeSymbol;
        EmitOwnedRelease(typeSymbol, qualifiedName);
        // public: the generated minuteos_init() calls it
        if (typeSymbol != null && InlineMembers.HasStatics(typeSymbol))
        {
            WriteLine("public:");
            _indent++;
            WriteLine("static void __cctor();");
            _indent--;
        }

        if (privateMembers.Count > 0 || autoProps.Count > 0)
        {
            _body.AppendLine();
            WriteLine("private:");
            _indent++;
            InOrder(privateMembers, x => { UseModel(x.model); _extensionReceiver = x.recv; GenerateClassMember(x.m, qualifiedName); });
            _extensionReceiver = null;
            foreach (var (prop, model) in autoProps)
            {
                UseModel(model);
                EmitAutoPropBackingField(prop);
            }
            UseModel(entered);
            _indent--;
        }

        var friends = memberSets.SelectMany(s => MemberMarkers.FriendTypes(s.decl, s.model)).ToList();
        if (friends.Count > 0)
        {
            _body.AppendLine();
            _indent++;
            foreach (var f in friends)
                WriteLine($"friend class {f};");
            _indent--;
        }

        WriteLine("};");
        DeclareExternC();

        foreach (var (decl, model) in memberSets) { UseModel(model); EmitTypeMacros(decl); }
        UseModel(entered);
        _body.AppendLine();
        _inGenericType = outerGeneric;
        _outerClasses = outerSaved;
        (_layout, _united) = around;
    }

    // An [ExternC] method is declared after the type it is of: C++ reads the declaration in order.
    private void DeclareExternC()
    {
        if (_externC.Count == 0) return;
        var entered = _model;
        _body.AppendLine();
        foreach (var (m, model) in _externC)
        {
            UseModel(model);
            WriteLine($"extern \"C\" {MapType(m.ReturnType)} {m.Identifier.Text}({GenerateParameterList(m.ParameterList)});");
        }
        UseModel(entered);
        _externC.Clear();
    }

    // Lowers a static [Peripheral] extension holder into the `_NAME : REG_TypeDef`
    // subclass-view idiom: the extension methods on the CMSIS register block become
    // members of a synthesized layout-compatible subclass (their `this T self`
    // receiver rendered as C++ `this`), preceded by the accessor macro binding NAME
    // to that subclass at the base address.
    private void GenerateExtensionPeripheral(ClassDeclarationSyntax cls)
    {
        var methods = cls.Members.OfType<MethodDeclarationSyntax>()
            .Where(m => m.ParameterList.Parameters is [var p0, ..]
                && p0.Modifiers.Any(mod => mod.IsKind(SyntaxKind.ThisKeyword)))
            .ToList();
        if (methods.Count == 0) return;

        var receiverType = MapType(methods[0].ParameterList.Parameters[0].Type!);
        // one synthesized subclass, named after the register block (RTC_TypeDef ->
        // _RTC, I2C_TypeDef -> _I2C); an indexed peripheral points many accessors at it.
        var sub = "_" + (receiverType.EndsWith("_TypeDef") ? receiverType[..^"_TypeDef".Length] : receiverType);

        WriteXmlDocComment(cls);
        foreach (var (name, @base) in MemberMarkers.Peripherals(cls, _model))
        {
            WriteLine($"#undef {name.Split('(')[0]}");
            WriteLine($"#define {name}\tCM_PERIPHERAL({sub}, {@base})");
        }
        _body.AppendLine();
        WriteLine($"class {sub} : public {receiverType}");
        WriteLine("{");
        WriteLine("public:");
        _indent++;
        // In the subclass view the receiver becomes `this`, so its parameter is
        // dropped from each method's signature (elsewhere it stays a real parameter).
        _peripheralView = true;
        foreach (var m in methods) EmitExtensionMethod(m);
        _peripheralView = false;
        _indent--;
        WriteLine("};");
        EmitTypeMacros(cls);
        _body.AppendLine();
    }

    // Emits one extension method as a member of the synthesized subclass: the
    // receiver is dropped from the parameter list (GenerateParameterList skips it)
    // and rendered as `this` in the body.
    private void EmitExtensionMethod(MethodDeclarationSyntax method)
    {
        var ret = MapType(method.ReturnType);
        var parms = GenerateParameterList(method.ParameterList);
        var inlineKw = MemberMarkers.IsInline(method, _model) ? AlwaysInline : "";
        var constexprKw = MemberMarkers.IsConstexpr(method, _model) ? "constexpr " : "";
        var constSuffix = MemberMarkers.IsConst(method, _model) ? " const" : "";
        var head = $"{inlineKw}{constexprKw}{ret} {CppNames.Of(method, _model)}({parms}){constSuffix}";
        var receiver = _model.GetDeclaredSymbol(method.ParameterList.Parameters[0]) as IParameterSymbol;

        WriteXmlDocComment(method);
        if (method.ExpressionBody != null && !ExprGen.OrderMatters(method.ExpressionBody.Expression))
        {
            var g = new CppCodeGenerator(_typeMapper, _model, lineDirectives: false)
                { OwnsReturnOracle = OwnsReturnOracle, EscapesOracle = EscapesOracle, QuietOracle = QuietOracle, AsValue = Unnameable };
            var expr = g.RenderExpression(method.ExpressionBody.Expression, receiver: receiver);
            WriteLine(ret == "void" ? $"{head} {{ {expr}; }}" : $"{head} {{ return {expr}; }}");
        }
        else
        {
            WriteLine(head);
            WriteLine("{");
            _body.Append(BuiltBodyRenderer!(method, _indent + 1, receiver, null));
            WriteLine("}");
        }
    }

    // Emits the [CppMacro(name, body, ifDefined?)] convenience macros declared on a
    // type, each optionally gated on a native macro. Directives sit at column 0.
    private void EmitTypeMacros(MemberDeclarationSyntax type)
    {
        foreach (var (name, body, ifDef) in MemberMarkers.CppMacros(type, _model))
        {
            _body.AppendLine();
            if (ifDef != null) _body.AppendLine($"#if {ifDef}");
            _body.AppendLine($"#define {name}\t{body}");
            if (ifDef != null) _body.AppendLine("#endif");
        }
    }

    // Emits the instance data fields of a [Union] type inside an anonymous union: a
    // contiguous run of [Bitfield] fields becomes an anonymous struct (one alternative
    // holding the packed layout), every other field is a direct alternative overlaying
    // it. Returns the field declarations consumed, so the caller skips them.
    private HashSet<MemberDeclarationSyntax> EmitUnion(TypeDeclarationSyntax type)
    {
        var fields = type.Members.OfType<FieldDeclarationSyntax>()
            .Where(f => !MemberMarkers.IsNativeStub(f, _model)
                && !HasModifier(f, SyntaxKind.StaticKeyword) && !HasModifier(f, SyntaxKind.ConstKeyword))
            .ToList();
        if (fields.Count == 0) return new();

        WriteLine("union");
        WriteLine("{");
        _indent++;
        for (int i = 0; i < fields.Count; )
        {
            if (MemberMarkers.Bitfield(fields[i], _model) is { })
            {
                // pack the contiguous bitfield run into one anonymous struct alternative
                WriteLine("struct");
                WriteLine("{");
                _indent++;
                for (; i < fields.Count && MemberMarkers.Bitfield(fields[i], _model) is { } bits; i++)
                {
                    var t = MapType(fields[i].Declaration.Type);
                    foreach (var v in fields[i].Declaration.Variables)
                        WriteLine($"{t} {v.Identifier.Text} : {bits};");
                }
                _indent--;
                WriteLine("};");
            }
            else
            {
                var t = MapType(fields[i].Declaration.Type);
                WriteLine($"{t} {string.Join(", ", fields[i].Declaration.Variables.Select(v => v.Identifier.Text))};");
                i++;
            }
        }
        _indent--;
        WriteLine("};");
        return fields.Cast<MemberDeclarationSyntax>().ToHashSet();
    }

    private void GenerateStruct(StructDeclarationSyntax str)
    {
        var entered = _model;   // a type nested in a part from another file is written with that file's model, and hands it back
        // A [CppName] type is a native stub - referenced, never emitted.
        if (MemberMarkers.IsNativeStub(str, _model)) return;

        // [Exception] emits the kernel exception declaration macro.
        if (MemberMarkers.IsException(str, _model))
        {
            _includes.Add("kernel/kernel.h");
            WriteLine($"DECLARE_EXCEPTION({str.Identifier.Text});");
            return;
        }

        if (str != Primary(str)) return;
        var members = Members(str);
        WriteXmlDocComment(str);

        // A struct template: all members are defined inline in the header.
        var outerGeneric = _inGenericType;
        _inGenericType = outerGeneric || str.TypeParameterList != null;
        // Thread the enclosing-type qualification so a nested struct's out-of-line
        // members (packed wrappers) name Outer::Inner, and its own nested types
        // resolve - the same discipline GenerateClass follows.
        var qualifiedName = _outerClasses + str.Identifier.Text;
        var outerSaved = _outerClasses;
        _outerClasses = qualifiedName + "::";

        WriteLine($"{TemplatePrefix(str.TypeParameterList)}struct {str.Identifier.Text}");
        WriteLine("{");
        _indent++;

        // C# has a struct's zero value whatever constructors it declares - `default`, `new S()`, a static - and C++ only where the
        // struct can be made of nothing. One it declares for that, and its field initializers, C++ would run there (docs/runs.md, `struct-zero`).
        if (_model.GetDeclaredSymbol(str) is { } made && made.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared).ToList() is { Count: > 0 } written
            && !written.Any(c => c.Parameters.IsEmpty)
            && !made.DeclaringSyntaxReferences.SelectMany(r => r.GetSyntax().ChildNodes()).Any(m => m switch
                {
                    FieldDeclarationSyntax field => !HasModifier(field, SyntaxKind.StaticKeyword) && !HasModifier(field, SyntaxKind.ConstKeyword) && field.Declaration.Variables.Any(v => v.Initializer != null),
                    PropertyDeclarationSyntax property => !HasModifier(property, SyntaxKind.StaticKeyword) && property.Initializer != null,
                    _ => false,
                }))
            WriteLine($"{str.Identifier.Text}() = default;");

        // Auto-property accessors reference their backing field; classes declare
        // these in the private section, a struct declares them below its members.
        var autoProps = members.Where(x => x.m is PropertyDeclarationSyntax prop && IsAutoProperty(prop) && !MemberMarkers.IsNativeStub(prop, x.model))
            .Select(x => ((PropertyDeclarationSyntax)x.m, x.model)).ToList();
        var around = (_layout, _united);
        (_layout, _united) = (Layout(members, autoProps), new HashSet<ISymbol>(SymbolEqualityComparer.Default));

        InOrder(members, x => { UseModel(x.model); GenerateClassMember(x.m, qualifiedName); });

        foreach (var (prop, model) in autoProps)
        {
            UseModel(model);
            EmitAutoPropBackingField(prop);
        }
        UseModel(entered);
        (_layout, _united) = around;

        _indent--;
        WriteLine("};");
        _body.AppendLine();
        _inGenericType = outerGeneric;
        _outerClasses = outerSaved;
        // a class declares what is pending when it closes; a struct that no class is around declares its own, where every caller sees the C name
        if (_outerClasses == "" && _externC.Count > 0)
        {
            var ns = _namespace;
            Open("");
            DeclareExternC();
            _body.AppendLine();
            Open(ns);
        }
    }

    private void GenerateEnum(EnumDeclarationSyntax en)
    {
        // A [CppName] enum is a native stub - referenced, never emitted (the C#
        // declaration mirrors the native values for the compiler's benefit only).
        if (MemberMarkers.IsNativeStub(en, _model)) return;

        WriteXmlDocComment(en);

        var baseType = en.BaseList?.Types.FirstOrDefault();
        var underlying = baseType != null ? $" : {MapType(baseType.Type)}" : "";

        WriteLine($"enum class {en.Identifier.Text}{underlying}");
        WriteLine("{");
        _indent++;

        foreach (var member in en.Members)
        {
            var value = member.EqualsValue != null
                ? $" = {Declared(member.EqualsValue.Value, inPlace: true)}"
                : "";
            WriteLine($"{member.Identifier.Text}{value},");
            _declared.Add(_model.GetDeclaredSymbol(member)!);
        }

        _indent--;
        WriteLine("};");

        EmitTypeMacros(en);
        _body.AppendLine();
    }

    // What a C++ class derives from: a `[Structural]` interface and one of the library are no class there. Base names go through the
    // type mapper - a raw C# name would leak dotted namespaces, generic arguments, and [CppName] remaps into the base clause.
    // Every part's list counts, the primary's first: C# has a type derive from what any of its parts lists.
    private string BaseClause(TypeDeclarationSyntax type)
    {
        var parts = _model.GetDeclaredSymbol(type)?.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<TypeDeclarationSyntax>().ToList() ?? [type];
        var bases = parts.OrderBy(p => p == type ? 0 : 1)
            .SelectMany(p => p.BaseList?.Types.Select(t => (written: t.Type, of: ModelFor(p.SyntaxTree).GetTypeInfo(t.Type).Type!)) ?? [])
            .Where(b => b.of.TypeKind != TypeKind.Interface || !MemberMarkers.IsStructural(b.of) && !ObjectModel.Library(b.of))
            .DistinctBy<(TypeSyntax written, ITypeSymbol of), ISymbol>(b => b.of, SymbolEqualityComparer.Default)
            .Select(b => $"public {_typeMapper.MapObject(_typeMapper.Written(b.written, b.of))}").ToList();
        return bases.Count > 0 ? " : " + string.Join(", ", bases) : "";
    }

    private void GenerateInterface(InterfaceDeclarationSyntax iface)
    {
        var entered = _model;   // a type nested in a part from another file is written with that file's model, and hands it back
        // A [Structural] interface only exists to give the C# compiler the member
        // surface a C++ template duck-types.
        if (iface != Primary(iface) || _model.GetDeclaredSymbol(iface) is { } shape && MemberMarkers.IsStructural(shape)) return;
        var members = Members(iface);

        WriteXmlDocComment(iface);
        WriteLine($"class {iface.Identifier.Text}{BaseClause(iface)}");
        WriteLine("{");
        WriteLine("public:");
        _indent++;

        foreach (var (member, model, _) in members)
        {
            UseModel(model);
            // an interface has no implementation file, where a static's storage, a task's frame and states and a class's members are written
            var needs = member is FieldDeclarationSyntax field && !HasModifier(field, SyntaxKind.ConstKeyword)
                    || member is PropertyDeclarationSyntax auto && HasModifier(auto, SyntaxKind.StaticKeyword) && IsAutoProperty(auto) ? "a static that needs storage"
                : member is MethodDeclarationSyntax { } bodied && !Pure(bodied) && AsyncClassifier.IsAsync(bodied, _model) ? "a task member with a body of its own"
                : member is ClassDeclarationSyntax or StructDeclarationSyntax ? "a class or a struct"
                : null;
            if (needs != null)
                throw new TranspileException(
                    $"`{iface.Identifier.Text}` at {member.GetLocation().GetLineSpan()} declares {needs}, which an interface has no implementation file for: declare it outside");
            if (HasModifier(member, SyntaxKind.StaticKeyword) && HasModifier(member, SyntaxKind.VirtualKeyword))
                throw new TranspileException(
                    $"`{iface.Identifier.Text}` at {member.GetLocation().GetLineSpan()} declares a `static virtual` member, which C++ finds by name in the type argument alone: "
                    + "a type that declares none would have none - make it `static abstract`");
        }
        var name = _outerClasses + iface.Identifier.Text;
        InOrder(members.Where(x => OfInterface(x.m)).ToList(), x => { UseModel(x.model); GenerateClassMember(x.m, name); });
        UseModel(entered);

        _indent--;
        WriteLine("};");
        _body.AppendLine();
    }

    // What of an interface is a member of the C++ class: not a `static abstract` one, which is what a type argument is held to and C++ finds by name.
    private static bool OfInterface(MemberDeclarationSyntax member)
        => member is BasePropertyDeclarationSyntax or MethodDeclarationSyntax or FieldDeclarationSyntax or EnumDeclarationSyntax or InterfaceDeclarationSyntax
            && !(HasModifier(member, SyntaxKind.StaticKeyword) && Pure(member));

    // A member with no body of its own that what derives must give one: `abstract`, or an interface's instance member.
    private static bool Pure(MemberDeclarationSyntax member)
        => HasModifier(member, SyntaxKind.AbstractKeyword) || member.Parent is InterfaceDeclarationSyntax && !HasModifier(member, SyntaxKind.StaticKeyword) && member switch
        {
            MethodDeclarationSyntax method => method.Body == null && method.ExpressionBody == null,
            BasePropertyDeclarationSyntax prop => prop is not (PropertyDeclarationSyntax { ExpressionBody: not null } or IndexerDeclarationSyntax { ExpressionBody: not null })
                && prop.AccessorList?.Accessors.All(a => a.Body == null && a.ExpressionBody == null) != false,
            _ => false,
        };

    // A member that what derives may replace: C++ dispatches to it only where the base says `virtual`.
    private static bool Virtual(MemberDeclarationSyntax member)
        => !HasModifier(member, SyntaxKind.StaticKeyword)
            && (HasModifier(member, SyntaxKind.VirtualKeyword) || HasModifier(member, SyntaxKind.AbstractKeyword) || member.Parent is InterfaceDeclarationSyntax);

    private void GenerateClassMember(MemberDeclarationSyntax member, string className)
    {
        // [IfDefined]: gate the member on a native macro. The directives sit at
        // column 0 (a preprocessor line is not part of the indented member).
        var ifDef = MemberMarkers.IfDefined(member, _model);
        if (ifDef != null) _body.AppendLine($"#if {ifDef}");
        var outer = _ifDefined;
        if (ifDef != null) _ifDefined = outer == null ? ifDef : $"({outer}) && ({ifDef})";
        _unnameable = Later;
        GenerateClassMemberInner(member, className);
        _ifDefined = outer;
        if (ifDef != null) _body.AppendLine("#endif");
    }

    private void GenerateClassMemberInner(MemberDeclarationSyntax member, string className)
    {
        switch (member)
        {
            case FieldDeclarationSyntax field:
                GenerateField(field);
                break;

            case PropertyDeclarationSyntax prop:
                GenerateProperty(prop);
                break;

            case MethodDeclarationSyntax method:
                GenerateMethodDeclaration(method, className);
                break;

            case IndexerDeclarationSyntax indexer:
                GenerateIndexer(indexer);
                break;

            case ConstructorDeclarationSyntax ctor:
                GenerateConstructorDeclaration(ctor, className);
                break;

            case ClassDeclarationSyntax or StructDeclarationSyntax or EnumDeclarationSyntax or InterfaceDeclarationSyntax:
                GenerateType((BaseTypeDeclarationSyntax)member);
                break;

            // A field-like event (`event Action Changed;`) is a delegate-typed field.
            case EventFieldDeclarationSyntax evtField:
                if (!MemberMarkers.IsNativeStub(evtField, _model))
                {
                    _includes.Add("base/Delegate.h");
                    var evtType = MapType(evtField.Declaration.Type);
                    foreach (var v in evtField.Declaration.Variables)
                        WriteLine($"{evtType} {v.Identifier.Text};");
                }
                break;

            case EventDeclarationSyntax evt:
                GenerateEvent(evt);
                break;

            // what BoundNames keeps of an operator that implements one of an interface: a template used with the type finds it
            // C# stores what a step returns, and C++'s own steps its operand
            case OperatorDeclarationSyntax { ExpressionBody.Expression: var step, OperatorToken.Text: "++" or "--", ParameterList.Parameters: [var stepped] } op:
                var (of, x, next) = (MapType(stepped.Type!), stepped.Identifier.Text, TranslateExpression(step));
                WriteLine($"friend {of}& operator{op.OperatorToken.Text}({of}& {x}) {{ return {x} = {next}; }}");
                WriteLine($"friend {of} operator{op.OperatorToken.Text}({of}& {x}, int) {{ {of} was = {x}; {x} = {next}; return was; }}");
                break;

            case OperatorDeclarationSyntax { ExpressionBody.Expression: var forward } op when !op.OperatorToken.IsKind(SyntaxKind.TrueKeyword) && !op.OperatorToken.IsKind(SyntaxKind.FalseKeyword):
                WriteLine($"friend {MapType(op.ReturnType)} operator{op.OperatorToken.Text}({GenerateParameterList(op.ParameterList)}) {{ return {TranslateExpression(forward)}; }}");
                break;
        }
    }

    private void GenerateField(FieldDeclarationSyntax field)
    {
        // A [CppName] field names a native global - referenced, never emitted.
        if (MemberMarkers.IsNativeStub(field, _model)) return;

        // A fixed buffer is an embedded C array: fixed float raw[9] -> float raw[9];
        if (HasModifier(field, SyntaxKind.FixedKeyword))
        {
            var elemType = MapType(field.Declaration.Type);
            foreach (var v in field.Declaration.Variables)
            {
                var written = v.ArgumentList!.Arguments.SelectMany(a => a.Expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>()).ToList();
                bool value = v.ArgumentList.Arguments.Any(a => Names(a.Expression, Incomplete)) || written.Any(n => Undeclared(Bound(n)));
                // the size is written whole, as its names or as its value: a gated constant has its value, what is not C#'s to say has none to write
                if (value && written.FirstOrDefault(n => ObjectModel.Foreign(n, _model, gated: false) || ObjectModel.Foreign(Bound(n), _model.Compilation, gated: false)) is { } foreign)
                    throw new TranspileException(
                        $"The size of `{v.Identifier.Text}` at {v.GetLocation().GetLineSpan()} names what C++ has not declared yet beside `{foreign}`, whose value is not C#'s to write: nothing can stand for it there");
                var size = string.Join(", ", v.ArgumentList.Arguments.Select(a => value
                    && _model.GetDeclaredSymbol(v) is IFieldSymbol { FixedSize: var count } ? count.ToString() : TranslateExpression(a.Expression)));
                WriteLine($"{elemType} {v.Identifier.Text}[{size}];");
            }
            return;
        }

        // An array field with an initializer is a C-style array (tables); the
        // TypedSpan mapping only applies to array-typed parameters/returns.
        var suffix = "";
        var fieldType = field.Declaration.Type;
        if (fieldType is ArrayTypeSyntax arr && field.Declaration.Variables.Any(v => v.Initializer != null))
        {
            fieldType = arr.ElementType;
            suffix = "[]";
        }
        var type = MapType(fieldType);
        // C# volatile passes straight through - MMIO registers in C#-defined
        // blocks and ISR-shared state need the C++ access semantics.
        if (HasModifier(field, SyntaxKind.VolatileKeyword)) type = "volatile " + type;
        bool isStatic = HasModifier(field, SyntaxKind.StaticKeyword);
        // C# `const` (primitives) or [Constexpr] (any literal-type static field, e.g.
        // a token of a struct type) -> a C++ static constexpr data member.
        bool isConstexpr = HasModifier(field, SyntaxKind.ConstKeyword) || MemberMarkers.IsConstexpr(field, _model);

        // A C-array table (`T x[] = {...}`) is legal in-class as `static constexpr`;
        // a non-constexpr *static* one declares here (incomplete array is fine on a
        // static data member) and defines in the .cpp - where [Section]/[Used] land.
        if (suffix == "[]" && !isConstexpr && !isStatic)
            throw new TranspileException(
                $"Array table '{field.Declaration.Variables[0].Identifier}' at " +
                $"{field.GetLocation().GetLineSpan()} must be static (marked [Constexpr] " +
                "for an in-class table, or a plain static for an attributed definition)");

        foreach (var variable in field.Declaration.Variables)
        {
            var init = variable.Initializer != null
                ? $" = {Declared(variable.Initializer.Value, inPlace: isStatic || isConstexpr)}"
                : "";

            var symbol = _model.GetDeclaredSymbol(variable) as IFieldSymbol;
            if (symbol != null) _declared.Add(symbol);
            // a slot is empty before any constructor runs: a member it calls may fill it (docs/handoff.md)
            if (MemberMarkers.IsSlot(symbol)) init = " = NULL";
            if (InlineMembers.CreatedType(symbol) is { } created)
            {
                var obj = _typeMapper.MapObject(created, _includes);
                var name = variable.Identifier.Text;
                if (InlineMembers.IsRaw(symbol)) _includes.Add("new");   // placement new
                // Raw storage is bytes: nothing constructs it implicitly, and a static's (sized in
                // the .cpp) may be declared while its type is incomplete - a class's own instance.
                // mutable: a const member function (a C# getter) still reads it as the pointer it was declared as
                WriteLine(!InlineMembers.IsRaw(symbol) ? $"mutable {obj} {name}{init};"
                    : isStatic ? $"static char {name}[];"
                    : $"alignas({obj}) char {name}[sizeof({obj})];");
                continue;
            }

            var decl = CppCodeGenerator.Declare(type, variable.Identifier.Text) + suffix;
            if (isConstexpr)
                WriteLine($"static constexpr {decl}{init};");
            else if (isStatic && _inGenericType)
                // a class template gets no out-of-line definitions in the .cpp;
                // C++17 inline keeps the definition (and initializer) in-class
                WriteLine($"static inline {decl}{init};");
            else if (isStatic)
                // initializer moves to the out-of-line definition in the .cpp
                WriteLine($"static {decl};");
            else
                WriteLine($"{(symbol != null && MemberMarkers.HandedOutByRef(symbol, _model.Compilation) ? "mutable " : "")}{decl}{init};");
        }
    }

    private void GenerateProperty(PropertyDeclarationSyntax prop)
    {
        // A [CppName] property is a native stub - referenced, never emitted.
        if (MemberMarkers.IsNativeStub(prop, _model)) return;

        var type = MapType(prop.Type);
        // A C# 14 extension property is a static holder getter/setter that takes the
        // block's receiver; like any static member function it cannot be const.
        var recv = _extensionReceiver;
        bool isStatic = HasModifier(prop, SyntaxKind.StaticKeyword) || recv != null;
        // a property is replaced as a method is: `virtual` where the base says so, which C++ needs told to dispatch to what replaces it
        bool replaces = HasModifier(prop, SyntaxKind.OverrideKeyword);
        if (_model.GetDeclaredSymbol(prop) is { ContainingType: { TypeKind: TypeKind.Class } own } declared
            && Bases(own).Concat(own.AllInterfaces).SelectMany(t => t.GetMembers(prop.Identifier.Text)).OfType<IPropertySymbol>()
                .FirstOrDefault(other => !other.IsStatic && (other.IsVirtual || other.IsAbstract || other.IsOverride || other.ContainingType.TypeKind == TypeKind.Interface)
                    && !Replaces(declared, other)) is { } apart)
            throw new TranspileException(
                $"`{prop.Identifier.Text}` at {prop.Identifier.GetLocation().GetLineSpan()} has the name of `{apart.ToDisplayString()}`, which C# keeps apart from it "
                + "and C++ would take it to replace: give one of them another name (docs/dialect.md)");
        // an accessor replaced alone would hide the other, which bears its name in C++: what the base has of the name is brought along
        if (replaces && _model.GetDeclaredSymbol(prop) is { ContainingType.BaseType: { } above } replacing
            && Overridden(replacing).Any(up => replacing.GetMethod == null && up.GetMethod != null || replacing.SetMethod == null && up.SetMethod != null))
            WriteLine($"using {_typeMapper.MapObject(above)}::{prop.Identifier.Text};");
        var staticKw = isStatic ? "static " : Virtual(prop) && !replaces ? "virtual " : "";
        var constKw = isStatic ? "" : " const";
        var overrideKw = replaces ? " override" : "";
        // The receiver, as a leading getter parameter / a setter parameter before value.
        var recvParm = recv is { Type: not null }
            ? CppCodeGenerator.Declare(MemberMarkers.CppTypeOf(recv, _model) ?? MapType(recv.Type), recv.Identifier.Text)
            : "";
        var getParms = recvParm;
        var setParms = recvParm.Length > 0 ? $"{recvParm}, {type} value" : $"{type} value";

        bool below = !IsAutoProperty(prop) && NamesLater(prop);
        if (below) _unnameable = null;
        if (prop.ExpressionBody != null)
        {
            // Expression-bodied property => inline getter
            var expr = TranslateExpression(prop.ExpressionBody.Expression);
            if (below)
            {
                WriteLine($"{staticKw}{type} {prop.Identifier.Text}({getParms}){constKw}{overrideKw};");
                Below($"{Outside(prop, "", type + " ", prop.Identifier.Text, getParms, constKw)} {{ return {expr}; }}");
            }
            else
                WriteLine($"{staticKw}{type} {prop.Identifier.Text}({getParms}){constKw}{overrideKw} {{ return {expr}; }}");
            return;
        }

        if (prop.AccessorList == null) return;

        if (Pure(prop))
        {
            foreach (var accessor in prop.AccessorList.Accessors)
                WriteLine(accessor.IsKind(SyntaxKind.GetAccessorDeclaration)
                    ? $"{staticKw}{type} {prop.Identifier.Text}({getParms}){constKw} = 0;" : $"{staticKw}void {prop.Identifier.Text}({setParms}) = 0;");
            return;
        }

        bool hasGetter = prop.AccessorList.Accessors.Any(a => a.IsKind(SyntaxKind.GetAccessorDeclaration));
        bool hasSetter = prop.AccessorList.Accessors.Any(a => a.Kind() is SyntaxKind.SetAccessorDeclaration or SyntaxKind.InitAccessorDeclaration);

        // Auto-property: accessors over a private backing field (declared in GenerateClass).
        if (IsAutoProperty(prop))
        {
            var fieldName = AutoPropBackingName(prop.Identifier.Text);

            if (hasGetter)
                WriteLine($"{staticKw}{type} {prop.Identifier.Text}({getParms}){constKw}{overrideKw} {{ return {fieldName}; }}");
            if (hasSetter)
                WriteLine($"{staticKw}void {prop.Identifier.Text}({setParms}){overrideKw} {{ {fieldName} = value; }}");
        }
        else
        {
            foreach (var accessor in prop.AccessorList.Accessors)
            {
                var head = accessor.IsKind(SyntaxKind.GetAccessorDeclaration)
                    ? $"{staticKw}{type} {prop.Identifier.Text}({getParms}){constKw}{overrideKw}"
                    : $"{staticKw}void {prop.Identifier.Text}({setParms}){overrideKw}";
                bool isGet = accessor.IsKind(SyntaxKind.GetAccessorDeclaration);
                var outside = below
                    ? isGet ? Outside(prop, "", type + " ", prop.Identifier.Text, getParms, constKw) : Outside(prop, "", "void ", prop.Identifier.Text, setParms)
                    : null;

                if (accessor.ExpressionBody != null)
                {
                    var expr = TranslateExpression(accessor.ExpressionBody.Expression);
                    var one = isGet ? $"{{ return {expr}; }}" : $"{{ {expr}; }}";
                    if (outside == null) WriteLine($"{head} {one}");
                    else
                    {
                        WriteLine($"{head};");
                        Below($"{outside} {one}");
                    }
                }
                else if (accessor.Body is { } body)
                {
                    // A statement-bodied accessor is defined out-of-line in the .cpp -
                    // except in a class template or an extension block, where it must be
                    // inline in the header (the definition can never be emitted out of
                    // line). The setter declaration also keeps `static` (H4).
                    if (!_inGenericType && recv == null && prop.Parent is not InterfaceDeclarationSyntax) WriteLine($"{head};");
                    else if (outside == null) EmitInlineBody(head, accessor);
                    else
                    {
                        WriteLine($"{head};");
                        Below(outside + Built(accessor));
                    }
                }
                else
                {
                    WriteLine($"{head};");
                }
            }
        }
    }

    private static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol type)
    {
        for (var up = type.BaseType; up != null; up = up.BaseType) yield return up;
    }

    // Whether C# has a property stand for another: one it overrides, however far up, or an interface's that it - or what it overrides -
    // implements for the class that lists the interface.
    private static bool Replaces(IPropertySymbol declared, IPropertySymbol other)
    {
        bool Is(ISymbol? target) => target != null && !declared.IsStatic && Overridden(declared).Prepend(declared)
            .Any(up => SymbolEqualityComparer.Default.Equals(up.OriginalDefinition, target.OriginalDefinition));
        return Is(other) || other.ContainingType.TypeKind == TypeKind.Interface
            && Bases(declared.ContainingType).Prepend(declared.ContainingType).Any(lists => Is(lists.FindImplementationForInterfaceMember(other)));
    }

    private void GenerateMethodDeclaration(MethodDeclarationSyntax method, string className)
    {
        // A suspend-intrinsic definition or a [CppName]/[AsyncOnce] stub is a
        // native primitive - not emitted.
        if (AsyncClassifier.IsIntrinsicDefinition(method, _model, _options)
            || MemberMarkers.IsNativeStub(method, _model))
            return;

        // [ExternC] leaves the class: declared after it at namespace scope
        // (extern "C" is illegal on a member), defined free in the .cpp.
        if (MemberMarkers.IsExternC(method, _model))
        {
            ValidateExternC(method);
            _externC.Add((method, _model));
            return;
        }

        // [Operator("op")] escape hatch: emit the static method as a friend operator.
        if (MemberMarkers.OperatorToken(method, _model) is string op)
        {
            EmitFriendOperator(method, op);
            return;
        }

        var ret = MapType(method.ReturnType);
        var parms = GenerateParameterList(method.ParameterList);
        // An extension-block member is a static holder method (receiver = first param).
        bool isStatic = HasModifier(method, SyntaxKind.StaticKeyword) || _extensionReceiver != null;
        bool isVirtual = Virtual(method);
        bool isOverride = HasModifier(method, SyntaxKind.OverrideKeyword);
        if ((isVirtual || isOverride) && method.TypeParameterList != null)
            throw new TranspileException(
                $"`{method.Identifier.Text}` at {method.Identifier.GetLocation().GetLineSpan()} is generic and can be replaced, and C++ has no virtual template: "
                + "make the class generic, or the method one that is not replaced");
        bool isAsync = AsyncClassifier.IsAsync(method, _model);

        var prefix = "";
        if (isStatic) prefix += "static ";
        if (isVirtual && !isOverride) prefix += "virtual ";
        if (isAsync)
        {
            _includes.Add(_options.AsyncAbiInclude);
        }

        var suffix = "";
        if (MemberMarkers.IsConst(method, _model)) suffix += " const";
        if (isOverride) suffix += " override";

        WriteXmlDocComment(method);

        // Async methods present the direct-resume ABI: async_res_t M(_drState __ret,
        // void* __retf, args). The linkage pair is the caller's resume state and
        // frame - a return address the method completes into; arguments are
        // evaluated once. The state functions are statics of a file-local frame
        // struct generated in the .cpp. See docs/async-lowering.
        if (isAsync)
        {
            var n = CppNames.Of(method, _model);
            var asyncParams = string.IsNullOrEmpty(parms) ? "" : $", {parms}";
            var prefixAsync = isStatic ? "static " : (isVirtual && !isOverride ? "virtual " : "");
            var pureSuffix = Pure(method) ? " = 0" : "";
            // the signature types (_drState, async_res_t) come from the ABI floor
            _includes.Add(_options.AsyncAbiInclude);
            WriteLine($"{prefixAsync}async_res_t {n}(_drState __ret, void* __retf{asyncParams}){suffix}{pureSuffix};");
            // A frameless async method (no-suspend / tail-suspend / forward) has no
            // frame struct; a framed one befriends it so the static state bodies
            // reach this class's private members - a [Worker] befriends its wcb.
            if (pureSuffix == "" && MemberMarkers.IsWorker(method, _model))
                WriteLine($"friend struct __wk_{className.Replace("::", "_")}_{n};");
            else if (pureSuffix == "" && ShapeOf!(method) == AsyncShape.Framed)
                WriteLine($"friend struct __frame_{className.Replace("::", "_")}_{n};");
        }
        else
        {
            // [Inline]/[Constexpr] add a marker; a generic method gets a template
            // prefix. Both force the definition (with body) into the header.
            var inlineKw = MemberMarkers.IsInline(method, _model) ? AlwaysInline : "";
            var constexprKw = MemberMarkers.IsConstexpr(method, _model) ? "constexpr " : "";
            var tmpl = TemplatePrefix(method.TypeParameterList);
            var head = $"{tmpl}{inlineKw}{prefix}{constexprKw}{ret} {CppNames.Of(method, _model)}({parms}){suffix}";
            bool isGeneric = method.TypeParameterList != null;
            // a one-line body whose operands need an order prints as statements, from its built IR
            var oneLine = method.ExpressionBody?.Expression
                ?? (MemberMarkers.IsInlinableBody(method, _model) ? ((ReturnStatementSyntax)method.Body!.Statements[0]).Expression : null);
            bool statements = oneLine != null && ExprGen.OrderMatters(oneLine);

            // [DeferInline]: declare in-class, define below every type (a later sibling
            // it dereferences is complete only there), always-inline. A body that names a later type goes there by itself.
            bool always = MemberMarkers.IsDeferInline(method, _model);
            // a template's body cannot be split from it, and an interface has no implementation file for its default bodies
            bool noFile = isGeneric || _inGenericType || method.Parent is InterfaceDeclarationSyntax;
            bool inHeader = !Pure(method)
                && (method.ExpressionBody != null || MemberMarkers.IsEmptyBody(method, _model) || noFile
                    || MemberMarkers.ForcesHeaderBody(method, _model)
                    || (MemberMarkers.IsInlinableBody(method, _model) && PackedReturnWords(method) == null));
            if (always || (inHeader && constexprKw == "" && NamesLater(method)))
            {
                _unnameable = null;
                WriteLine($"{tmpl}{prefix}{ret} {CppNames.Of(method, _model)}({parms}){suffix};");
                var body = oneLine != null && !statements
                    ? (ret == "void" ? $"{{ {TranslateExpression(oneLine)}; }}" : $"{{ return {TranslateExpression(oneLine)}; }}")
                    : Built(method);
                // `override` is the declaration's to say, and so is a default value
                Below($"{Outside(method, tmpl + (always ? AlwaysInline : inlineKw), ret + " ", CppNames.Of(method, _model), GenerateParameterList(method.ParameterList, defaults: false), MemberMarkers.IsConst(method, _model) ? " const" : "")} {body}");
                return;
            }

            if (Pure(method))
            {
                WriteLine($"{head} = 0;");
            }
            else if (method.ExpressionBody != null && !statements)
            {
                var expr = TranslateExpression(method.ExpressionBody.Expression);
                WriteLine(ret == "void" ? $"{head} {{ {expr}; }}" : $"{head} {{ return {expr}; }}");
            }
            else if (MemberMarkers.IsEmptyBody(method, _model))
            {
                WriteLine($"{head} {{ }}");
            }
            else if (noFile || MemberMarkers.ForcesHeaderBody(method, _model) || statements)
            {
                EmitInlineBody(head, method);
            }
            else if (PackedReturnWords(method) is int words)
            {
                // The packed split: a private out-of-line impl returns the two-word
                // register scalar (no sret; works on the incomplete type), and the
                // public wrapper unpacks inline. The wrapper body is deferred below
                // every type, where T is complete. Emission is
                // self-contained - the register encoding is emitted (see
                // EmitPackedHelpers), not pulled from a support header. Width is
                // validated in PackedReturnWords, so `words` is 2 here.
                _needsPackedHelpers = true;
                var n = CppNames.Of(method, _model);
                var constPart = MemberMarkers.IsConst(method, _model) ? " const" : "";
                var staticKw = isStatic ? "static " : "";
                // The wrapper forwards every parameter to the impl - including an
                // extension block's receiver, which is the prepended first parameter.
                var forwarded = method.ParameterList.Parameters.Select(p => p.Identifier.Text);
                if (_extensionReceiver != null) forwarded = forwarded.Prepend(_extensionReceiver.Identifier.Text);
                var argNames = string.Join(", ", forwarded);
                WriteLine($"{staticKw}{AlwaysInline}{ret} {n}({parms}){constPart};");
                WriteLine($"{staticKw}__minute_packed2 _{n}_impl({parms}){constPart};   // transpiler-internal");
                Below($"{AlwaysInline}{ret} {className}::{n}({parms}){constPart} "
                    + $"{{ auto __p = _{n}_impl({argNames}); {ret} __v; __builtin_memcpy(&__v, &__p, sizeof __v); return __v; }}");
            }
            else if (MemberMarkers.IsInlinableBody(method, _model))
            {
                // A single `return <expr>;` is an arrow body in disguise: emit it
                // inline in the header so it inlines into callers, instead of emitting
                // one out-of-line copy per .cpp.
                var re = ((ReturnStatementSyntax)method.Body!.Statements[0]).Expression!;
                WriteLine($"{head} {{ return {TranslateExpression(re)}; }}");
            }
            else
            {
                // A plain statement body goes to the .cpp (the full translator).
                WriteLine($"{head};");
            }
        }
    }

    // A statement-bodied method returning a by-value [Packed] class (a pointer
    // return T?* is just a word and needs no packing); an unsupported width
    // fails loud with its source location.
    private int? PackedReturnWords(MethodDeclarationSyntax method)
        => MemberMarkers.ValidatedPackedWords(method, _model);

    // Out-of-class inline definitions emitted once every type of the header is
    // complete (packed unpack wrappers need sizeof of later-defined types).
    private readonly List<(string Namespace, string Text)> _deferredInline = new();

    private void Below(string definition)
        => _deferredInline.Add((_namespace, _ifDefined == null ? definition : $"#if {_ifDefined}\n{definition}\n#endif"));

    // Whether a member names a type this header defines further down: it is incomplete in the class (docs/shapes.md, `declaration-order`).
    private bool NamesLater(SyntaxNode member)
        => _extensionReceiver?.Type is { } receiver && Names(receiver, Later) || Names(member, Later);

    // A body in its class sees every type around it complete, and what they nest.
    private bool Later(INamedTypeSymbol type)
    {
        while (type.ContainingType != null) type = type.ContainingType;
        return _unfinished.Contains(type.OriginalDefinition) && !SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, _writing[0]);
    }

    // What a class declares sees complete only what was finished before it.
    private bool Incomplete(INamedTypeSymbol type)
        => (_unfinished.Contains(type.OriginalDefinition) || Kept(type.OriginalDefinition)) && !_writing.Contains(type.OriginalDefinition, SymbolEqualityComparer.Default);

    private bool Kept(INamedTypeSymbol? type) => type != null && (_held.Contains(type) || Kept(type.ContainingType));

    // A nested type written ahead of its place stays unfinished to the members it passed: they are written as they were, so that
    // a move reorders a class's text and rewrites none of it.
    private void InOrder(List<(MemberDeclarationSyntax m, SemanticModel model, ParameterSyntax? recv)> members,
        Action<(MemberDeclarationSyntax m, SemanticModel model, ParameterSyntax? recv)> write)
    {
        var ordered = NestedAhead(members);
        var place = ordered.Select(x => members.IndexOf(x)).ToList();
        for (int at = 0; at < ordered.Count; at++)
        {
            var ahead = Enumerable.Range(0, at).Where(early => place[early] > place[at])
                .Select(early => ordered[early].model.GetDeclaredSymbol(ordered[early].m)).OfType<ISymbol>().ToList();
            _held.UnionWith(ahead);
            write(ordered[at]);
            _held.ExceptWith(ahead);
        }
    }

    // The model binds no constant in a fixed buffer's size: a name there is bound as if written in its place, and the field's symbol has the value.
    private ISymbol? Bound(ExpressionSyntax named)
        => _model.GetSymbolInfo(named).Symbol ?? (named.Ancestors().Any(a => a is BracketedArgumentListSyntax { Parent: VariableDeclaratorSyntax })
            ? _model.GetSpeculativeSymbolInfo(named.SpanStart, named, SpeculativeBindingOption.BindAsExpression).Symbol : null);

    private bool Names(SyntaxNode written, Func<INamedTypeSymbol, bool> such)
        => written.DescendantNodesAndSelf().OfType<ExpressionSyntax>().Any(e => Named(e).Any(such));

    // The types an expression names: those of what it is, of what it calls or reads, and the ones around and inside them.
    private IEnumerable<INamedTypeSymbol> Named(ExpressionSyntax node)
    {
        var symbol = _model.GetSymbolInfo(node).Symbol;
        var type = _model.GetTypeInfo(node);
        return Parts(symbol as ITypeSymbol ?? symbol?.ContainingType).Concat(Parts(type.Type)).Concat(Parts(type.ConvertedType))
            .Concat(Parts(_model.GetConversion(node).MethodSymbol?.ContainingType));
    }

    private static IEnumerable<INamedTypeSymbol> Parts(ITypeSymbol? type) => type switch
    {
        IArrayTypeSymbol array => Parts(array.ElementType),
        IPointerTypeSymbol pointer => Parts(pointer.PointedAtType),
        INamedTypeSymbol named => named.TypeArguments.SelectMany(Parts).Concat(Parts(named.ContainingType)).Append(named),
        _ => [],
    };

    internal bool Unnameable(ExpressionSyntax written)
        => _unnameable is { } such && Names(written, such) || _inPlace && written.DescendantNodesAndSelf().Any(n => Undeclared(_model.GetSymbolInfo(n).Symbol));

    private bool Undeclared(ISymbol? constant)
        => constant is IFieldSymbol { IsConst: true } && !ObjectModel.NativeMember(constant) && _writing.Contains(constant.ContainingType.OriginalDefinition, SymbolEqualityComparer.Default)
            && !_declared.Contains(constant.OriginalDefinition);

    // What a class declares cannot move below the types it names. C++ reads an instance field's initial value and a default
    // argument with the class complete, as it reads a body; a constant's value, a static's, an enum member's it reads in place.
    private string Declared(ExpressionSyntax value, bool inPlace)
    {
        var outer = (_unnameable, _inPlace);
        (_unnameable, _inPlace) = (inPlace ? Incomplete : Later, inPlace);
        var text = TranslateExpression(value);
        (_unnameable, _inPlace) = outer;
        return text;
    }

    // What a member's definition outside its class starts with, and is qualified by: `template<typename T> `, `Outer<T>::In`.
    private static (string Templates, string Name) Outside(INamedTypeSymbol type)
    {
        var (templates, name) = type.ContainingType is { } outer ? Outside(outer) : ("", "");
        var own = type.TypeParameters.Select(p => p.Name).ToList();
        if (own.Count > 0) templates += $"template<{string.Join(", ", own.Select(p => $"typename {p}"))}> ";
        return (templates, (name == "" ? "" : name + "::") + type.Name + (own.Count > 0 ? $"<{string.Join(", ", own)}>" : ""));
    }

    // The head of a member's definition below the types: `inline int Outer::In::F(int x) const`.
    private string Outside(SyntaxNode member, string mark, string ret, string name, string parms, string suffix = "")
    {
        var (templates, type) = Outside(_model.GetDeclaredSymbol(member.Ancestors().OfType<TypeDeclarationSyntax>().First(t => t is not ExtensionBlockDeclarationSyntax))!);
        mark = templates + (mark == "" ? "inline " : mark);
        // a class template's own names, as its members write them, mean something only once the class is named
        return templates != "" && ret != "" ? $"{mark}auto {type}::{name}({parms}){suffix} -> {ret.TrimEnd()}" : $"{mark}{ret}{type}::{name}({parms}){suffix}";
    }

    // A body of statements, as a definition below the types carries it.
    private string Built(SyntaxNode member, IReadOnlySet<SyntaxNode>? skip = null)
        => "\n{\n" + BuiltBodyRenderer!(member, 0, null, skip) + "}";

    // The Tier-1 teardown of a type carrying [Owned] fields (docs/memory.md):
    // its members are its own to name - C# fields default to private, and a
    // consumer in another class could not reach them - so the class carries
    // the release and a consumer's exit is one call. __drop frees the members
    // (its own, then the base chain's through the base's __drop), descending
    // into an inline member whose type needs a drop of its own; __release
    // drops and returns the object's own block. Pools are per exact type, which
    // the receipt type pin guarantees a consumer holds. __drop is defined after
    // every type in the header: a member's type may be declared further down,
    // and both its pool and its own __release need it complete.
    private void EmitOwnedRelease(INamedTypeSymbol? type, string qualifiedName)
    {
        if (type == null || !MemberMarkers.NeedsDrop(type)) return;
        var name = SimpleName(qualifiedName);
        WriteLine("public:");
        _indent++;
        WriteLine($"static void __drop({name}* p);");
        WriteLine($"static void __release({name}* p) {{ __drop(p); ::MemPoolGet<{name}>()->Free(p); }}");
        _indent--;

        var frees = new List<string>();
        foreach (var f in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (MemberMarkers.InlineNeedsDrop(f))
            {
                var obj = _typeMapper.MapObject(InlineMembers.CreatedType(f)!);
                frees.Add($"{obj}::__drop({(InlineMembers.IsRaw(f) ? $"({obj}*)" : "&")}p->{f.Name});");
            }
            if (!MemberMarkers.IsOwnedField(f)) continue;
            var elem = ObjectModel.Pointee(f.Type);
            var mapped = _typeMapper.MapObject(elem);
            frees.Add((MemberMarkers.IsSlot(f) ? $"if (p->{f.Name}) " : "") + (MemberMarkers.NeedsDrop(elem)
                ? $"{mapped}::__release(p->{f.Name});"
                : $"::MemPoolGet<{mapped}>()->Free(p->{f.Name});"));
        }
        if (MemberMarkers.NeedsDrop(type.BaseType))
            frees.Add($"{_typeMapper.MapObject(type.BaseType!)}::__drop(p);");
        Below($"inline void {qualifiedName}::__drop({name}* p) {{ {string.Join(" ", frees)} }}");
    }

    private void FlushDeferredInline()
    {
        bool first = true;
        foreach (var (ns, definition) in _deferredInline)
        {
            if (first || ns != _namespace)
            {
                Open(ns);
                _body.AppendLine();
            }
            first = false;
            WriteLine(definition);
        }
        _deferredInline.Clear();
    }

    // A C# type-parameter list -> a C++ template prefix (constraints are dropped;
    // gnu++17 has no concepts).
    private static string TemplatePrefix(TypeParameterListSyntax? tps)
        => tps == null ? "" : $"template<{string.Join(", ", tps.Parameters.Select(p => $"typename {p.Identifier.Text}"))}> ";

    // Emits a complete member definition with its body inside the class - the
    // body prints from the member's built IR (the one path; header placement).
    private void EmitInlineBody(string head, SyntaxNode member, IReadOnlySet<SyntaxNode>? skip = null)
    {
        WriteLine(head);
        WriteLine("{");
        _body.Append(BuiltBodyRenderer!(member, _indent + 1, null, skip));
        WriteLine("}");
    }

    private void GenerateConstructorDeclaration(ConstructorDeclarationSyntax ctor, string className)
    {
        if (HasModifier(ctor, SyntaxKind.StaticKeyword))
            throw new TranspileException(
                $"static constructor at {ctor.GetLocation().GetLineSpan()} is not supported - the image runs none: "
                + "initialize the statics from an [Init] method, or declare a static inline member (docs/dialect.md)");
        var parms = GenerateParameterList(ctor.ParameterList);
        // [Inline]/[Constexpr] add a marker and force the body into the header.
        var inlineKw = MemberMarkers.IsInline(ctor, _model) ? AlwaysInline : "";
        var constexprKw = MemberMarkers.IsConstexpr(ctor, _model) ? "constexpr " : "";
        if (CppConstructors.Tag(_model.GetDeclaredSymbol(ctor)) is { } tag)
        {
            WriteLine($"struct {tag} {{ }};");
            parms = $"{tag}, {parms}";
            // where C++ constructs with nothing - a member, a base - C# would have called this one
            if (CppConstructors.StandsForNone(_model.GetDeclaredSymbol(ctor)!))
                WriteLine($"{constexprKw}{SimpleName(className)}() : {SimpleName(className)}({tag}()) {{ }}");
        }
        bool one = ctor.ExpressionBody != null || MemberMarkers.IsEmptyBody(ctor, _model);
        bool below = constexprKw == "" && (one || _inGenericType || MemberMarkers.ForcesHeaderBody(ctor, _model)) && NamesLater(ctor);
        // ahead of the initializer, which goes where the body goes
        if (below) _unnameable = null;
        var init = ctor.Initializer != null ? GenerateConstructorInitializer(ctor.Initializer, className) : "";
        // C++ converts through a constructor by itself - a pointer, as `bool` - where C# converts nothing (docs/dialect.md)
        var explicitKw = ctor.ParameterList.Parameters.Count > 0 ? "explicit " : "";
        var sig = $"{inlineKw}{constexprKw}{explicitKw}{SimpleName(className)}({parms})";

        if (below)
        {
            WriteLine($"{explicitKw}{SimpleName(className)}({parms});");
            var tagged = CppConstructors.Tag(_model.GetDeclaredSymbol(ctor)) is { } t ? $"{t}, " : "";
            var outside = Outside(ctor, inlineKw, "", SimpleName(className), tagged + GenerateParameterList(ctor.ParameterList, defaults: false)) + init;
            Below(!one ? outside + Built(ctor)
                : $"{outside} {{ {(ctor.ExpressionBody != null ? TranslateExpression(ctor.ExpressionBody.Expression) + ";" : "")} }}");
        }
        else if (constexprKw != "")
        {
            EmitConstexprConstructor(sig, init, ctor);
        }
        else if (one)
        {
            var bodyStr = ctor.ExpressionBody != null ? TranslateExpression(ctor.ExpressionBody.Expression) + ";" : "";
            WriteLine($"{sig}{init} {{ {bodyStr} }}");
        }
        else if (_inGenericType || MemberMarkers.ForcesHeaderBody(ctor, _model))
        {
            EmitInlineBody($"{sig}{init}", ctor);
        }
        else
        {
            WriteLine($"{explicitKw}{SimpleName(className)}({parms});");
        }
    }

    // The data members the type being written declares, in the order it declares them: the order C++ initializes them in.
    // A `[Union]` type's fields are one member ahead of them.
    private List<ISymbol> _layout = [];
    private HashSet<ISymbol> _united = new(SymbolEqualityComparer.Default);

    // The in-class order moves only nested types, so the lists as written are the order of the data.
    private static List<ISymbol> Layout(IEnumerable<(MemberDeclarationSyntax m, SemanticModel model, ParameterSyntax? recv)> written,
        IEnumerable<(PropertyDeclarationSyntax p, SemanticModel model)> backed)
        => written.SelectMany(x => x.m is BaseFieldDeclarationSyntax field && !MemberMarkers.IsNativeStub(field, x.model)
                ? field.Declaration.Variables.Select(v => x.model.GetDeclaredSymbol(v)) : [])
            .Concat(backed.Select(b => (ISymbol?)b.model.GetDeclaredSymbol(b.p)))
            .Where(m => m is { IsStatic: false } and not IFieldSymbol { IsConst: true }).Select(m => m!).ToList();

    private int Laid(ISymbol? member) => _layout.FindIndex(m => SymbolEqualityComparer.Default.Equals(m, member));

    // A member with a value of its own, a `ref`, a slot, an inline object or a gated field is not C++'s to start empty.
    private bool StartsEmpty(ISymbol member) => member.DeclaringSyntaxReferences is [var at] && at.GetSyntax() switch
    {
        VariableDeclaratorSyntax { Initializer: null, Parent.Parent: BaseFieldDeclarationSyntax declared }
            => member is not IFieldSymbol field || field.RefKind == RefKind.None && !MemberMarkers.IsSlot(field) && InlineMembers.CreatedType(field) == null
                && MemberMarkers.IfDefined(declared, ModelFor(at.SyntaxTree)) == null,
        PropertyDeclarationSyntax { Initializer: null } => true,
        _ => false,
    };

    // C++17 wants every member of a constexpr constructor initialized ahead of its body, and initializes them in the order the class
    // declares them. The constructor's leading stores are the initializers while that is the order they run in - only the leading run, as
    // an initializer is evaluated before the body - and a member they do not reach starts empty, which the body may then store to.
    // Nothing stands beside a delegation: the constructor it names initializes.
    private void EmitConstexprConstructor(string sig, string baseInit, ConstructorDeclarationSyntax ctor)
    {
        var inits = new List<string>();
        if (!string.IsNullOrEmpty(baseInit))
            inits.Add(baseInit[(baseInit.IndexOf(':') + 1)..].Trim());   // " : Base(x)" -> "Base(x)"

        var hoisted = new HashSet<SyntaxNode>();
        if (ctor.Initializer?.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword) != true)
        {
            var of = _model.GetDeclaredSymbol(ctor)!.ContainingType;
            // the union is initialized by its first store, ahead of the first member: -1
            var run = new List<(SyntaxNode At, ISymbol Member, int Turn, ExpressionSyntax Stored, bool Wide)>();
            IEnumerable<(SyntaxNode At, ExpressionSyntax? Done)> statements = ctor.Body != null
                ? ctor.Body.Statements.Select(s => ((SyntaxNode)s, (s as ExpressionStatementSyntax)?.Expression)) : [(ctor.ExpressionBody!, ctor.ExpressionBody!.Expression)];
            foreach (var stmt in statements)
            {
                if (stmt.Done is not AssignmentExpressionSyntax asg
                    || !asg.OperatorToken.IsKind(SyntaxKind.EqualsToken)
                    || (asg.Left is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } own ? own.Name : asg.Left as SimpleNameSyntax)
                        is not { } name)
                    break;
                var member = _model.GetSymbolInfo(name).Symbol;
                var at = Laid(member);
                if (at <= (run.Count > 0 ? run[^1].Turn : -2) || at < 0 && !_united.Contains(member!) || member is IPropertySymbol property && GetOnlyBacking(property) == null)
                    break;
                // the one place a `ref` field can be bound: a reference member is initialized, never assigned
                var stored = asg.Right is RefExpressionSyntax bound ? bound.Expression : asg.Right;
                // what the base built and the members declared ahead are there when an initializer runs; one that names the object for
                // more - a later member, a call - may reach a member declared behind its own
                var wide = _model.GetOperation(stored) is not { } value || !value.DescendantsAndSelf().OfType<IInstanceReferenceOperation>()
                    .All(self => self.Parent is IMemberReferenceOperation named && named.Instance == self
                        && (!SymbolEqualityComparer.Default.Equals(named.Member.ContainingType, of) || Laid(named.Member) is >= 0 and var ahead && ahead < at));
                run.Add((stmt.At, member!, at, stored, wide));
            }
            // a member that starts empty does so in its turn, after such an initializer has run: what it found there, or left, would not
            // be what C# has, so it is no initializer, nor is what follows it
            while (run.FindIndex(store => store.Wide && Enumerable.Range(store.Turn + 1, _layout.Count - store.Turn - 1)
                    .Any(behind => run.All(later => later.Turn != behind) && StartsEmpty(_layout[behind]))) is >= 0 and var first)
                run.RemoveRange(first, run.Count - first);

            foreach (var store in run)
            {
                if (store.Turn < 0) inits.Add($"{store.Member.Name}({TranslateExpression(store.Stored)})");
                hoisted.Add(store.At);
            }
            for (int at = 0; at < _layout.Count; at++)
            {
                var name = _layout[at] is IPropertySymbol backed ? AutoPropBackingName(backed.Name) : _layout[at].Name;
                if (run.FindIndex(store => store.Turn == at) is >= 0 and var given) inits.Add($"{name}({TranslateExpression(run[given].Stored)})");
                else if (StartsEmpty(_layout[at])) inits.Add($"{name}()");
                else if (_layout[at] is IFieldSymbol { RefKind: not RefKind.None })
                    throw new TranspileException(
                        $"`ref` field `{name}` is not bound by the leading stores of the [Constexpr] constructor at {ctor.Identifier.GetLocation().GetLineSpan()}: "
                        + "C++ binds a reference where the constructor begins - bind it ahead of any store to a member declared after it (docs/dialect.md)");
            }
        }

        var head = inits.Count > 0 ? $"{sig} : {string.Join(", ", inits)}" : sig;
        if (ctor.ExpressionBody == null && !MemberMarkers.IsEmptyBody(ctor, _model)) EmitInlineBody(head, ctor, hoisted);
        else WriteLine($"{head} {{ {(ctor.ExpressionBody != null && hoisted.Count == 0 ? TranslateExpression(ctor.ExpressionBody.Expression) + ";" : "")} }}");
    }

    // An [Operator("...")] method is a namespace-scope friend function, found by ADL and granted the class's private members.
    private void EmitFriendOperator(MethodDeclarationSyntax method, string opToken)
    {
        var ret = MapType(method.ReturnType);
        var p = GenerateParameterList(method.ParameterList);
        var name = $"operator{opToken}";
        var kw = MemberMarkers.IsConstexpr(method, _model) ? "friend constexpr" : "friend";
        if (method.ExpressionBody != null)
            WriteLine($"{kw} {ret} {name}({p}) {{ return {TranslateExpression(method.ExpressionBody.Expression)}; }}");
        else if (method.Body is { Statements.Count: 0 })
            WriteLine($"{kw} {ret} {name}({p}) {{ }}");
        else if (method.Body != null && _inGenericType)
            // a statement-bodied operator in a class template must be defined inline
            EmitInlineBody($"{kw} {ret} {name}({p})", method);
        else
            WriteLine($"{kw} {ret} {name}({p});");
    }

    // An indexer is operator[]. A `ref` return maps to a C++ reference (the
    // writable-element idiom, e.g. Buffer); the method is const either way,
    // matching the original Span/Buffer indexers.
    private void GenerateIndexer(IndexerDeclarationSyntax indexer)
    {
        var (retType, refSuffix) = indexer.Type is RefTypeSyntax r
            ? (MapType(r.Type), "&")
            : (MapType(indexer.Type), "");
        var parms = string.Join(", ", indexer.ParameterList.Parameters
            .Select(p => $"{MapType(p.Type!)} {p.Identifier.Text}"));
        var kw = MemberMarkers.IsConstexpr(indexer, _model) ? "constexpr " : "";
        // replaced as a property is; what replaces a native one is left as it was, as its header says whether there is anything to replace
        var virtualKw = Virtual(indexer) && !HasModifier(indexer, SyntaxKind.OverrideKeyword) ? "virtual " : "";
        var overrideKw = HasModifier(indexer, SyntaxKind.OverrideKeyword)
            && !ObjectModel.NativeMember((_model.GetDeclaredSymbol(indexer) as IPropertySymbol)?.OverriddenProperty) ? " override" : "";

        if (Pure(indexer))
        {
            WriteLine($"virtual {retType}{refSuffix} operator[]({parms}) const = 0;");
            return;
        }
        var getExpr = indexer.ExpressionBody?.Expression
            ?? indexer.AccessorList?.Accessors
                .FirstOrDefault(a => a.IsKind(SyntaxKind.GetAccessorDeclaration))?.ExpressionBody?.Expression;
        if (getExpr == null)
            throw new TranspileException(
                $"Indexer at {indexer.GetLocation().GetLineSpan()} must have an expression-bodied getter");
        if (getExpr is RefExpressionSyntax re) getExpr = re.Expression;

        if (kw == "" && NamesLater(indexer))
        {
            _unnameable = null;
            WriteLine($"{virtualKw}{retType}{refSuffix} operator[]({parms}) const{overrideKw};");
            Below($"{Outside(indexer, "", retType + refSuffix + " ", "operator[]", parms, " const")} {{ return {TranslateExpression(getExpr)}; }}");
        }
        else
            WriteLine($"{kw}{virtualKw}{retType}{refSuffix} operator[]({parms}) const{overrideKw} {{ return {TranslateExpression(getExpr)}; }}");
    }

    private void GenerateEvent(EventDeclarationSyntax evt)
    {
        // A custom add/remove event needs its accessor bodies translated - there is
        // no minuteOS lowering for that yet, so fail loud rather than dropping them.
        throw new TranspileException(
            $"custom add/remove event '{evt.Identifier.Text}' is not supported at {evt.GetLocation().GetLineSpan()}"
            + " - use a field-like event (Delegate) instead");
    }

    private string GenerateParameterList(ParameterListSyntax paramList, bool defaults = true)
    {
        var parms = new List<string>();
        // A C# 14 extension member gains its block's receiver as the first parameter.
        if (_extensionReceiver is { Type: not null } recv)
        {
            var rtype = Given(recv) ?? MapType(recv.Type);
            parms.Add(CppCodeGenerator.Declare(rtype, recv.Identifier.Text));
        }
        foreach (var p in paramList.Parameters)
        {
            if (p.Type == null) continue;
            // In a [Peripheral] subclass view the `this T self` receiver becomes C++
            // `this` and is dropped; a general extension keeps it as a real first
            // parameter (call sites pass the receiver - see Call).
            if (_peripheralView && p.Modifiers.Any(m => m.IsKind(SyntaxKind.ThisKeyword))) continue;
            var type = Given(p) ?? MapType(p.Type);
            if (MemberMarkers.IsConstPointer(p, _model)) type = "const " + type;

            bool isRef = p.Modifiers.Any(m => m.IsKind(SyntaxKind.RefKeyword) || m.IsKind(SyntaxKind.OutKeyword));
            var refSuffix = isRef ? "&" : "";

            var defaultVal = p.Default != null && defaults
                ? $" = {Declared(p.Default.Value, inPlace: false)}"
                : "";

            parms.Add($"{CppCodeGenerator.Declare(type + refSuffix, p.Identifier.Text)}{defaultVal}");
        }
        return string.Join(", ", parms);
    }

    // C# allows only : base(...) / : this(...). C++ names the target explicitly:
    // the base class for base(...), the class itself (a delegating ctor) for this(...).
    private string GenerateConstructorInitializer(ConstructorInitializerSyntax init, string className)
    {
        var target = init.IsKind(SyntaxKind.ThisConstructorInitializer)
            ? SimpleName(className)
            : BaseClassName(init);
        return target == null ? "" : $" : {target}({ExprGen.Chained(init, target)})";
    }

    private static string SimpleName(string className)
        => className.Contains("::") ? className[(className.LastIndexOf("::") + 2)..] : className;

    private static bool IsAutoProperty(PropertyDeclarationSyntax prop)
        => prop.AccessorList is { Accessors.Count: > 0 } list
        && list.Accessors.All(a => a.Body == null && a.ExpressionBody == null) && !Pure(prop);

    // A distinctive backing-field name that won't collide with idiomatic _camelCase fields.
    internal static string AutoPropBackingName(string property) => $"_prop_{property}";

    /// <summary>The backing field a store to a property with no setter goes to: C# allows
    /// one only for a get-only auto-property, in its own constructor.</summary>
    internal static string? GetOnlyBacking(IPropertySymbol property)
        => property is { SetMethod: null, RefKind: RefKind.None, IsIndexer: false } && MemberMarkers.CppName(property) == null
            && !Overridden(property).Any(up => up.SetMethod != null) ? AutoPropBackingName(property.Name) : null;

    /// <summary>What a property replaces, nearest first: an accessor it does not declare is the nearest one's that does.</summary>
    internal static IEnumerable<IPropertySymbol> Overridden(IPropertySymbol from)
    {
        for (var up = from.OverriddenProperty; up != null; up = up.OverriddenProperty) yield return up;
    }

    // The private backing field an auto-property's accessors read/write. A static
    // one uses `static inline` so its definition (and initializer) stays in-class -
    // there is no out-of-line static-field sweep for property backings.
    private void EmitAutoPropBackingField(PropertyDeclarationSyntax prop)
    {
        var staticKw = HasModifier(prop, SyntaxKind.StaticKeyword) ? "static inline " : "";
        var init = prop.Initializer != null ? $" = {Declared(prop.Initializer.Value, inPlace: HasModifier(prop, SyntaxKind.StaticKeyword))}" : "";
        WriteLine($"{staticKw}{MapType(prop.Type)} {AutoPropBackingName(prop.Identifier.Text)}{init};");
    }

    // The C++ name of the (single) base class of the type the initializer belongs to.
    // Resolved through the constructor's symbol so a partial class's base clause in
    // another file's half is still found.
    private string? BaseClassName(SyntaxNode init)
    {
        if (init.Ancestors().OfType<ConstructorDeclarationSyntax>().FirstOrDefault() is not { } ctor
            || _model.GetDeclaredSymbol(ctor) is not IMethodSymbol m)
            return null;
        return m.ContainingType.BaseType is { TypeKind: TypeKind.Class, SpecialType: SpecialType.None } bt
            ? _typeMapper.MapObject(bt) : null;
    }

    // All expression translation delegates to the shared renderer - the header used
    // to carry its own mini switch, which repeatedly drifted behind (sizeof,
    // assignments, property calls, [CppName]).
    private CppCodeGenerator? _expr;
    private CppCodeGenerator ExprGen
        => _expr ??= new CppCodeGenerator(_typeMapper, _model, lineDirectives: false)
        {
            OwnsReturnOracle = OwnsReturnOracle, EscapesOracle = EscapesOracle, QuietOracle = QuietOracle,
            AsValue = Unnameable,
        };

    private string TranslateExpression(ExpressionSyntax expr) => ExprGen.RenderExpression(expr);

    private void WriteXmlDocComment(MemberDeclarationSyntax member)
    {
        var trivia = member.GetLeadingTrivia();
        var xmlComment = trivia.FirstOrDefault(t =>
            t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ||
            t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia));

        if (xmlComment != default)
        {
            var text = xmlComment.ToString().Trim();
            // Convert XML doc to C++ style
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim().TrimStart('/');
                if (!string.IsNullOrWhiteSpace(trimmed))
                    WriteLine($"///{trimmed}");
            }
        }
    }

    // A C++ name the source writes out itself, a `[CppType]` or a mapped function, is the map's by that name.
    private void TrackInclude(string cppName)
    {
        var include = _typeMapper.GetIncludeForType(cppName);
        if (!string.IsNullOrEmpty(include))
            _includes.Add(include);
    }

    private string? Given(ParameterSyntax parameter)
    {
        var given = MemberMarkers.CppTypeOf(parameter, _model);
        if (given != null) TrackInclude(given);
        return given;
    }

    private static bool HasModifier(MemberDeclarationSyntax member, SyntaxKind kind)
        => member.Modifiers.Any(m => m.IsKind(kind));

    private void WriteLine(string line) => _body.AppendLine($"{new string(' ', _indent * 4)}{line}");

    private void WriteComment(string comment) => WriteLine($"// {comment}");
}
