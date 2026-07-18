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
    }

    private CppImplementationGenerator ImplGen(int i, SemanticModel model)
        => _implGens[i] ??= new CppImplementationGenerator(_options, _typeMapper, model)
            { SourceHeaders = _sourceHeaders, ThrowAnalysis = _throwAnalysis };

    /// <summary>The emit-policy answer the driver feeds the middle end: the
    /// member nodes whose bodies this file emits out of line (syntax nodes
    /// only - no target data crosses this seam outward).</summary>
    public IEnumerable<SyntaxNode> OutOfLineBodies(int file, SemanticModel model, CompilationUnitSyntax root)
        => ImplGen(file, model).OutOfLineBodies(root);

    /// <summary>Hands a file's analyzed bodies (the middle end's output) to
    /// its emitter.</summary>
    public void AttachBodies(int file, SemanticModel model, IReadOnlyDictionary<SyntaxNode, BuiltBody> bodies)
        => ImplGen(file, model).Bodies = bodies;

    /// <summary>Emits one source file's outputs (.h, and .cpp unless
    /// HeaderOnly or the file has no out-of-line members).</summary>
    public TranspileResult EmitFile(int file, SemanticModel model, CompilationUnitSyntax root)
    {
        var relativePath = _files[file].RelativePath;
        var baseName = Path.GetFileNameWithoutExtension(relativePath);
        var dir = Path.GetDirectoryName(relativePath) ?? "";
        var result = new TranspileResult();

        var headerGen = new CppHeaderGenerator(_options, _typeMapper, model) { SourceHeaders = _sourceHeaders };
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
    /// -> the flash vector table. Emitted only when something registers.</summary>
    public IEnumerable<TranspileResult> EmitWholeProgramUnits(CSharpCompilation compilation, List<SyntaxTree> trees)
    {
        if (GenerateInitUnit(compilation, trees, _files, _sourceHeaders, _prefix) is TranspileResult init)
            yield return init;
        if (GenerateVectorUnit(compilation, trees, _files, _sourceHeaders, _prefix) is TranspileResult vectors)
            yield return vectors;
    }
}
