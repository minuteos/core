using Microsoft.Extensions.Logging;
using triaxis.CommandLine;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Cli.Commands;

[Command("init-type-map", Description = "Generate a default type-map.yaml that can be customized")]
class InitTypeMapCommand
{
    private readonly ILogger<InitTypeMapCommand> _logger;

    [Option("--output-dir", "-d", Description = "Output directory")]
    public string Output { get; set; } = ".";

    public InitTypeMapCommand(ILogger<InitTypeMapCommand> logger)
    {
        _logger = logger;
    }

    public int Execute()
    {
        var path = Path.Combine(Path.GetFullPath(Output), "type-map.yaml");
        TypeMap.CreateDefault().SaveToFile(path);
        _logger.LogInformation("Default type map written to {Path}", path);
        return 0;
    }
}
