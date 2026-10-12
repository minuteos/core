using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

// The collector's whole-program unit (docs/gc.md "What the transpiler emits"):
// a program with [Collected] types gets __gc.g.cpp - the per-type trace table
// the header word indexes, the static root table, and the strong _gcDispatch
// that is the link-time fact the collector exists. A program without emits
// nothing, and the kernel's weak hook keeps every byte of it out of the image.
sealed partial class CppEmitter
{
    /// <summary>Every [Collected] class in the compilation in type-index order
    /// (qualified name, ordinal): the index a header word carries and the
    /// awaitable allocation names (slice 4) is this position.</summary>
    internal static List<INamedTypeSymbol> CollectedTypes(CSharpCompilation compilation, List<SyntaxTree> trees)
    {
        var types = new List<INamedTypeSymbol>();
        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var td in tree.GetCompilationUnitRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
                if (model.GetDeclaredSymbol(td) is INamedTypeSymbol t && MemberMarkers.IsCollected(t)
                    && !types.Contains(t, SymbolEqualityComparer.Default))
                    types.Add(t);
        }
        return types.OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal).ToList();
    }

    // The collected-pointer fields of a collected class, base first: the type
    // table traces the whole object, inherited part included.
    private static IEnumerable<IFieldSymbol> CollectedFields(INamedTypeSymbol t)
    {
        if (t.BaseType is { SpecialType: not SpecialType.System_Object } b)
            foreach (var f in CollectedFields(b)) yield return f;
        foreach (var f in t.GetMembers().OfType<IFieldSymbol>())
            if (!f.IsStatic && MemberMarkers.IsCollectedPointer(f.Type))
                yield return f;
    }

    private TranspileResult? GenerateGcUnit(
        CSharpCompilation compilation, List<SyntaxTree> trees, IReadOnlyList<SourceFile> files,
        Dictionary<string, string> sourceHeaders, string prefix)
    {
        var types = CollectedTypes(compilation, trees);
        if (types.Count == 0) return null;

        // The static roots: every static collected-pointer field, wherever it
        // is declared (a collected class's own statics included).
        var statics = new List<(string Qualified, string Header)>();
        var headers = new SortedSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < files.Count; i++)
        {
            var model = compilation.GetSemanticModel(trees[i]);
            foreach (var fd in trees[i].GetCompilationUnitRoot().DescendantNodes().OfType<FieldDeclarationSyntax>())
                foreach (var v in fd.Declaration.Variables)
                    if (model.GetDeclaredSymbol(v) is IFieldSymbol f && f.IsStatic && MemberMarkers.IsCollectedPointer(f.Type))
                        statics.Add((Qualified(f.ContainingType) + "::" + f.Name, sourceHeaders[files[i].RelativePath]));
            foreach (var t in types)
                if (t.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == trees[i]))
                    headers.Add(sourceHeaders[files[i].RelativePath]);
        }
        statics = statics.OrderBy(s => s.Qualified, StringComparer.Ordinal).ToList();
        foreach (var s in statics) headers.Add(s.Header);

        var body = new CodeWriter();
        Banner(body, "__gc.g.cpp");
        body.Blank();
        body.Line($"#include <{_options.AsyncRuntimeInclude}>   // the collector glue: gc.h + _gcDispatchImpl");
        foreach (var h in headers)
            body.Line($"#include <{h}>");
        body.Blank();
        body.Line("// The [Collected] types by header-word index: payload size and the offsets");
        body.Line("// of the fields that may hold collected pointers (docs/gc.md). A type past");
        body.Line("// the largest size class is rejected here, not sized around. The tables");
        body.Line("// are GcTables members: each class they describe befriends it, so the");
        body.Line("// initializers may name private fields and statics.");
        // offsetof on a class with a base is conditionally-supported; the layout
        // is plain (no virtuals), so the warning is silenced for this table.
        body.Line("#pragma GCC diagnostic ignored \"-Winvalid-offsetof\"");
        // The largest RECYCLABLE stride is (GC_CLASSES - 1) * GC_GRAN (the sweep
        // lists classes below GC_CLASSES); a payload that would round past it
        // could be bumped but never reclaimed.
        foreach (var t in types)
            body.Line($"static_assert(sizeof({Qualified(t)}) <= (GC_CLASSES - 1) * GC_GRAN - sizeof(gcword_t), \"[Collected] {Qualified(t)} exceeds the largest collector size class (docs/gc.md)\");");
        // One flat offsets array (its bound is this program's); each type's entry
        // points into it. Friendship is not inherited, so no local extension of
        // GcTables could name a private field - the member itself must.
        var offsets = types.SelectMany(t => CollectedFields(t).Select(f => $"offsetof({Qualified(t)}, {f.Name})")).ToList();
        if (offsets.Count > 0)
            body.Line($"const uint16_t GcTables::refs[] = {{ {string.Join(", ", offsets)} }};");
        using (body.Block("const GcType GcTables::types[] =", close: "};"))
        {
            int at = 0;
            for (int i = 0; i < types.Count; i++)
            {
                var q = Qualified(types[i]);
                int n = CollectedFields(types[i]).Count();
                body.Line($"{{ sizeof({q}), {n}, {(n > 0 ? $"GcTables::refs + {at}" : "nullptr")} }},   // {i}: {q}");
                at += n;
            }
        }
        body.Blank();
        body.Line("// The static roots: the address of every static collected-pointer slot.");
        using (body.Block("void* const GcTables::statics[] =", close: "};"))
        {
            foreach (var (q, _) in statics)
                body.Line($"&{q},");
            if (statics.Count == 0)
                body.Line("nullptr,   // no static roots; the count below says so");
        }
        body.Line($"const unsigned GcTables::staticCount = {statics.Count};");
        body.Blank();
        body.Line("//! The strong collection hook (minuteos/gc_hook.h): links the collector in.");
        using (body.Block("async_res_t _gcDispatch(TCB* active, TCB* parked, intptr_t typeIdx)"))
            body.Line("return _gcDispatchImpl(active, parked, typeIdx);");

        var result = new TranspileResult();
        result.OutputFiles.Add(new OutputFile
        {
            RelativePath = Path.Combine(prefix, "__gc.g.cpp"),
            Content = body.ToString(),
        });
        return result;
    }

    private static string Qualified(INamedTypeSymbol t) => t.ToDisplayString().Replace(".", "::");
}
