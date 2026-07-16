using MinuteOS.Build;
using triaxis.CommandLine;

namespace MinuteOS.Cli.Commands;

[Command("new", Description = "Create a new minuteos project")]
public class NewCommand : LoggingCommand
{
    [Argument(Description = "Project name (also used as directory name)")]
    public string Name { get; set; } = "";

    public Task<int> ExecuteAsync(CancellationToken cancellationToken)
    {
        var projectDir = Path.GetFullPath(Name);

        if (Directory.Exists(projectDir) && Directory.EnumerateFileSystemEntries(projectDir).Any())
        {
            Logger.LogError("Directory '{Dir}' already exists and is not empty.", projectDir);
            return Task.FromResult(1);
        }

        Logger.LogInformation("Creating project '{Name}' in {Dir}", Name, projectDir);

        Directory.CreateDirectory(Path.Combine(projectDir, "src"));

        File.WriteAllText(Path.Combine(projectDir, ProjectConfig.FileName),
            $$"""
            name: {{Name}}

            # OS components and targets come from packages. The 'core' package is
            # implicit in every project (fetched sparsely from github:minuteos/core;
            # run 'mn restore'). Add more with 'packages:', relocate with 'sources:':
            #
            # packages: [lib-vendor]
            # sources:
            #   lib-vendor: git:https://git.example.com/x/lib-vendor@v1.2
            #   core: ../core           # e.g. use a local checkout instead
            #
            # Root-level components are always part of the build - targets and
            # configurations only ever add to them. 'defaults' holds any profile
            # property; a configuration that sets a property overrides it.
            #
            # components: [kernel]
            #
            # configurations:
            #   qemu:
            #     targets: [qemu-lm3s6965]

            configurations:
              host:
                targets: [host]
            """ + "\n");

        File.WriteAllText(Path.Combine(projectDir, "src", "main.cpp"),
            """
            #include <cstdio>

            int main()
            {
                printf("hello from minuteos\n");
                return 0;
            }
            """ + "\n");

        File.WriteAllText(Path.Combine(projectDir, ".gitignore"), "out/\n");

        Logger.LogInformation("");
        Logger.LogInformation("Created. Next:");
        Logger.LogInformation("  cd {Name} && mn build && mn run", Name);
        return Task.FromResult(0);
    }
}
