namespace MinuteOS.Build.Steps;

/// <summary>
/// Builds GCC compile flags from the toolchain-agnostic <see cref="Settings"/> bag
/// (not from typed configuration fields). Shared by source compiles and the PCH so
/// they stay in lockstep. Only structural facts (source dir, optimization config,
/// step-contributed defines/includes) come from outside the bag.
/// </summary>
internal static class GccFlags
{
    /// <summary>
    /// Builds compile flags from the settings bag plus step-contributed extras.
    /// Pure over its inputs (the graph compile step and PCH share it).
    /// </summary>
    public static void AppendCompileFlags(
        List<string> args, Settings s, IBuildConfiguration config,
        IEnumerable<string> extraDefines, IEnumerable<string> extraIncludeDirs,
        string sourceDir, SourceLanguage language)
    {
        // Defines: aggregated bag + step-contributed (e.g. git-version).
        foreach (var define in s.List("defines"))
            args.AddRange(["-D", define]);
        foreach (var define in extraDefines)
            args.AddRange(["-D", define]);

        // Includes: aggregated bag + step-contributed (e.g. a transform's headers).
        foreach (var inc in s.List("include-dirs"))
            args.AddRange(["-I", inc]);
        foreach (var inc in extraIncludeDirs)
            args.AddRange(["-I", inc]);

        var privateDir = Path.Combine(sourceDir, "private");
        if (Directory.Exists(privateDir))
            args.AddRange(["-I", privateDir]);

        args.AddRange(["-MMD", "-MP"]);

        // The dialect keys its own flag lists (gcc.arch-flags / clang.arch-flags,
        // ...): no cross-toolchain merging - a target states each toolchain's
        // flags explicitly and only the active dialect's are read.
        var d = Dialect(s);
        args.AddRange(s.List($"{d}.arch-flags"));

        args.AddRange(["-g", "-Wall", "-fmessage-length=0", "-fno-exceptions", "-fdata-sections", "-ffunction-sections"]);

        if (config.Config == "Debug")
            // -Og, not -O0: the worker svc asm clobbers r7, so gcc keeps -O0's
            // frame pointer and rejects the asm ("r7 cannot be used"); -Og omits
            // it. -Og is also the async loops' debug floor - the state-transition
            // tail calls the split emission needs come from the optimizer on a
            // pre-15 gcc (musttail is warn-ignored), and -O0 does none.
            args.Add("-Og");
        else
            // Size-optimized release. clang's -Oz (aggressive: outliner, no
            // size-increasing loop transforms) beats -Os by ~9% on the kernel
            // tree; gcc has no useful -Oz, so it keeps its blessed -Os (the
            // trailing flag wins - -O3 is the historical spelling, a no-op).
            args.AddRange(d == "clang" ? ["-Oz"] : ["-O3", "-Os"]);

        if (language == SourceLanguage.C)
        {
            args.Add("-std=gnu11");
            args.AddRange(s.List($"{d}.c-flags"));
        }
        else if (language == SourceLanguage.Cpp)
        {
            // C# integers wrap, and a `char` is a byte with no sign: neither is left to what the target's compiler assumes
            args.AddRange(["-std=gnu++17", "-fno-rtti", "-fno-threadsafe-statics", "-fno-use-cxa-atexit", "-fwrapv", "-funsigned-char"]);
            args.AddRange(s.List($"{d}.cxx-flags"));
        }
        // Assembly (.S): no -std / language flags.
    }

    /// <summary>The flag-list namespace the active toolchain reads.</summary>
    public static string Dialect(Settings s) => s.Scalar("gcc.dialect") ?? "gcc";
}
