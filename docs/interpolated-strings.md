# Interpolated strings

`$"tick={n}"` was C# sugar the transpiler rejected (it fell into the catch-all
unsupported-expression throw in `CppCodeGenerator.TranslateExpression`). This is
the contract for making it useful — **status: implemented** (the handler
lowering and the constant fold; the recorded debts below still throw loud).

## The constraint

The image is `-nostdlib`: no heap, no `std::string`. C#'s own interpolation
lowerings all allocate — `string.Format`, `DefaultInterpolatedStringHandler`,
`FormattableString`, `IFormattable` — so none of them can be the target. An
interpolated string that produces a `string` value has nowhere to put the
bytes and stays a hard error.

What *is* viable is the C# 10 **interpolated string handler**: a caller-owned
value struct the formatted pieces are appended into, in place, with no
allocation. Roslyn already does the entire binding for it — splitting the
literal runs from the holes, resolving which `AppendFormatted` overload each
hole takes, computing the literal length and hole count. The transpiler's job
shrinks to emitting the call sequence Roslyn validated. No `%d` guessing, no
format-spec table (a table would be a liability, and lossy against C# format
semantics); the handler decides how each type renders and where the bytes go
(a fixed stack buffer, a UART FIFO, a trace ring).

## The rule

An `InterpolatedStringExpressionSyntax` is accepted in exactly two positions:

1. **It targets an interpolated string handler parameter** — the target
   parameter's type carries `[InterpolatedStringHandler]` and the conversion
   Roslyn picked is the handler conversion. This is the runtime path (below).
2. **It is a compile-time constant** (every hole folds to a constant) —
   `SemanticModel.GetConstantValue` has a value. Emit that value as a plain
   C++ `const char*` literal, exactly as a `"..."` literal is emitted today.
   Free and always correct; independent of any handler.

Anything else — a `string`-typed interpolation, `FormattableString`,
`IFormattable`, an interpolation passed where a `string` is expected — throws
`TranspileException` with the source location and points at the handler
pattern. Fail loud: silently dropping to `""` or a raw concat compiles and
misbehaves.

## The handler surface

The handler is authored in the dialect as an ordinary value struct; nothing
new is injected. Roslyn's own overload resolution is the gate, so the shape is
just what C# requires of any handler:

```csharp
[InterpolatedStringHandler]
public ref struct LogHandler
{
    // Roslyn passes the two constants it computed; extra leading params are
    // supplied via [InterpolatedStringHandlerArgument] on the sink method.
    public LogHandler(int literalLength, int formattedCount, Uart port) { ... }

    public void AppendLiteral(string s) { ... }          // one literal run
    public void AppendFormatted<T>(T value) { ... }       // a hole, no clauses
    public void AppendFormatted<T>(T value, int alignment) { ... }        // {x,8}
    public void AppendFormatted<T>(T value, string format) { ... }        // {x:X4}
    public void AppendFormatted<T>(T value, int alignment, string format) { ... }
}

public static void Log(Uart port,
    [InterpolatedStringHandlerArgument("port")] LogHandler message) { ... }
```

- `System.Runtime.CompilerServices.InterpolatedStringHandlerAttribute` and
  `InterpolatedStringHandlerArgumentAttribute` live in the net10.0 BCL the
  compilation already references — no dialect injection, unlike `[Worker]` etc.
- `ref struct` is the honest shape (stack-only, no escape) but not required by
  the transpiler; a plain value struct maps the same way (`T? = T*` rules do
  not apply — it is non-nullable, so by value).
- The struct provides only the `AppendFormatted` overloads it actually needs;
  the compile gate rejects a hole whose shape has no matching overload before
  the transpiler ever sees it.

## The lowering

At an accepted handler position the emitted C++ mirrors what C# does under the
hood: materialize the handler, run the appends in source order, hand the
materialized handler to the sink.

For `Log(port, $"tick={n,4:X}")`:

```cpp
LogHandler __h0(/*literalLength*/ 5, /*formattedCount*/ 1, port);
__h0.AppendLiteral("tick=");
__h0.AppendFormatted(n, 4, "X");
Log(port, __h0);
```

- `literalLength` is the summed decoded length of the literal runs; both
  constants are computed the same way Roslyn computes them and emitted as
  literals.
- Each `InterpolatedStringContentSyntax` maps one-to-one: an
  `InterpolatedStringTextSyntax` → `AppendLiteral(<decoded run>)` (the token's
  `ValueText`, so `{{`/`}}` are already unescaped to `{`/`}`); an
  `InterpolationSyntax` → `AppendFormatted(<expr>[, <alignment>][, "<format>"])`
  where the alignment clause is the constant `,N` and the format clause the
  `:fmt` text as a string literal. The argument shape re-resolves to the same
  overload Roslyn bound, because the compile gate already proved it exists.
- `[InterpolatedStringHandlerArgument("port")]` names sink parameters (or `""`
  for the receiver) that Roslyn threads into the handler constructor after the
  two synthesized ints; those are read off the attribute and emitted as the
  trailing ctor args in the order listed.
- Materializing a temp and running statements *before* the call is a
  statement-level concern — it composes with the existing TAC statement split
  (`SplitExpr`/`_stmtSplit`): the append run is hoisted ahead of the call and
  the temp substituted as the argument, exactly as a split subexpression is
  hoisted today. An interpolation in a non-splittable position (a field
  initializer, a header-inline expression body) is rejected loud rather than
  emitted wrong.

## Recorded debts

Carried deliberately; each fails loud, none emits silently-wrong code:

- **Conditional appends.** C# lets `AppendLiteral`/`AppendFormatted` return
  `bool` to short-circuit a formatting failure, lowering to an `&&` chain plus
  a `TryAppend`-style enable flag. The first cut requires `void` Append methods
  (unconditional) and rejects a `bool`-returning handler. Lifting this is a
  later step, tracked here.
- **`AppendFormatted(ReadOnlySpan<char>)` / string-hole fast paths.** Only the
  generic `AppendFormatted<T>` family is lowered first; the span overloads are
  a follow-up.
- **Handler as a non-argument target** (`LogHandler h = $"...";` — a local of
  handler type). Legal C# but needs the same materialization outside a call;
  deferred until the in-call path is proven.

## Where it lives

`CppCodeGenerator`: `TranslateExpression` routes an interpolation to
`TranslateInterpolatedString` (constant fold, else the reject); `SplitVal`
routes the handler case to `MaterializeInterpolation`, which emits the ctor +
append run through `WriteRaw` (routed to the async state sink like every other
TAC step) and returns the handler temp as a primary leaf. `HandlerThreadArgs`
/ `ThreadArg` read `[InterpolatedStringHandlerArgument]`; `LiteralRun` collapses
the doubled braces `ValueText` leaves; `CppStringLiteral` re-escapes.

## Verification

Per `CLAUDE.md`, an emission change ships with exact-string tests and clears
the gates:

- Exact-string emission tests in `tests/MinuteOS.Transpiler.Tests`
  (`Transpile_InterpolatedString_*`): the `AppendLiteral`/`AppendFormatted`
  sequence and the two synthesized constants for a representative interpolation
  (literal run, `{n,4:X}` alignment+format, `{{ok}}`→`{ok}`); the
  constant-fold-to-literal case; and the fail-loud throws (`string`-typed
  target, `bool`-returning handler) with the source location in the message.
- The first runtime handler is the ITM debug logger (`components/cortex-m/`,
  `Itm` + `DebugLine`/`Debug`): `Debug.Line($"…")` expands the holes at compile
  time into direct stimulus-port writes — no runtime format parse, no `va_list`,
  the v2 answer to 1.x's `DBG()`/`vformat`. `samples/boot` traces its verdict
  through it, so the boot gate now compiles, links and boots that path on both
  toolchains. The formatted bytes are pinned by a host-capture check (the
  transpiled `Debug.cpp` compiled against a capturing `Itm::Write`):
  `$"boot ok={ok} …"` renders `boot ok=true initseq=3 verdict=ff done=7\n`.
  ITM output is not observable under QEMU (it models no ITM); a Renode trace
  model captures the stimulus port for a live end-to-end.
