using Microsoft.Extensions.Logging;
using triaxis.CommandLine;
using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Cli.Commands;

[Command("init", Description = "Generate a default minute-cs.yaml project configuration")]
class InitCommand
{
    private readonly ILogger<InitCommand> _logger;

    [Option("--output-dir", "-d", Description = "Output directory")]
    public string Output { get; set; } = ".";

    public InitCommand(ILogger<InitCommand> logger)
    {
        _logger = logger;
    }

    public int Execute()
    {
        var path = Path.Combine(Path.GetFullPath(Output), "minute-cs.yaml");
        if (File.Exists(path))
        {
            _logger.LogError("Config already exists: {Path}", path);
            return 1;
        }

        ProjectConfig.CreateDefault().SaveToFile(path);
        _logger.LogInformation("Project config written to {Path}", path);
        return 0;
    }
}
