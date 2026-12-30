using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MinuteOS.Transpiler;

/// <summary>
/// The C++ BACK END's front door: everything target-specific the pipeline
/// needs lives behind this seam - emit policy (which bodies are out of line,
/// where headers land, output naming), the type mapper, the header and
/// implementation generators, and the whole-program units. The driver
/// (TranspilerDriver) sequences the phases and touches the back end only
/// through this type; swapping the target means swapping this construction.
/// </summary>
sealed partial class CppEmitter
{
    private readonly TranspilerOptions _options;
    private readonly IReadOnlyList<SourceFile> _files;
    private readonly ThrowAnalyzer? _throwAnalysis;
    private readonly CppTypeMapper _typeMapper;
    private readonly string _prefix;
    private readonly Dictionary<string, string> _sourceHeaders;
    private readonly CppImplementationGenerator?[] _implGens;
    private readonly SemanticModel?[] _models;
    private readonly Dictionary<SyntaxTree, int> _fileOfTree = new();

    /// <summary>The program-wide middle end - the source of every cross-body
    /// realization answer (frame friendship in headers).</summary>
    public required MiddleEnd MiddleEnd { get; init; }

    internal CppEmitter(TranspilerOptions options, IReadOnlyList<SourceFile> files, ThrowAnalyzer? throwAnalysis)
    {
        _options = options;
        _files = files;
        _throwAnalysis = throwAnalysis;
        _typeMapper = new CppTypeMapper(options.TypeMap);
        // The root namespace is the include-path root of the generated tree:
        // outputs land under <ns>/<dir>/ and are included as <ns/dir/File.h>,
        // which keeps ported headers from shadowing the originals.
        _prefix = options.RootNamespace ?? "";
        _sourceHeaders = files.ToDictionary(
            f => f.RelativePath,
            f => Path.Combine(_prefix, Path.ChangeExtension(f.RelativePath, ".h")).Replace('\\', '/'));
        _implGens = new CppImplementationGenerator?[files.Count];
        _models = new SemanticModel?[files.Count];
    }

    private CppImplementationGenerator ImplGen(int i, SemanticModel model)
        => _implGens[i] ??= new CppImplementationGenerator(_options, _typeMapper, model)
            { SourceHeaders = _sourceHeaders, ThrowAnalysis = _throwAnalysis, MiddleEnd = MiddleEnd,
              OwnsReturnOracle = MiddleEnd.OwnsReturn, EscapesOracle = MiddleEnd.Escapes, QuietOracle = MiddleEnd.Quiet };

    /// <summary>Registers a file's model and tree so its emitter can read the
    /// middle end's built bodies back (through Get) at emission time.</summary>
    public void AttachBodies(int file, SemanticModel model)
    {
        _models[file] = model;
        _fileOfTree[model.SyntaxTree] = file;
        ImplGen(file, model);
    }

    // A header may inline a member merged from ANOTHER file's partial: the
    // render routes to the generator bound to that member's tree - its model
    // and its built bodies.
    private string RenderBuiltBody(SyntaxNode member, int indent, IParameterSymbol? receiver, IReadOnlySet<SyntaxNode>? skip, Func<ExpressionSyntax, bool> asValue)
    {
        var file = _fileOfTree[member.SyntaxTree];
        var generator = ImplGen(file, _models[file]!);
        // the body is the header's text: what the header cannot name there, it cannot either
        generator.AsValue = asValue;
        var body = generator.RenderBuiltBody(member, indent, receiver, skip);
        generator.AsValue = null;
        return body;
    }

    /// <summary>Emits one source file's outputs (.h, and .cpp unless
    /// HeaderOnly or the file has no out-of-line members).</summary>
    public TranspileResult EmitFile(int file, SemanticModel model, CompilationUnitSyntax root)
    {
        var relativePath = _files[file].RelativePath;
        var baseName = Path.GetFileNameWithoutExtension(relativePath);
        var dir = Path.GetDirectoryName(relativePath) ?? "";
        var result = new TranspileResult();

        CppHeaderGenerator headerGen = null!;
        headerGen = new CppHeaderGenerator(_options, _typeMapper, model)
        {
            SourceHeaders = _sourceHeaders,
            // header-inline bodies print from the same built IRs as the .cpp
            // ones - one path, two placements
            BuiltBodyRenderer = (member, indent, receiver, skip) => RenderBuiltBody(member, indent, receiver, skip, headerGen.NamesIncomplete),
            // frame friendship follows the callee's IR-derived realization
            ShapeOf = MiddleEnd.ShapeOf,
            OwnsReturnOracle = MiddleEnd.OwnsReturn,
            EscapesOracle = MiddleEnd.Escapes,
            QuietOracle = MiddleEnd.Quiet,
            Slots = MiddleEnd.HasSlots,
        };
        result.OutputFiles.Add(new OutputFile
        {
            RelativePath = Path.Combine(_prefix, dir, baseName + ".h"),
            Content = headerGen.Generate(root, baseName),
        });

        if (!_options.HeaderOnly)
        {
            var implContent = ImplGen(file, model).Generate(root, baseName, _sourceHeaders[relativePath]);
            if (!string.IsNullOrWhiteSpace(implContent))
            {
                result.OutputFiles.Add(new OutputFile
                {
                    RelativePath = Path.Combine(_prefix, dir, baseName + ".cpp"),
                    Content = implContent,
                });
            }
        }

        return result;
    }

    /// <summary>The whole-program units: [Init] -> minuteos_init(), [Handler]
    /// -> the flash vector table, [Collected] -> the collector's tables and
    /// hook. Emitted only when something registers.</summary>
    public IEnumerable<TranspileResult> EmitWholeProgramUnits(CSharpCompilation compilation, List<SyntaxTree> trees)
    {
        if (GenerateInitUnit(compilation, trees, _files, _sourceHeaders, _prefix) is TranspileResult init)
            yield return init;
        if (GenerateVectorUnit(compilation, trees, _files, _sourceHeaders, _prefix) is TranspileResult vectors)
            yield return vectors;
        if (GenerateGcUnit(compilation, trees, _files, _sourceHeaders, _prefix) is TranspileResult gc)
            yield return gc;
    }
}
