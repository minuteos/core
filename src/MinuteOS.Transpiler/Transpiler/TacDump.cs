using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis;

namespace MinuteOS.Transpiler;

/// <summary>
/// DUMP_IR=1: dumps each analyzed per-body IR as the middle-end pass completes
/// it - before a character of that member's C++ exists. Deliberately
/// target-free: it reads only the BodyIr (typed payloads, slot names, CFG,
/// analyses) and the C# SOURCE text of deferred nodes; it never touches the
/// type mapper, the part expansion, or any renderer. If this class ever needs
/// a C++ facility, the payload rule has been broken
/// (docs/transpiler-architecture.md "Compiler phases").
/// </summary>
static class TacDump
{
    public static void Dump(string member, BodyIr ir, AsyncShape? shape,
        IReadOnlyCollection<ISymbol> frameLocals, TextWriter w)
    {
        w.WriteLine($"=== {member} ===");
        if (shape != null) w.WriteLine($"realization evidence: {shape}");
        if (frameLocals.Count > 0)
            w.WriteLine($"framed: {string.Join(", ", frameLocals.Select(f => f.Name).OrderBy(x => x, StringComparer.Ordinal))}");
        for (int i = 0; i < ir.States.Count; i++)
        {
            var marks = new List<string>();
            if (ir.Group[i] != i) marks.Add($"group s{ir.Group[i]}");
            if (ir.ResumeStates.Contains(i)) marks.Add("resume");
            if (ir.Backedges.Contains(i)) marks.Add("backedge");
            var succ = i < ir.Succ.Count ? $" -> [{string.Join(",", ir.Succ[i].OrderBy(x => x))}]" : "";
            w.WriteLine($"s{i}{(marks.Count > 0 ? $" ({string.Join(", ", marks)})" : "")}{succ}:");
            foreach (var instr in ir.States[i])
                w.WriteLine($"  {Line(instr)}");
        }
        w.WriteLine();
    }

    static string Line(Instr instr)
    {
        var head = instr switch
        {
            { Term: not null } => Term(instr.Term),
            { Stmt: not null } => $"stmt {Src(instr.Stmt)}",
            { Line: not null } => $"parts {Parts(instr.Line)}",
            _ => "?",
        };
        var refs = instr.Refs.Length > 0
            ? $"  refs[{string.Join(" ", instr.Refs.Select(r => $"{(r.Write ? "w" : "r")}{(r.Cond ? "?" : "")}:{r.Name}"))}]"
            : "";
        var edges = instr.Edges != null ? $"  edges[{string.Join(",", instr.Edges)}]" : "";
        return head + refs + edges;
    }

    static string Term(DrTerm t) => t switch
    {
        DrJump j => $"jump s{j.Target}",
        DrGoto g => $"goto s{g.Target}",
        DrBranch b => $"branch {Parts(b.Cond)} ? s{b.True} : s{b.False}",
        DrComplete c => $"complete {Parts(c.Value)}",
        DrForward f => $"forward {Src(f.Expr)}",
        DrPacked p => $"packed {Src(p.Expr)}",
        DrThrow th => $"throw {Src(th.Type)} {Parts(th.Value)}",
        DrSuspend sp => $"suspend {Parts(sp.Wait)} resume s{sp.Resume}",
        DrDispatch d => $"dispatch {Parts(d.Value)} "
            + string.Join(" ", d.Sections.Select(sec =>
                $"[{string.Join("|", sec.Labels.Select(l => l == null ? "default" : Src(l)))} -> s{sec.Target}]"))
            + $" after s{d.After}",
        _ => t.GetType().Name,
    };

    static string Parts(IReadOnlyList<object> parts) => string.Join(" ", parts.Select(Part));

    static string Part(object p) => p switch
    {
        string s => Quote(s),
        SlotPart sp => $"slot({(sp.Write ? "w" : "r")}:{sp.Raw})",
        ExprPart ep => $"{ep.Mode.ToString().ToLowerInvariant()}({Src(ep.Node)})",
        BareLocalDeclPart b => $"decl({b.Name})",
        StmtLine sl => Parts(sl.Value),
        AssignLine a => $"{Parts(a.Target)} {a.Op} {Parts(a.Value)}{(a.CloseBrace ? " endawait" : "")}",
        DeclInitLine di => $"decl({di.Decl.Name}) = {Parts(di.Init)}",
        StackAllocLine s => $"stackalloc({s.Name})[{Part(s.Size)}]",
        OpVal ov => $"{ov.Source switch
        {
            BinaryExpressionSyntax b => b.OperatorToken.Text,
            PrefixUnaryExpressionSyntax u => u.OperatorToken.Text,
            CastExpressionSyntax c => $"cast({Src(c.Type)})",
            AssignmentExpressionSyntax a => a.OperatorToken.Text.TrimEnd('='),
            _ => "op",
        }}({string.Join(", ", ov.Operands.Select(Part))})",
        StoreVal sv => $"store({Src(sv.Source.Left)} {sv.Source.OperatorToken.Text} {(sv.Old != null ? $"old({Part(sv.Old)}) " : "")}{Part(sv.Value)})",
        CallVal cl => $"call({Src(cl.Call.Expression)})({string.Join(", ", cl.Args.Select(Part))})",
        TruePart => "true",
        BraceClose => "endawait",
        ResultCastPart rc => $"rescast({Parts(rc.Inner)})",
        ResPart r => $"res({r.V}{(r.As != null ? $" as {r.As}" : "")})",
        WaitPart wp => $"wait({wp.Result}{(wp.Factory != null ? $"/{wp.Factory}" : "")}{(wp.Arg != null ? $" {Src(wp.Arg)}" : "")})",
        AwaitCallPart a => $"awaitcall({Src(a.Inv)}{(a.Resume is int r ? $" resume s{r}" : "")})",
        AwaitCheckPart c => $"check({c.Check}{(c.Check == AwaitCheck.SuspendRegister ? $" s{c.Resume}" : "")})",
        // Fail loud like the back end's ExpandPart: a new part record forgotten
        // here must not silently rot the DUMP_IR diagnostic into a bare type name.
        _ => throw new InvalidOperationException($"TacDump: unhandled IR part {p.GetType().Name}"),
    };

    static string Src(SyntaxNode n) => Quote(n.ToString());

    static string Quote(string s)
    {
        s = s.Replace("\r", "").Replace('\n', ' ');
        if (s.Length > 72) s = s[..69] + "...";
        return $"`{s}`";
    }
}
