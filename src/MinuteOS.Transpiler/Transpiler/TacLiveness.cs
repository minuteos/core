namespace MinuteOS.Transpiler;

/// <summary>A recorded reference a state-body instruction carries: Name is the
/// unique raw slot name, Write a definite store, Cond a reference under
/// await-free conditional control flow inside its instruction.</summary>
readonly record struct FrameRef(string Name, bool Write, bool Cond);

/// <summary>
/// The MIDDLE-END half of the frame-slot analysis (docs/tac-ir.md): backward
/// liveness and interference over the per-body state CFG and the recorded
/// per-instruction refs. Target-independent - it sees defs, uses and edges,
/// nothing about C++ types, slot naming or frame layout (the coloring half
/// stays in the back end, CppImplementationGenerator.ComputeFrameSlots). The
/// live-in of a state entered by a suspension resume is exactly what survives
/// that suspension - the continuation structure; the memory.md Tier-0 analyses
/// (ownership / escape / read-before-write) belong at this seam, reading the
/// same substrate.
/// </summary>
static class TacLiveness
{
    /// <summary>Pairwise interference between the candidate names: two names
    /// conflict when one is written while the other is live (or within the same
    /// atomic instruction). stateRefs carries, per state, the ordered
    /// instructions' refs filtered to the candidates; entryDefs are defined by
    /// the entry before state 0 runs (parameter seeding).</summary>
    public static Dictionary<string, HashSet<string>> ComputeInterference(
        IReadOnlyCollection<string> names,
        IReadOnlyList<FrameRef[][]> stateRefs,
        IReadOnlyList<IReadOnlySet<int>> succ,
        IReadOnlySet<int> backedgeStates,
        IEnumerable<string> entryDefs,
        IReadOnlySet<int> resumeStates)
    {
        int n = succ.Count;

        // Per-state gen/kill from the instruction walk. A write kills only when it
        // definitely executes (not under await-free conditional control flow); a
        // read generates upstream liveness unless an earlier instruction already
        // killed its name. In a backedge state (an intra-state loop/goto re-executes
        // earlier instructions) order is meaningless, so every use generates.
        var gen = new List<HashSet<string>>();
        var kill = new List<HashSet<string>>();
        for (int s = 0; s < n; s++)
        {
            gen.Add(new()); kill.Add(new());
            bool ordered = !backedgeStates.Contains(s);
            foreach (var refs in stateRefs[s])
            {
                foreach (var r in refs)
                    if ((!r.Write || r.Cond) && !(ordered && kill[s].Contains(r.Name))) gen[s].Add(r.Name);
                foreach (var r in refs)
                    if (r.Write && !r.Cond) kill[s].Add(r.Name);
            }
        }

        // Backward liveness fixpoint.
        var liveIn = new List<HashSet<string>>();
        var liveOut = new List<HashSet<string>>();
        for (int s = 0; s < n; s++) { liveIn.Add(new()); liveOut.Add(new()); }
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int s = 0; s < n; s++)
            {
                var outSet = new HashSet<string>();
                foreach (var t in succ[s]) outSet.UnionWith(liveIn[t]);
                var inSet = new HashSet<string>(gen[s]);
                foreach (var v in outSet) if (!kill[s].Contains(v)) inSet.Add(v);
                if (!outSet.SetEquals(liveOut[s])) { liveOut[s] = outSet; changed = true; }
                if (!inSet.SetEquals(liveIn[s])) { liveIn[s] = inSet; changed = true; }
            }
        }

        if (Environment.GetEnvironmentVariable("DUMP_COLOR") != null)
        {
            for (int s = 0; s < n; s++)
                Console.Error.WriteLine($"s{s}{(resumeStates.Contains(s) ? "(resume)" : "")}: succ=[{string.Join(",", succ[s])}] gen=[{string.Join(",", gen[s])}] kill=[{string.Join(",", kill[s])}] liveIn=[{string.Join(",", liveIn[s])}] liveOut=[{string.Join(",", liveOut[s])}]");
        }

        // Interference from per-instruction defs and uses (replacing the M1 line-
        // interval heuristic): walking a state's instructions backward from its
        // live-out, every write conflicts with what is live after its instruction
        // and with the instruction's other refs (atomicity again), then
        // unconditional writes kill and uses revive. A kill splits a live range, so
        // a value redefined after another dies can share its slot even with
        // references between them; a dead store still conflicts with everything
        // live across it (the store executes regardless of who reads it).
        var conflict = names.ToDictionary(x => x, _ => new HashSet<string>());
        void Interfere(string a, string b)
        {
            if (a != b) { conflict[a].Add(b); conflict[b].Add(a); }
        }
        void InterfereAll(HashSet<string> set)
        {
            var arr = set.ToList();
            for (int i = 0; i < arr.Count; i++)
                for (int j = i + 1; j < arr.Count; j++)
                    Interfere(arr[i], arr[j]);
        }
        for (int s = 0; s < n; s++)
        {
            if (backedgeStates.Contains(s))
            {
                // re-execution defeats the ordered walk: everything referenced or
                // live in the state interferes pairwise
                var all = new HashSet<string>(liveIn[s]);
                all.UnionWith(liveOut[s]);
                foreach (var refs in stateRefs[s]) foreach (var r in refs) all.Add(r.Name);
                InterfereAll(all);
                continue;
            }
            var live = new HashSet<string>(liveOut[s]);
            for (int k = stateRefs[s].Length - 1; k >= 0; k--)
            {
                var refs = stateRefs[s][k];
                foreach (var w in refs)
                {
                    if (!w.Write) continue;
                    foreach (var v in live) Interfere(w.Name, v);
                    foreach (var o in refs) Interfere(w.Name, o.Name);
                }
                foreach (var r in refs) if (r.Write && !r.Cond) live.Remove(r.Name);
                foreach (var r in refs) if (!r.Write || r.Cond) live.Add(r.Name);
            }
        }

        // The entry defines every seeded name before state 0 runs - each seeding
        // store is a def at entry, so entry defs interfere with each other and
        // with everything live into state 0 (a parameter dead at entry must
        // still not land in a slot the seeding order then clobbers).
        var entryLive = new HashSet<string>(liveIn[0]);
        entryLive.UnionWith(entryDefs);
        InterfereAll(entryLive);

        return conflict;
    }
}
