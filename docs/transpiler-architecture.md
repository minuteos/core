# The transpiler — architecture

`minute-cs` transpiles the minute-cs C# dialect to bare-metal C++. This is the
map of how a source file becomes a `.h`/`.cpp` pair. The governing contracts
for the pieces live in their own docs — this one is the wiring diagram and the
index into them.

- Flow analysis / the per-body IR: `tac-ir.md`
- The async state-machine lowering: `async-lowering/direct-resume.md`
- The `[Worker]` stackful lowering: `workers.md`
- What renders where (header vs impl, inlining): `emit-policy.md`
- The dialect surface: `dialect.md`

## Ground rules

- **Roslyn is the front end.** The transpiler never parses C# itself. It builds
  a real `CSharpCompilation` with a full semantic model and **fails hard** if
  the input does not compile — a missing reference or unresolved symbol aborts
  transpilation, it never guesses (`CSharpToCppTranspiler`).
- **Whole-program.** All input files compile as one unit, so cross-file symbols
  resolve; `[Init]`/`[Handler]` collection and the can-throw closure see the
  entire program.
- **Fail loud.** An unsupported construct throws `TranspileException` with the
  source location. Silently dropping a statement emits code that compiles and
  misbehaves — never done.
- **One substrate.** Every method body — however it is lowered — builds the same
  per-body IR (`tac-ir.md`); flow analysis reads that, and emission derives
  from it.

## Top-level pipeline

`CSharpToCppTranspiler.Transpile(files)` orchestrates the whole run.

```mermaid
flowchart TD
    src["Source files (.cs)<br/>+ injected dialect surface<br/>(attributes / Async / Ptr)"]
    parse["Roslyn parse<br/>CSharpSyntaxTree"]
    comp["CSharpCompilation + SemanticModel"]
    gate{"Compiles clean?"}
    fail["throw TranspileException<br/>(never guess)"]

    subgraph WP["Whole-program analyses"]
        tmap["CppTypeMapper<br/>(TypeMap)"]
        throwA["ThrowAnalyzer<br/>can-throw closure"]
    end

    subgraph PER["Per file"]
        hdr["CppHeaderGenerator<br/>→ File.h"]
        impl["CppImplementationGenerator<br/>→ File.cpp"]
    end

    units["Whole-program units<br/>[Init] → minuteos_init()<br/>[Handler] → vector table"]
    out["OutputFiles (.h / .cpp)"]

    src --> parse --> comp --> gate
    gate -- no --> fail
    gate -- yes --> WP
    WP --> PER
    PER --> units --> out
```

The injected surface trees (`AttributesSource`, `AsyncSurfaceSource`,
`PtrSurfaceSource`) give the semantic model the dialect's attributes and async
intrinsics without the caller supplying them; those trees are never emitted.
`CppBackend` selects compiler-specific syntax (the `gnu`/`clang` `musttail`
attribute, placement attributes).

## Compiler phases — and where they blur

Read against a textbook front-end / middle-end / back-end split, the phases
line up only partway, and it is worth naming the seam rather than drawing over
it:

- **Front end** — Roslyn: parse + a fully-resolved semantic model. Clean.
- **Whole-program middle end** — `ThrowAnalyzer` (the can-throw closure) and the
  `[Init]`/`[Handler]` collection run once over the whole compilation, before
  any file is emitted. Clean.
- **Per-body middle end + back end — fused.** The per-body IR (build walk → CFG
  → framing/liveness/slot-coloring) is **built inside**
  `CppImplementationGenerator`, interleaved with emission, per method, during
  the `.cpp` walk. There is no point where a finished IR is handed to a separate
  printer.

Two consequences the boxed diagrams make look cleaner than they are:

1. **The async *shape* is decided syntactically, upstream of the IR.**
   `AsyncClassifier.Classify` counts awaits and checks tail position to pick
   framed / frameless / worker *before* any IR exists. The method's nature does
   **not** fall out of IR decomposition — only the *framing* (which locals need
   a heap slot) does, and even that analysis runs inside the emitter.
2. **`CppImplementationGenerator` is not a pure back end** — it is the per-body
   middle end and the back end in one pass.

This is path-dependence, recorded rather than hidden (`tac-ir.md`): the IR was
born inside the async lowering — the one path that structurally needed a CFG to
state-split — so it lives *inside* the emitter instead of above it.

**The target** is the layering you would expect: build the per-body IR for every
body as a middle-end phase, let framed-vs-frameless fall out of whether its CFG
needs state-splitting, run every analysis (throw, framing, ownership/escape) on
that IR, and leave the C++ generator a pure back end that consumes it. The M3
inversion — now that *every* body builds the IR (§"The per-body IR") — is what
makes that lift possible; it is the next structural move, not yet taken.

## Member dispatch (the impl generator)

`CppImplementationGenerator.Generate` walks the type members and routes each to
its emitter. The header generator runs the same walk for declarations; this is
the definition (`.cpp`) side.

```mermaid
flowchart TD
    member["Type member"]
    member --> ctor["Constructor → GenerateConstructorImpl"]
    member --> op["operator → GenerateOperatorImpl"]
    member --> prop["property → GeneratePropertyImpl<br/>(get / set accessors)"]
    member --> method["method → GenerateMethodImpl"]

    method --> isAsync{"async / [Worker] /<br/>bare Task?"}
    isAsync -- no --> sync["synchronous body"]
    isAsync -- yes --> classify["GenerateAsyncMethodImpl"]

    classify --> worker{"[Worker]?"}
    worker -- yes --> wk["worker (stackful)"]
    worker -- no --> shape["AsyncClassifier.Classify"]

    shape --> framed["Framed<br/>(a real suspension)"]
    shape --> frameless["NoSuspend / TailSuspend / Forward<br/>(frameless)"]

    ctor --> ir
    op --> ir
    prop --> ir
    sync --> ir
    wk --> ir
    frameless --> ir
    framed --> framedpipe["Framed pipeline<br/>(state machine + frame)"]
    framedpipe --> ir["The per-body IR"]
```

`AsyncClassifier.Classify` picks the async shape from the awaits it finds:

| Shape | When | Lowering |
|---|---|---|
| `NoSuspend` | `async`, no await | frameless, completes inline |
| `TailSuspend` | one suspend-intrinsic await in tail position | frameless, direct `_ASYNC_RES` |
| `Forward` | bare `Task`-returning, every return frameless-forwardable | frameless, forwards the task |
| `Framed` | anything that genuinely suspends mid-body | frame + state machine |
| `[Worker]` | marked worker | stackful, own private stack |

Every one of these now builds the per-body IR. What differs between them is only
**framing** (does the body need a heap frame across a suspension) and **which
terminators close a body** — the walk itself is shared.

## The per-body IR

This is the heart, and its contract is `tac-ir.md`. A body is walked once into a
typed instruction stream over a sub-state CFG; analyses read that; emission folds
it back to C++.

```mermaid
flowchart TD
    body["Method body"]
    build["Build walk (EmitStatement)<br/>• split expressions into typed TAC steps<br/>• dissolve control flow into sub-state blocks<br/>• close states with typed terminators"]
    body --> build

    build --> framedQ{"Framed?"}

    subgraph ANALYZE["Framed-only analyses"]
        cfg["DeriveCfg<br/>(edges from terminators)"]
        frame["Framing decision<br/>(local crosses ≥2 groups → frame slot)"]
        color["Liveness + slot coloring<br/>(ComputeFrameSlots)"]
        cfg --> frame --> color
    end

    framedQ -- yes --> ANALYZE
    framedQ -- "no (sync / worker / frameless)" --> print
    ANALYZE --> print

    print["Print (PrintChain)<br/>• re-fold groups → structured C++<br/>• TacIr.Fold diamonds → source operators<br/>• terminators → returns / transitions"]
    print --> cpp["C++ text"]
```

Terminators (`TacIr.cs`, the `DrTerm` family) are how a state closes, and they
are where the lowerings differ:

| Terminator | Renders as | Used by |
|---|---|---|
| `DrComplete` | `return <v>;` (sync) · `_ASYNC_RES(v, Complete)` (worker/frameless) · `_drComplete(...)` (framed) | every lowering |
| `DrRaw` | a verbatim `return …;` its parts already spell | `[Packed]` return, frameless forward, frameless tail suspend |
| `DrThrow` | `_ASYNC_RES(v, ExceptionType)` · `_drThrow(...)` | worker / frameless / framed |
| `DrJump` / `DrGoto` / `DrBranch` | fold target, `goto`, or a `musttail` state transition | dissolved control flow |
| `DrSuspend` | `f.__dr.suspended = true; _drSuspend(&resume, …)` | framed suspension points |
| `DrDispatch` | a real C++ `switch` | dissolved switch |

Only **framed async** builds separate state functions and runs the framing /
liveness / slot-coloring analyses (a value that lives across a suspension needs
a heap-frame slot). Sync, worker, and frameless bodies are a **single group**
printed inline in one function with framing off — the same walk, no frame.

`GenerateBlock` (the base `CppCodeGenerator`) is no longer a body emitter: it
survives only as the renderer the IR path calls back into for a **deferred
atom** — an `unsafe`/`try`/bare nested block the IR keeps opaque. No full body of
any kind flows through it.

## Shared base: `CppCodeGenerator`

Both generators extend `CppCodeGenerator`, which owns the expression translation
every body shares: `TranslateExpression`, and `SplitExpr` (= `TacIr.Val` over the
split of an expression). So expression-level TAC splitting is common to all
bodies; the per-body **structural** IR (instruction stream + CFG) is the layer
`CppImplementationGenerator` adds on top.

## Key files

| File | Role |
|---|---|
| `CSharpToCppTranspiler.cs` | orchestration: Roslyn compile, fail-hard gate, per-file + whole-program emit |
| `AsyncClassifier.cs` | picks the async shape (Framed / NoSuspend / TailSuspend / Forward) |
| `ThrowAnalyzer.cs` | whole-program can-throw closure (elides await-site exception checks) |
| `CppCodeGenerator.cs` | shared base: expression translation + `SplitExpr`, deferred-atom statement emission |
| `CppImplementationGenerator.cs` | the `.cpp` side: member dispatch, all body lowerings, the per-body IR build + print |
| `CppHeaderGenerator.cs` | the `.h` side: declarations, inline bodies, includes |
| `TacIr.cs` | the typed TAC instructions and `DrTerm` terminators, and the fold-to-C++ printer helpers |
| `CppTypeMapper.cs` / `TypeMap.cs` | C# type → C++ type mapping |
| `MemberMarkers.cs` | reads the dialect attributes (`[Worker]`, `[Packed]`, `[Operator]`, placement, …) |
| `WholeProgramUnits.cs` | `[Init]` → `minuteos_init()`, `[Handler]` → the flash vector table |
| `ReferenceGen/*` | generates C# reference assemblies from native C++ headers (the reverse direction) |

## Invariants

- Splitting never changes evaluation order or evaluates anything the source
  would not (`tac-ir.md`).
- Folded is always correct; splitting is analysis precision.
- `-Os` output is byte-comparable before/after a splitting change — the boot
  gate and `size-compare` enforce it. Source reshaping (the `for` rewrite, arm
  braces, temp splits) is size-neutral because the optimizer folds it back.
