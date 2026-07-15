using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

// Whole-program generation: the transpiler sees the entire compilation at once,
// so decentralized registrations ([Init] order, [Handler] vector slots) become
// generated direct-call/direct-entry units instead of the linker-section
// registries and RAM-table walks 1.x needed (see minuteos2/README.md).
public partial class CSharpToCppTranspiler
{
    // One [Attr(arg)]-marked method hit: the constant argument (if any), the
    // qualified C++ name, the header that declares it, and the syntax for errors.
    private record struct MarkedMethod(int? Arg, string Qualified, string Header, MethodDeclarationSyntax Method);

    //! Collects methods marked with the given attribute across the compilation,
    //! enforcing the shared shape: public static parameterless void.
    private static List<MarkedMethod> CollectMarkedMethods(
        CSharpCompilation compilation, List<SyntaxTree> trees, IReadOnlyList<SourceFile> files,
        Dictionary<string, string> sourceHeaders, string attrName)
    {
        var hits = new List<MarkedMethod>();
        for (int i = 0; i < files.Count; i++)
        {
            var model = compilation.GetSemanticModel(trees[i]);
            foreach (var method in trees[i].GetCompilationUnitRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                bool marked = false;
                int? arg = null;
                foreach (var list in method.AttributeLists)
                    foreach (var attr in list.Attributes)
                        if (model.GetTypeInfo(attr).Type?.ToDisplayString() == $"MinuteOS.Attributes.{attrName}Attribute")
                        {
                            marked = true;
                            if (attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression is { } a)
                                arg = model.GetConstantValue(a).Value as int?;
                        }
                if (!marked) continue;

                if (model.GetDeclaredSymbol(method) is not IMethodSymbol sym
                    || !sym.IsStatic || sym.Parameters.Length != 0 || !sym.ReturnsVoid
                    || sym.DeclaredAccessibility != Accessibility.Public)
                    throw new TranspileException(
                        $"[{attrName}] method '{method.Identifier}' at {method.GetLocation().GetLineSpan()} "
                        + "must be a public static parameterless void method");

                var qualified = sym.ContainingType.ToDisplayString().Replace(".", "::") + "::" + sym.Name;
                hits.Add(new MarkedMethod(arg, qualified, sourceHeaders[files[i].RelativePath], method));
            }
        }
        return hits;
    }

    // Collects every [Init] static method in the compilation into one generated
    // translation unit defining minuteos_init(): direct calls in deterministic
    // order (ascending [Init(order)], then type/method name). This is the
    // transpiler-freedom replacement for minuteOS 1.x's linker-section function
    // registries - the whole program is visible here, so no runtime table is needed.
    private TranspileResult? GenerateInitUnit(
        CSharpCompilation compilation, List<SyntaxTree> trees, IReadOnlyList<SourceFile> files,
        Dictionary<string, string> sourceHeaders, string prefix)
    {
        var inits = CollectMarkedMethods(compilation, trees, files, sourceHeaders, "Init")
            .Select(h => (Order: h.Arg ?? 0, h.Qualified, h.Header)).ToList();
        if (inits.Count == 0) return null;

        var ordered = inits.OrderBy(i => i.Order).ThenBy(i => i.Qualified, StringComparer.Ordinal).ToList();
        var header = new StringBuilder()
            .AppendLine("/*\n * __init.g.h\n *\n * Auto-generated from C# by minute-cs\n */")
            .AppendLine()
            .AppendLine("#pragma once")
            .AppendLine()
            .AppendLine("//! Runs every [Init] method in the program, in declared order.")
            .AppendLine("extern \"C\" void minuteos_init();");
        var body = new StringBuilder()
            .AppendLine("/*\n * __init.g.cpp\n *\n * Auto-generated from C# by minute-cs\n */")
            .AppendLine();
        body.AppendLine($"#include <{Path.Combine(prefix, "__init.g.h").Replace('\\', '/')}>");
        foreach (var inc in ordered.Select(i => i.Header).Distinct().OrderBy(h => h))
            body.AppendLine($"#include <{inc}>");
        body.AppendLine();
        body.AppendLine("extern \"C\" void minuteos_init()");
        body.AppendLine("{");
        foreach (var (order, qualified, _) in ordered)
            body.AppendLine($"    {qualified}();   // [Init({order})]");
        body.AppendLine("}");

        var result = new TranspileResult();
        result.OutputFiles.Add(new OutputFile
        {
            RelativePath = Path.Combine(prefix, "__init.g.h"),
            Content = header.ToString(),
        });
        result.OutputFiles.Add(new OutputFile
        {
            RelativePath = Path.Combine(prefix, "__init.g.cpp"),
            Content = body.ToString(),
        });
        return result;
    }

    // Collects every [Handler(slot)] method into one generated flash vector table:
    // slot 0 is the initial SP (the __stack_end linker symbol), slot 1 must be the
    // reset handler, every other registered slot gets the method's address directly,
    // and unregistered slots spin in a generated default handler. This replaces both
    // the hand-maintained table and 1.x's RAM-table + IPSR-trampoline dispatch for
    // statically-known handlers - the generated C++ is repetitive, and that's fine.
    private TranspileResult? GenerateVectorUnit(
        CSharpCompilation compilation, List<SyntaxTree> trees, IReadOnlyList<SourceFile> files,
        Dictionary<string, string> sourceHeaders, string prefix)
    {
        var handlers = new SortedDictionary<int, (string Qualified, string Header)>();
        foreach (var h in CollectMarkedMethods(compilation, trees, files, sourceHeaders, "Handler"))
        {
            if (h.Arg is not int slot)
                throw new TranspileException(
                    $"[Handler] on '{h.Method.Identifier}' needs a constant slot at {h.Method.GetLocation().GetLineSpan()}");
            if (slot < 1)
                throw new TranspileException(
                    $"[Handler] slot {slot} on '{h.Method.Identifier}' is invalid - slot 0 is the initial SP; handlers start at 1 (reset)");
            if (!handlers.TryAdd(slot, (h.Qualified, h.Header)))
                throw new TranspileException(
                    $"[Handler] slot {slot} registered twice: {handlers[slot].Qualified} and {h.Qualified}");
        }
        if (handlers.Count == 0) return null;
        if (!handlers.ContainsKey(1))
            throw new TranspileException("[Handler] table has no reset handler - mark one method [Handler(1)]");

        var body = new StringBuilder()
            .AppendLine("/*\n * __vectors.g.cpp\n *\n * Auto-generated from C# by minute-cs\n */")
            .AppendLine();
        body.AppendLine("#include <stdint.h>");
        foreach (var inc in handlers.Values.Select(h => h.Header).Distinct().OrderBy(h => h))
            body.AppendLine($"#include <{inc}>");
        body.AppendLine();
        body.AppendLine("extern uint32_t __stack_end;   // link.ld: initial SP");
        body.AppendLine();
        body.AppendLine("//! Unregistered vector slots land here.");
        body.AppendLine("extern \"C\" void minuteos_default_handler() { for (;;) { } }");
        body.AppendLine();
        body.AppendLine("__attribute__((used, section(\".isr_vector\")))");
        body.AppendLine("void* const minuteos_vectors[] =");
        body.AppendLine("{");
        body.AppendLine("    (void*)&__stack_end,");
        // At least the 16 architectural Cortex-M exceptions (slots 1-15 after SP):
        // a table ending short of a firing exception makes the core fetch whatever
        // follows it in flash as the handler address.
        int last = Math.Max(handlers.Keys.Max(), 15);
        for (int s = 1; s <= last; s++)
            body.AppendLine(handlers.TryGetValue(s, out var h)
                ? $"    (void*)&{h.Qualified},   // {s}"
                : $"    (void*)&minuteos_default_handler,   // {s}");
        body.AppendLine("};");

        var result = new TranspileResult();
        result.OutputFiles.Add(new OutputFile
        {
            RelativePath = Path.Combine(prefix, "__vectors.g.cpp"),
            Content = body.ToString(),
        });
        return result;
    }
}
