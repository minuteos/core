using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace MinuteOS.Build;

/// <summary>
/// Restores a project's external dependencies (see <see cref="DependencySource"/>):
/// initializes git submodules, verifies path dependencies, and fetches git
/// dependencies by SHA-pinned <b>sparse partial clone</b> into a shared cache -
/// only the package root (components/, targets/, root files) is downloaded,
/// never the rest of the repository. Mutable refs (branch/tag) are resolved to
/// a commit via <c>git ls-remote</c> at restore time and recorded in
/// <see cref="DependencyLock"/>, so builds are offline and deterministic
/// between restores.
/// </summary>
public static class DependencyRestorer
{
    public sealed record DependencyResult(string Name, string Status, bool Ok);

    /// <summary>Shared cache root (override with <c>MINUTEOS_CACHE</c>).</summary>
    public static string CacheRoot =>
        Environment.GetEnvironmentVariable("MINUTEOS_CACHE")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "minuteos", "deps");

    /// <summary>The paths of the well-defined package root inside a dependency
    /// repository - the sparse-checkout set. Root-level files ride along (cone
    /// mode), which is where a future package manifest lives.</summary>
    public static readonly string[] PackageRoots = ["components", "targets"];

    private const string Unresolved = "_unresolved_";

    /// <summary>
    /// The on-disk directory a dependency resolves to (used as a lib root).
    /// Mutable-ref git dependencies resolve through the lock file; before the
    /// first restore they point at a non-existent placeholder (=> reported missing).
    /// </summary>
    public static string ResolveDir(DependencySource dep, string projectRoot)
    {
        if (dep.Kind == DependencyKind.Path)
        {
            var dir = dep.Path!;
            return Path.GetFullPath(Path.IsPathRooted(dir) ? dir : Path.Combine(projectRoot, dir));
        }
        var key = dep.RefIsCommit ? dep.Ref! : DependencyLock.Load(projectRoot).Get(dep.Name) ?? Unresolved;
        return Path.Combine(CacheRoot, Sanitize(dep.Name), key);
    }

    /// <param name="frozen">
    /// Fail instead of re-resolving a mutable ref: builds must use exactly the
    /// locked commits (CI safety). Pinned commits and paths are unaffected.
    /// </param>
    public static async Task<IReadOnlyList<DependencyResult>> RestoreAsync(
        ProjectConfig project, string projectRoot, ILogger logger, CancellationToken cancellationToken,
        bool frozen = false)
    {
        var results = new List<DependencyResult>();
        var locks = DependencyLock.Load(projectRoot);

        // Path dependencies are typically submodules - initialize them first.
        if (File.Exists(Path.Combine(projectRoot, ".gitmodules")))
        {
            logger.LogInformation("Initializing git submodules...");
            var (ok, _, err) = await GitAsync(projectRoot, ["submodule", "update", "--init", "--recursive"], cancellationToken);
            if (!ok)
                logger.LogWarning("git submodule update failed: {Error}", err.Trim());
        }

        foreach (var name in project.EffectivePackages(projectRoot))
        {
            var dep = DependencySource.Resolve(name, project.Sources);
            try
            {
                results.Add(dep.Kind == DependencyKind.Path
                    ? RestorePath(dep, projectRoot)
                    : await RestoreGitAsync(dep, locks, frozen, logger, cancellationToken));
            }
            catch (Exception ex)
            {
                results.Add(new(name, $"failed: {ex.Message}", false));
            }
        }

        locks.Save();
        return results;
    }

    private static DependencyResult RestorePath(DependencySource dep, string projectRoot)
    {
        var dir = ResolveDir(dep, projectRoot);
        return IsPopulated(dir)
            ? new(dep.Name, "present", true)
            : new(dep.Name, $"missing: {dir} (initialize the submodule / provide the directory)", false);
    }

    private static async Task<DependencyResult> RestoreGitAsync(
        DependencySource dep, DependencyLock locks, bool frozen, ILogger logger, CancellationToken cancellationToken)
    {
        var name = dep.Name;

        // Determine the commit: pinned SHA, or a mutable ref resolved via
        // ls-remote (falling back to the lock when offline).
        string commit;
        string note = "";
        if (dep.RefIsCommit)
        {
            commit = dep.Ref!;
        }
        else if (frozen)
        {
            // Frozen: mutable refs must already be locked; never re-resolve.
            if (locks.Get(name) is not { } frozenCommit)
                return new(name, $"ref '{dep.Ref ?? "HEAD"}' is not locked (run restore without --frozen)", false);
            commit = frozenCommit;
            note = $"frozen at {Short(frozenCommit)}";
        }
        else
        {
            var resolved = await LsRemoteAsync(dep.Url!, dep.Ref, cancellationToken);
            if (resolved != null)
            {
                locks.Set(name, resolved);
                commit = resolved;
                note = $"{dep.Ref ?? "HEAD"} -> {Short(resolved)}";
            }
            else if (locks.Get(name) is { } locked)
            {
                commit = locked;
                note = $"offline - using locked {Short(locked)}";
            }
            else
            {
                return new(name, $"cannot resolve ref '{dep.Ref ?? "HEAD"}' of {dep.Url}", false);
            }
        }

        var dir = Path.Combine(CacheRoot, Sanitize(name), commit);
        if (IsPopulated(dir))
            return new(name, Join("cached", note), true);

        logger.LogInformation("Fetching {Name} package root <- {Url} @ {Commit}", name, dep.Url, Short(commit));
        await SparseFetchAsync(dep.Url!, commit, dir, cancellationToken);
        return new(name, Join("fetched", note), true);
    }

    /// <summary>Effective packages whose resolved directory is absent or empty.</summary>
    public static IReadOnlyList<string> MissingDependencies(ProjectConfig project, string projectRoot) =>
        project.EffectivePackages(projectRoot)
            .Where(n => !IsPopulated(ResolveDir(DependencySource.Resolve(n, project.Sources), projectRoot)))
            .ToList();

    // --- sparse partial clone ----------------------------------------------------

    /// <summary>
    /// Fetches one commit's package root: a blobless (<c>--filter=blob:none</c>)
    /// depth-1 fetch of the commit, then a cone sparse checkout of
    /// <see cref="PackageRoots"/> - only those subtrees' blobs are downloaded
    /// (on servers without filter support git degrades to a full depth-1 fetch).
    /// Fetches into a temp dir then moves, so a failure never leaves a partial
    /// cache entry.
    /// </summary>
    private static async Task SparseFetchAsync(string url, string commit, string destDir, CancellationToken ct)
    {
        var tmp = destDir + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(tmp);
        try
        {
            await GitOrThrowAsync(tmp, ["init", "-q"], ct);
            await GitOrThrowAsync(tmp, ["remote", "add", "origin", url], ct);
            await GitOrThrowAsync(tmp, ["fetch", "-q", "--depth", "1", "--filter=blob:none", "origin", commit], ct);
            await GitOrThrowAsync(tmp, ["sparse-checkout", "set", "--cone", .. PackageRoots], ct);
            await GitOrThrowAsync(tmp, ["checkout", "-q", "FETCH_HEAD"], ct);

            Directory.CreateDirectory(Path.GetDirectoryName(destDir)!);
            Directory.Move(tmp, destDir);
        }
        catch
        {
            try { Directory.Delete(tmp, recursive: true); } catch { /* best effort */ }
            throw;
        }
    }

    // --- ref resolution ---------------------------------------------------------

    /// <summary>
    /// Resolves a branch/tag (or HEAD when null) to a commit via
    /// <c>git ls-remote</c> - a single cheap request, no clone. Annotated tags
    /// prefer the peeled (<c>^{}</c>) commit. Null when unreachable/unknown.
    /// </summary>
    private static async Task<string?> LsRemoteAsync(string url, string? refName, CancellationToken cancellationToken)
    {
        var args = refName == null
            ? new List<string> { "ls-remote", url, "HEAD" }
            : ["ls-remote", url, refName, refName + "^{}"];

        var (ok, output, _) = await GitAsync(Environment.CurrentDirectory, args, cancellationToken);
        if (!ok)
            return null;

        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('\t'))
            .Where(p => p.Length == 2)
            .ToList();

        // Peeled tag first (the commit an annotated tag points at), else the first match.
        var peeled = lines.FirstOrDefault(p => p[1].EndsWith("^{}", StringComparison.Ordinal));
        return (peeled ?? lines.FirstOrDefault())?[0];
    }

    private static string Short(string commit) => commit.Length > 8 ? commit[..8] : commit;

    private static string Join(string a, string b) => b.Length == 0 ? a : $"{a} ({b})";

    private static string Sanitize(string s) =>
        new(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' ? c : '_').ToArray());

    private static bool IsPopulated(string dir) =>
        Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any();

    private static async Task GitOrThrowAsync(string cwd, IReadOnlyList<string> args, CancellationToken ct)
    {
        var (ok, _, err) = await GitAsync(cwd, args, ct);
        if (!ok)
            throw new InvalidOperationException($"git {args[0]} failed: {err.Trim()}");
    }

    private static async Task<(bool Ok, string Out, string Err)> GitAsync(
        string cwd, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("failed to start git");
            var o = await p.StandardOutput.ReadToEndAsync(cancellationToken);
            var e = await p.StandardError.ReadToEndAsync(cancellationToken);
            await p.WaitForExitAsync(cancellationToken);
            return (p.ExitCode == 0, o, e);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }
}
