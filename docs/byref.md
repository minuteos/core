# By-reference classes — design study

**Status: accepted.** The five decisions at the end are taken, all as
recommended, and the sequence is walked: **steps 0 to 6 are shipped**, each
as far as its own text below says. It is the design pass `memory.md` ("The larger arc",
sequencing step 3) and `dialect.md` ("Value vs reference") called for
before the class default flips from value to reference.

## The question

Today a C# `class` is a C++ value class, and `?` carries two things at once:
nullability *and* the value/pointer choice (`T` a value, `T?` a pointer). The
intended end state is C#'s own model: a class is a **reference** unless
marked `[ByVal]`, and `?` means only "may be null". The tiers exist to make
that affordable without a GC: a non-escaping object in place (Tier 0), a
single-owner one in a typed pool with a placed release (Tier 1), a shared one
collected (Tier 2), anything else a loud error.

The plan gated the flip on Tier 1 "proving robust". So the real question is
narrower than "what does the flip look like": **can the tiers, as shipped,
carry ordinary reference-style code - and if not, exactly what is missing?**
That was measured before anything was designed.

## Measured

### 1. How minuteOS code uses objects (the 1.x library)

The dialect's own corpus is about a thousand lines, so the evidence for how
real code is shaped is the 1.x C++ library (`minuteos/lib`, 124 files,
11,608 lines):

- **Heap allocation is rare and is all infrastructure.** Every allocation
  site in the library belongs to one of eight kinds of object: tasks, async
  frames, workers, the worker switch context, event handlers, pipe segments,
  referenced pipe segments, linked-list nodes. Each is an intrusive node
  owned by the container that links it.
- **Everything else is composed by value** (`DuplexPipe { PipeReader reader;
  PipeWriter writer; }`) or is a static singleton (`Scheduler::s_main`,
  `PipeAllocator::s_default`).
- **Stored references are non-owning and point at long-lived objects**: a
  `Pipe` holds a `PipeAllocator&`, a `PipeReader` a `Pipe*`. Outside the
  intrusive links, no stored pointer owns what it points at.
- **Small value types are copied freely**: `Timeout`, `PipePosition`, `Span`,
  `Buffer`, `Version32`, the vectors, the iterators.

So a reference default serves this code only if a composed member costs what
it costs by value, a static object is just static storage, and a stored
non-owning reference to something long-lived is legal. Pool allocation is
the exception, not the mechanism.

### 2. How the C# corpus names classes

A throwaway pass over every program the test suite compiles (367 programs)
and over the boot tree classified each user class by how it is used:

| | tests | boot tree |
|---|---|---|
| class declarations | 629 | 7 |
| type never named (holders of static methods) | 383 | 0 |
| named only as `T?` (pointer) | 154 | 2 (`TCB`, `SysTickRegs`) |
| `[Collected]` | 54 | 1 (`GcNode`) |
| native stubs (`[CppName]`) | 12 | 3 (`Span`, `ReadOnlySpan`, `MemPool`) |
| value-natured: copied, returned by value, or with operators | 17 | 0 |
| stored by value, never copied | 9 | 1 (`KernelTest`) |

The corpus already writes `T?` almost everywhere it names a class: 26 of 629
test classes, and one in the boot tree, are ever used by value. The flip is
therefore **not a migration problem**. What it changes is the language new
code is written in.

### 3. The livability probe: 10 of 21 everyday idioms compile

`docs/byref/idioms.py` runs 22 ordinary object idioms through the transpiler,
written in today's pointer spelling so they exercise the tiers as shipped.
One of them (a local object stored into a static) must be refused. Of the
other 21, **10 pass**:

| idiom | today | what it needs |
|---|---|---|
| local object, used and dropped | pass | |
| passed to a function that only reads it | pass | |
| call on a temporary (`new Engine().Rpm()`) | pass | |
| object created inside a loop body / an `if` | pass | |
| factory result used and dropped | pass | |
| composition with the `[Owned]` pin | pass | (pool-allocates each member, see 4) |
| method passing `this` to a helper | pass | |
| object alive across an `await` | pass | |
| non-nullable local (`Engine e = new Engine()`) | pass | (as a value today) |
| alias in a second local (`Engine? g = e;`) | **fail** | borrow locals |
| temporary as an argument (`Use(new Engine())`) | **fail** | temporaries |
| local reassigned to a second object | **fail** | per-site storage |
| conditional choice between two `new`s | **fail** | per-site storage |
| virtual call on a local object | **fail** | override closure in the escape summary |
| factory result inside an `if` | **fail** | block-scoped owners |
| composition: field built in the constructor | **fail** | inline members |
| composition: field initializer | **fail** | inline members |
| static singleton (`static Bus? bus = new Bus()`) | **fail** | static storage |
| collaborator injected through the constructor | **fail** | stored borrows |
| getter exposing a member object | **fail** | borrowed returns |

Half of everyday object code is rejected. Flipping the default today would
turn that half into errors on the first line of any new program.

### 4. What a composed member costs when it is pool-owned

`Car` holding an `Engine` and a `Gear`, produced by a factory and used once,
compiled for Cortex-M3 at `-O3 -Os`:

| members are | code | RAM |
|---|---|---|
| embedded in `Car` (today's by-value fields) | 104 B | 16 B (one pool block) |
| pool-owned (`[Owned]`, the only composition the tiers accept) | 162 B | 48 B (three pool blocks) |

A 4-byte member costs a 16-byte pool block plus a 4-byte pointer, about 29
bytes of code to allocate and construct it, and a release at every exit of
every consumer. On a default that makes every composed object a reference,
that is the price of each `new` in a constructor unless members embed.

### 5. The Tier 1 emission has never been compiled

Building that example was the first time Tier 1 output met a C++ compiler:
the boot sample uses neither Tier 0 nor Tier 1, and the tests pin emitted
text. Three defects, all on `main`:

1. **No allocator declaration.** A translation unit that pool-allocates but
   has no async method includes only its own header; `MemPoolGet` is
   undeclared (the ABI header is added for async signatures only).
2. **Private members in a consumer's release.** The release a consumer
   emits for a container walks its owned fields from outside the class
   (`Free(c->e)`); C# fields default to private, so it does not compile. It
   is the defect `GcTables` hit in Tier 2, unfound here because nothing
   compiled it.
3. **Producer of a later-declared class.** A one-line producer is emitted
   inline in the header; when its class is declared further down the file,
   `new (...) Car()` names an incomplete type.

None is deep. Together they say Tier 1 has not "proved robust" in the sense
the plan meant, and that the flip's first step is to make it prove it.

## The model: two object models, one attribute apart

The corpus and the kernel suggest a cleaner cut than "value versus
reference". There are two *object models*, and the choice is who is
responsible for a lifetime.

- **A reference class** (the default) is C#'s object: an identity, born by
  `new`, never copied. Its storage and lifetime are the transpiler's proof -
  Tier 0, 1, 2, or an error. No raw pointer to one exists: every value of
  its type comes from a `new` (or is `null`), so the analysis is total.
- **A `[ByVal]` class** is C++'s object, **exactly today's dialect**: `T` is
  a value, `T?` is a raw pointer whose lifetime is the programmer's, and a
  `new` bound to a `T?` engages the tiers as it does now. It is the model
  for small values that are copied (`Timeout`, `Version32`), for hardware
  (`SysTickRegs`), and for the kernel's manually managed intrusive nodes
  (`TCB`) - the code that *is* the allocator cannot be written under one.
  A C# `struct` is the same model without inheritance or a pointer form. A
  native stub (`[CppName]` on a class) is a C++ type by definition and needs
  no mark.

| | reference class `C` | `[ByVal]` class `V` |
|---|---|---|
| `T` | `C*`, never null | `V`, a value |
| `T?` | `C*`, may be null | `V*`, a raw pointer |
| `new T(...)` | an object; the tiers place it | a value (or, bound to `T?`, as today) |
| `a = b` | rebinds: `a` now borrows what `b` names | copies |
| argument | a borrow | a copy (`T`) or a pointer (`T?`) |
| `a == b` | identity | the type's `==`, called by name (`op_Equality`) |
| copy | never: the emitted class deletes its copy operations | freely |

Because `[ByVal]` is today's contract verbatim, marking a class `[ByVal]`
changes nothing about it, and the migration (below) is that marking. A
hierarchy has one model: a class and its base agree.

`?` on a reference class changes no storage - both spellings are a pointer -
so it is free to mean only nullability. Enforcing it (C#'s nullable
warnings as errors for reference classes) is a natural follow-up and is not
part of this design.

## Where a reference object lives

Every `new C(...)` of a reference class gets its storage from where it is
born. All five rows are shipped, in today's `T?` spelling: rows 1, 4 and 5
by the tiers, rows 2 and 3 by step 1.

| born as | storage | lifetime | cost over a value |
|---|---|---|---|
| a local that does not escape | the stack or async frame (Tier 0) | the scope / activation | none |
| a `readonly` field, by `new` in its initializer or constructor | **inline in the containing object** | the container's | none |
| a `static readonly` field | **static storage** | the program's (*immortal*) | none |
| a producer's return, an `[Owned]` field or parameter | a typed pool (Tier 1) | until its placed release, or until its slot lets go (`handoff.md`) | a block and a pointer |
| an instance of a `[Collected]` class | the collected arena (Tier 2) | while reachable | a header word |
| anything else | - | - | a transpile error |

## The three mechanisms that do not exist yet

### A. Inline members

A field of reference type that is `readonly`, and assigned a `new` of one
concrete type - in its initializer, or exactly once at the top level of
every constructor (the definite-assignment contract `[Owned]` fields
already enforce) - is **inline**: its object is embedded in the container
and constructed in place where the assignment stands. No pool block, no
pointer slot, no release; reading the field yields the embedded object's
address, a constant offset from `this`. The layout is the by-value layout,
and so is the cost: the 104 bytes of measurement 4, not the 162.

- `readonly` is the declaration-level signal. `memory.md` requires a field's
  ownership to be visible at its declaration, never inferred from a
  distance; C#'s own keyword says "this member is this object's, for its
  whole life" without a new attribute.
- The embedded storage takes the *created* type (`readonly Shape s = new
  Circle()` embeds a `Circle`), as Tier 0 backings already do.
- A `static readonly` field is the same thing in static storage - and its
  object is **immortal**, which mechanism B builds on.
- A container's teardown descends into an inline member only when that
  member (transitively) holds pool-owned fields.
- A non-`readonly` field of reference type is either `[Owned]` (pool-owned,
  as shipped) or a **borrow field** (B).

**Shipped (step 1, `InlineMembers.cs`).** In today's spelling the field is
`readonly T? f`, and it is claimed by its births: an initializer that is a
`new`, or a top-level `f = new ...` statement in a constructor. A `readonly`
pointer field that is never given a `new` is untouched (it is B's borrow
field in waiting), and a non-`readonly` one fails loud as before.

- *Emission.* An initializer-born member is a plain member of the created
  type with that initializer (`Engine e = Engine(7);`), read as `&e`. A
  constructor-born one is raw storage - bytes
  (`alignas(Engine) char e[sizeof(Engine)];`), which nothing constructs
  implicitly - placement-constructed by the statement that assigns it
  (`new (e) Engine(r);`): in the body, not the member-init list, so its
  arguments may read what earlier statements wrote, and its class needs no
  default constructor. It reads as `(Engine*)e`. Either read is cast to
  the declared type when the created one differs: C# bound the members
  that follow against the declared type, and a derived class that hides
  one must not capture the access.
- *Statics* are the same raw storage, sized out of line: the class declares
  `static char bus[];` and its `.cpp` defines
  `alignas(Bus) char W::bus[sizeof(Bus)];`, so it needs no initializer and
  the type need not be complete where the member is declared - a class can
  hold the static instance of itself, the singleton of measurement 1. The
  class carries a public `__cctor()` that
  placement-constructs its static inline members in declaration order, and
  the generated `minuteos_init()` calls every class's `__cctor` - in
  qualified-name order - ahead of every `[Init]` method. A program with a
  static inline member therefore has an init unit even without an `[Init]`.
  The object is immortal: its address may be returned or stored freely.
- *Contract* (`OwnedContract.ValidateInlineMembers`, program-wide before
  anything else): constructed exactly once on every construction path - the
  initializer alone, or one top-level assignment in every constructor, never
  both, no `: this(...)` delegation, no use before the assignment completes -
  always as the same created type, with no `return` ahead of the assignment
  (a hole the `[Owned]` field contract had too, closed for both); a class
  container only; no embedding cycle; and, for an instance member, a
  constructor that does not keep `this` (`memory.md`, Tier 0 - the object
  dies with its container, where a static one is immortal) and a
  created type declared before its container when both are in one file
  (the header follows source order, and embedding needs the type
  complete). An instance member obeys the `[Owned]` field's use rules, since its
  object dies with the container too: member access and caged arguments
  borrow, any other use fails loud.
- *Teardown.* "Carries owned fields" became "needs a drop"
  (`MemberMarkers.NeedsDrop`): a type with `[Owned]` fields, or with an
  inline member whose type needs one. Such a container's `__drop` calls the
  member type's `__drop` on the embedded object (never `__release` - it has
  no block), and every rule keyed on the old predicate follows: no by-value
  travel, and births only as a producer return, an owned-field assignment or
  an inline member. A member that holds no pool blocks is not visited.

Debts, each failing loud or recorded here:
- *Static construction order* is by class name, then declaration. A static
  whose constructor reads another class's static object sees it constructed
  only if that class sorts first; nothing orders by dependency, and nothing
  warns.
- *Static inline members in generic types* are rejected: their storage is
  defined out of line.
- *Partial classes* are rejected as containers: the constructors and the
  `__cctor` are read from one declaration.
- *Copies.* Classes are still values, so a container that needs no drop can
  be copied by value, embedded objects and all - a constructor-built member
  byte for byte, its vtable pointer included. The transpiler itself emits
  one such copy, a Tier 0 backing stored into its frame slot. The flip
  closes the rest (a reference class deletes its copy operations).
- A null comparison of an inline member is constant, and is emitted as
  written.

### B. Stored borrows: the immortal rule

Storing a reference in a field makes it outlive the call that stored it,
which is sound only if the referent outlives the holder. Proving that in
general needs lifetime regions. The proposal is the one case that needs no
regions and that measurement 1 says covers the code:

> **A reference may be stored into a borrow field or a static only if it is
> immortal.** Immortal objects are the `static readonly` ones and everything
> inline inside them, transitively.

It is whole-program and inferred the way escape summaries are. A parameter a
method stores (or passes on to a parameter that is stored) is *retained*,
and every call site must pass an immortal argument: a `static readonly`
object, an inline member reached from one, or the caller's own retained
parameter. `this` is retained the same way when a method stores it. The
diagnostic lands at the call site and names the store that retains.

One exception pays for a common shape and needs no regions either - the
**scoped holder**: a non-escaping local object may hold a borrow of anything
that outlives its own scope (a parameter, an earlier local, a field of
`this`). A reader or iterator over a local buffer is this.

What the rule refuses, on purpose: a frame- or pool-resident object stored
in a long-lived field. That is a shared lifetime, a loud error today and
still one - unless the type buys the collector. The rule also gives the
`memory.md` interrupt rule its definition: handler-reachable data is
immortal data.

**Shipped, in the `T?` spelling:**

- *The scoped holder.* `T? d = new T(p);` borrows `p` when the constructor
  keeps it only in **borrow fields** of the object it builds (`f = p;` or
  `this.f = p;` as a statement), and `d` itself never escapes. A borrow
  field is private, and every read of it inside its type only borrows the
  value, by the rules a pointer local obeys: a call on it, an argument a
  callee keeps caged, a null guard, a borrow local. So what the holder
  keeps cannot leave through the holder, the holder cannot leave its
  scope, and `p`, in scope where `d` is declared, outlives it. `d` is one
  more name of `p` (`TacEscape.Names`), so the rules of mechanism C carry
  over: no use after a handoff, a frame backing when either crosses an
  await, no rebuilt site in a loop. The escape summary answers it as a
  second question, `Escapes(ctor, position, held: true)`.
- *Refused:* a field that is not private, or that a getter returns, a
  method stores, hands to a callee that keeps it or returns by `ref`; an
  argument that also goes to `: base(...)` or `: this(...)`; a struct as
  the holder; a holder that is returned, stored, captured, built as a
  temporary, declared `var`, by value or in a `for`, or filled later
  (`d = new T(p)`, `d.Attach(p)`). Where the callee stores the argument in
  a field, the message names that store.
- *The immortal rule* needs no pass of its own for reference classes: it
  is what the escape analysis already enforces, once every object is born
  where the analysis sees it. An object that is not immortal is always one
  of four things, and each is policed where it is named: a local `new`
  (Tier 0) or a received owner (Tier 1), whose every use must be a borrow
  (`TacEscape.FirstEscape`); an `[Owned]` or inline member, borrowed
  everywhere outside its constructor; and what a scoped holder keeps,
  which never leaves the holder. Everything else a body can name is a
  parameter, `this`, or something read out of a field, a static, an
  element or a call. A parameter or `this` that is kept *escapes* its
  method (`MiddleEnd.Escapes` is the "retained" summary, a returned
  parameter included), so each caller's argument is held to the same: a
  tracked object is refused there, a caller's own parameter escapes in
  turn. So by induction over the calls nothing mortal reaches a store, and
  what a field, a static or an element holds is immortal - which is why
  reading one, or taking a call's result, and keeping it needs no check.
  `ImmortalRuleTests` holds the rule's cases, stored every way the
  language offers; the message names the keeping store when the callee
  itself stores the argument (`TacEscape.Kept`).
- *Closed with it:* a task its caller forwards may still run when that
  caller's scope ends, so an argument or receiver of an async call that is
  not directly awaited escapes (`TacEscape.RunsOn`), and so does what
  `KernelTask.Run` starts a task with. It was taken for a
  borrow, the one path found by which a local object could dangle. An
  extension block's receiver is followed as the block's parameter, in
  the member's form and in its holder's (`Ext.M(x)`).
- *Not delivered:* "what is inline in an immortal is immortal". An inline
  member of a `static readonly` object is still a borrow that may not be
  kept, by the older held-member contract.

### C. Everyday borrow flow

These are the recorded Tier 0/1 debts that a reference default promotes
from rare to every other line. Each is a row of measurement 3:

- **Borrow locals.** A local initialized from a borrowable expression is a
  second name for the same object: escape is checked through every name,
  and the object's own lifetime does not change. *Shipped.* A pointer
  local's initializer (`T? g = e;`, or `var`) is a borrow of what it reads
  as long as no use of the new name escapes, recursively
  (`TacEscape.PointerUseEscapes`); the source may be a local, a parameter,
  a held field or a borrowed return. Three places that reasoned about one
  name now reason about all of them (`TacEscape.Names`: the object's root
  and every pointer or `ref` local whose initializer mentions it or an
  earlier such local, an over-approximation): an owner handed to an `[Owned]` parameter
  may not be used afterwards under any name; a `return` that reads an
  owner under any name is hoisted ahead of the release; and a Tier 0
  backing moves into the frame when any of its names is live across a
  suspension, not only the first. Still an escape: assigning an existing
  object to a local (`g = e;`), a by-value declaration, and a
  `for`-initializer.
- **Temporaries.** A `new` in argument position, for a parameter that
  borrows, materializes in the enclosing statement's scope. *Shipped.* A
  `new` passed to a parameter the callee's summary keeps caged is a C++
  temporary whose address is taken for the call
  (`Use(_temporary(Engine()))`, the helper in `minuteos/abi.h`): it lives
  to the end of the full-expression, which is all a borrowing callee
  needs, so it takes no declaration, no frame slot and no hoisting, and it
  is built as the created type. An `[Owned]` parameter still gets a pool
  block. Refused, as before: a callee that keeps the argument, or hands out a
  `ref` into it; a constructor that may keep `this` (`memory.md`, Tier 0); an
  awaitable callee (async, or returning a task), whose activation can
  outlive the call; and any statement that awaits, where the splitter may
  hold an argument across the suspension - a temporary there would need
  frame storage, a debt. A constructor argument is never a temporary: a constructor that
  stores its parameter is mechanism B.
- **Per-site storage.** Reassigning a non-escaping local, or choosing
  between two `new`s, gives each site its own storage; the local is the
  pointer that selects one. (No destructors run in this dialect, so an
  abandoned object costs nothing.) *Shipped.* The sites of a pointer local
  are the `new`s that reach it other than a plain `T? x = new T(...)`:
  the arms of a choice in its initializer, and every *rebirth* - a
  statement `x = new T(...)`, or a choice of `new`s and `null`
  (`TacEscape.BirthSites`). Each gets raw storage declared with the local
  (`alignas(T) char __own_x__1[sizeof(T)];`, or a frame field when any of
  the local's names crosses a suspension) and constructs in it
  (`x = new (__own_x__1) T(...)`), cast to the declared type where the
  created one differs so the arms of a choice have one type. A rebirth is
  not an escape of the local. Two rules the sketch above did not need to
  state:
  - *An owner cannot be rebound.* Its release frees what the variable
    names; a receipt local or `[Owned]` parameter given a `new` fails loud.
  - *A site in a loop excludes borrow locals.* A site that can run again
    while the local lives rebuilds its storage in place. A borrow local
    taken before would then name the new object, where C# keeps the old
    one alive - a silent change of meaning, so a local with a site inside
    a loop may have no borrow locals. The same reasoning refuses sites in
    a goto-carrying body.
  Still refused: a rebirth of a parameter (it has no scope to hold the
  storage), a site whose construction awaits, a local declared in a
  `for`-initializer or by an awaited declaration, and a choice through
  `??`.
- **Block-scoped owners.** An owner received in a nested block releases at
  that block's exits; today it must be top-level in the body. *Shipped.*
  The declaring block is the owner's scope (`BodyIrBuilder.EmitScope`).
  Its release lands where control falls off the block's end; at a `break`
  or `continue`, for every owner declared inside the loop (or, for
  `break`, the `switch`) the jump leaves; and, as before, for every owner
  in scope at a `return`, a `throw` and an awaited child's
  exception-propagate path - innermost first. Past the block the owner is
  gone: later exits owe it nothing. A loop body is a block like any other,
  so an owner received per iteration is released per iteration, and so is a
  `switch` section that shares its locals with no other. Still refused: an
  owner anywhere in a switch that uses `goto case`; a goto-carrying body or
  section; and handing a nested owner to an `[Owned]` parameter - the
  sanctioned handoff reasons about a top-level statement only.
- **Virtual calls.** A call's escape summary is the join over every
  override in the program - the fan-out `InterruptContract` already
  computes - instead of "escapes". *Shipped* (`MiddleEnd.Escapes`): the
  summary of a virtual, abstract or overriding method is that of its whole
  slot - the declaration at the top of the override chain and every
  override of it, receiver and parameters alike - so one implementation
  that keeps the value makes every call through the slot an escape, and an
  abstract declaration contributes nothing. The join is over the slot, not
  narrowed by the object's created type even where that is known (a local
  just built, an inline member). Interface dispatch is not followed and
  still escapes.
- **Borrowed returns.** An accessor that returns an inline or owned member
  returns a borrow tied to its receiver: the caller's result is another
  name for part of the receiver. *Shipped.* A member may `return f;` a held
  field of its own receiver (`OwnedContract.IsBorrowedReturn`); it is the
  one way such a field leaves a member. At a call or property read whose
  callee does so (`ReturnsHeldField`), the escape analysis classifies the
  result's own use as a use of the receiver, recursively - so
  `c.Engine.Rpm()` borrows, `return c.Engine` escapes `c`, and a method
  that passes on part of its parameter makes that parameter escape for its
  callers in turn. Not for a virtual, abstract or overriding member
  (dispatch could run another body), an async one (the result outlives the
  call) or a closure, and only for the receiver's own field, not another
  instance's; those still fail loud. An embedded member is `mutable`: a C#
  getter is a C++ const member function, and constness of the container
  does not reach an object the source names through a pointer.

## Views: a value that borrows

> **A view is a `ref struct`.** `Span<T>` and `ReadOnlySpan<T>` are, as in
> .NET, and a program may declare more; a type parameter that
> `allows ref struct` is taken for one.

C# itself keeps a view out of every field of a class, static, array
element and closure, and out of whatever is live across an `await`. So a
view lives in locals, parameters and other views. That the storage behind
one can die is the transpiler's to check (`Views`):

> **A view a call returns may view the call's receiver and each of its
> arguments, so it lives no longer than the shortest-lived of them.**

The rule reads the call, never the callee, and by the callee's parameters:
an argument passed by `ref` or `in`, the receiver of a struct's member and
of a `this ref` extension are the storage itself, any other the object it
leads to. A user conversion or operator is a call on its operands. A
`[ByVal]` class held by value is storage like a struct. What a call is
given lives one of three lengths:

- *It outlives the body*: a parameter, `this`, what a field or a static
  holds, a view of any of these. A method may slice, rename, reassign and
  return views of what it was given; its caller applies the rule to the
  call.
- *It dies with the body*: an object born in it (a `new` local, an owner,
  a scoped holder, an `[Owned]` parameter) and whatever is held in one;
  the storage of a by-value local or parameter, through its fields too;
  and a `stackalloc`. A parameter is by value unless it is written `ref`
  or `out`: the emitter copies an `in` argument and the receiver of an
  extension block, so in the callee those die with its body. A
  `ref readonly` parameter is a reference; a method that may change it is
  not called through one (`dialect.md`, `Receivers`).
- *It is a temporary*: a `new` in the expression, a producer's result, any
  by-value result or copy. The statement splitter may end one before its
  statement does, so a view of a temporary has no use at all: the object
  is named in a local first. A view the check does not follow is refused
  the same way.

The check fails closed. A view of what dies with the body may be read,
indexed, sliced, compared, iterated, passed to a call, and named by a
**new local**. Every other use is refused at the place, naming the view
and what it views: returned, assigned to a variable that already exists,
or anything this list does not name. A `ref` taken through such a view is
held to the same.

A call that is given a view variable it can write - one passed by `ref` or
`out`, the receiver of a member that is not `readonly` on a ref struct
with a view to keep, `this` inside such a struct, the receiver of a
`this ref` extension - may keep in it a view of anything else it is given
and of what it creates. So everything else it is given must outlive the
body, and a constructor or a producer given one is refused.

A view is also one more name of the object it views (`TacEscape.Names`):
an owner handed to an `[Owned]` parameter is not read through a view
afterwards.

*`unsafe` is the floor.* A view built from a raw pointer
(`new Span<T>(pointer, length)`) is what its author says it is, as every
pointer is. A ref struct is taken to own no storage: one that hands out a
view of a buffer of its own makes that promise in unsafe code.

A view of what an owned slot holds ends sooner, when a slot may empty
(`handoff.md`, C).

*A task borrows too.* A call that yields a task is an activation, and
until it ends it holds what the call was given by reference - a `ref` or
`out` argument, a receiver held by value or taken by `this ref` - and what
a view it was given leads to; an `in` argument is a copy. So it is checked
as a view of those: awaited in the body that holds them, never returned
from it, and of no use on a temporary. Awaited, every local that lies in
is a local of the frame (`async-lowering/README.md`). The frame takes
those locals from this check (`Views.Kept`), so what the check lets
through is what the frame holds; what lies in no local - a `stackalloc` -
is refused there, as is a view of one that the frame would have to hold, in
a local or a temp: the array ends with its part of the method. A pointer
the call is given lends the by-value locals it points into - an inline
member of one - as a place does, and a temporary the call is made on is
refused; an object the body owns is the owner rules' to follow, not this
check's.

**Not delivered:**

- *A raw pointer to a `stackalloc`*, or a view or a number made from one, is
  followed by no check. `await` cannot stand in `unsafe` code, but a `new`
  of a `[Collected]` class can, and it suspends the method: a pointer used
  after it leads into a stack that is gone.
- *A view variable that exists takes no view of what dies in the body*,
  even when it is declared after that and cannot outlive it: `s = s.Slice(1)`
  on such a span, `writer.Put(local.All())` on a ref struct that keeps,
  `b.Take(out s)` and `part.Consume(';', out part)` are refused. The check
  compares no scopes; a new local is always accepted.
- *A by-value struct that only wraps a reference* is taken for the storage
  itself: a view from its method does not leave a body that holds the
  struct by value.
- *A view a delegate or a function pointer returns* is not followed, and
  so refused.
- *A task is judged by what its call was given, not by what the callee
  keeps*: `return b.Nap();` on a local is refused even where `Nap` only
  forwards a delay and holds nothing of `b`.
- *`Memory<T>`*, the view that may be stored and may cross an `await`, maps
  to the same C++ type and is not checked at all.
- *A ref struct that keeps a class reference* is no scoped holder: its
  constructor's argument escapes.

## What a reference class may not do

- **No raw addresses.** `Ptr.*`, `Unsafe.*`, `&` and `[CppType]` surfaces
  are fenced as they are for `[Collected]` types: a pointer the analysis did
  not see born would make it partial. Passing a reference object to a
  native function retains it conservatively, so it must be immortal.
- **No copies.** The emitted class deletes its copy constructor and
  assignment, so a lowering mistake fails in the C++ compiler rather than
  duplicating an owner.
- **No mixed hierarchy.** A reference class cannot derive from a `[ByVal]`
  one or the reverse.
- **Values hold only borrows.** A `[ByVal]` class or struct may have a
  reference-typed field only as a borrow field under rule B; an inline or
  owned member inside a copyable value would duplicate ownership on copy.

## Migration

- **Boot tree.** `TCB` and `SysTickRegs` become `[ByVal]` (pointer-only,
  manually managed, hardware). The three native stubs need nothing.
  `GcNode` is a reference class already in every respect that matters.
  `KernelTest` becomes the first dogfooded reference class (done, step 5): its by-value
  static instance turns into a `static readonly` inline one, and the
  `Ptr.Cast(Unsafe.AsPointer(ref inst))` that manufactures a pointer to it
  disappears.
- **Tests.** Every existing non-collected class gains `[ByVal]`,
  mechanically; since that is today's contract verbatim, every pinned
  expectation stays byte-identical. Reference-class behavior gets its own
  tests rather than inheriting 400 that were written for the other model.
- **No silent change.** A class is never flipped implicitly. Flipping one
  (removing `[ByVal]`) is a reviewed edit, because assignment and argument
  passing change meaning with it.

## Sequence

The flip comes after its mechanisms, not first. Mechanisms A to C are expressible
in today's `T?` spelling, ship value on their own, and are measured by the
probe; the default changes only when the code it would accept is already
accepted.

0. **Make Tiers 0 and 1 run (shipped).** The three defects of measurement
   5 are fixed: the allocator's header is included wherever pool code
   lands; a class releases its own members (`__drop`/`__release`, which
   fixes access and turns a consumer's per-exit list of frees into one
   call); a body that names a type its header defines further down is defined
   after every type in the header. `KernelTest.TaskTiers` runs a Tier 0 backing, a producer,
   a container with private owned members and a parameter transfer, sync
   and framed, and the boot tree - which the host-syntax gate compiles -
   now holds that code. `RESULT:PASS` on gcc and clang.

   Running it found four more defects that no pinned text could: a dropped
   release (a leak on every call), a clang miscompile in the pool's
   freelist link, a frame-slot clobber from a missed liveness read, and a
   static object silently left zeroed (`memory.md`, "Executed"). The exit
   criterion was the right one. Not executed, and recorded as a debt
   there: the release on an exception path, for want of a user exception
   type in the floor.
1. **Inline members and static storage** (A, shipped). *Exit: the
   composition of measurement 4 compiles to the by-value size; the two
   composition idioms and the static singleton pass.* Step 0 fixed a
   constraint for the static half: the image runs no static constructors
   and the link now fails on a dynamic initializer, so a `static readonly`
   object whose class has field initializers or a working constructor
   cannot simply be a C++ static with an initializer. Its storage is raw
   and its construction is a generated call in the `[Init]` sequence.

   Met. The measurement 4 example, members as `readonly` fields: 104 bytes
   with initializers, the by-value figure, against 162 pool-owned. With the
   members built in a constructor it is 112, and so is the by-value form
   given the same constructor - the 8 bytes are the out-of-line `Car::Car()`
   any statement-bodied constructor emits; the factory and the consumer are
   byte-identical in all three. The probe reports 14 of 22. Its three
   idioms are now spelled `readonly`, which is decision 2 and not a
   weakening: without it the fields are borrow fields or errors.
   `KernelTest.TaskTiers` executes the mechanism under QEMU on both
   toolchains: a stack object and a pool object with embedded parts built
   by constructor and by initializer, a pool object whose release must
   reach the blocks of an embedded container (the watermark moves if it
   does not), and a static object whose class has a field initializer and
   a working constructor, correct only if `minuteos_init` built it.
   Removing the `__cctor` call or the drop descent each fails the boot.

   The lesson of step 0 held in a different form. The boot sample passed
   first time, and review then found nine defects by compiling shapes the
   sample does not contain: a unit with no pool code lacked `<new>`; the
   first static storage (a typed union in the class) could not hold a
   class's instance of itself; the first constructor-built storage (an
   anonymous union) deleted its container's assignment when the member
   had a vtable, which a frame slot needs; a created type that hides a
   member of the declared one captured the read; `base.f` rendered as a
   pointer to member; a partial class's `__cctor` was called through the
   wrong header; a static member in a struct and an embedded type
   declared after its container compiled to C++ errors instead of
   failing loud; and a `return` ahead of the construction left the
   storage raw. Each is fixed or rejected, and pinned. The sample earned
   its place on the way: reworking the storage broke the drop descent in a
   form a pinned string still accepted, and the boot build refused it. One sample
   is not coverage: what the mechanism accepts has to be compiled shape by
   shape.
2. **Borrow flow** (C, shipped). *Exit: the probe's remaining tier idioms
   pass.* Met: the probe reports 21 of 22, and the one left is the
   collaborator stored through a constructor, which is B. The six gaps
   shipped as six slices, each recorded under mechanism C above with what
   it still refuses, and each executed in `KernelTest` (`FlowRound`, and
   the framed forms in `TierRoundAsync`) under the same pool watermark as
   the tiers. Building them added three rules the mechanism's sketch did
   not state: a second name multiplies every place that reasoned about
   one (the handoff, the release hoist, the frame backing); an owner
   cannot be rebound; and a site in a loop excludes borrow locals.
   Compiling the shapes found one defect in step 1 (an embedded member
   was unreachable from a C# getter, a C++ const member function).
3. **Stored borrows** (B, shipped as far as the `T?` spelling carries).
   *Exit: `idioms.py` reports 22 of 22.* Met by the scoped holder, which
   `KernelTest` executes in `FlowRound` (a holder of a pool-owned part,
   read after the part changes) and in `TierRoundAsync` (a holder and what
   it keeps across two awaits). The order turned round: the immortal rule
   was to come first, but in the `T?` spelling it has nothing to refuse
   that is not refused already, so it shipped as the diagnostic only. For
   reference classes it turned out to need no pass at all (mechanism B,
   "Shipped").
4. **The flip.** `[ByVal]` joins the attribute table; the type mapper and
   every annotation-keyed decision (54 sites in 10 files) ask the class's
   model instead of its `?`; raw-address fences for reference classes;
   existing classes marked. *Exit: every existing test byte-identical; the
   probe rewritten without `?` still 22 of 22.*
   **The default is flipped.** Every class of the tests, the shapes corpus
   and the boot tree that is not static, `[Collected]` or a native stub
   carries `[ByVal]`, and an unmarked class is a reference class
   (`ObjectModel.IsReferenceClass`). The decisions ask one predicate -
   `ObjectModel.IsPointer` for a type's symbol or its syntax, `Pointee` for
   the object, `CppTypeMapper.MapObject` for the class where `MapType` gives
   the type of a variable naming it - and the predicate answers "pointer"
   for a reference class however it is spelled. Exit met: the 838 tests
   that predate it are byte-identical, and `idioms.py`, rewritten without a
   single `?`, reports 22 of 22. `Shapes/ref.shapes` compiles the same
   programs with a host C++ compiler: all 21 that must pass do. The
   getter idiom names its property like its type (`Engine Engine`), which
   C++ refuses in either model; the type is named from the root there
   (`dialect.md`).

   Decided with it, and refused loud: a hierarchy of two models; an
   operator or a conversion declared on a reference class (its operands
   would all be pointers, and `==` is identity); a `Ptr` or `Unsafe` call
   naming one as its type argument, which would size or cast the pointer;
   a `new` of one into a target that places nothing (an auto-property's
   initializer, an array element).

   What a reference class is still owed, each a debt until its slice
   ships. A `T?` checks none of these either, so a reference class is no
   less safe than the spelling it replaces; all are needed before "the
   analysis is total" is true:

   - *the other fences* of "What a reference class may not do": `&` into
     one and a `[CppType]` parameter still take one;
   - *no copies*: the emitted class does not delete its copy operations;
   - *values hold only borrows*: a `[ByVal]` class may still own or embed
     one (a struct already may not);
   - *a type parameter* constrained only to `class` has no model inside
     its template (`T?` is `T*`); one constrained to a reference class is
     the pointer its argument is;
   - *`[Packed]`* on a method returning one is ignored, as it is for `T?`;
   - *a `[Collected]` class* is a reference class but must still be spelled
     `C?` (`gc.md` fences the bare spelling as "by value");
   - *interfaces and delegates* keep the value model's spelling (`I?`); an
     interface declared without the `?` is refused, a type argument aside;
   - *a type argument* (`Box<C>`, `C[]`) is the pointer `C*`, which a
     template written for `T?` would point at again.
5. **Dogfood.** `KernelTest` as a reference class, then one 1.x module
   ported in reference style (the pipe: singletons, composed members,
   handles holding a stored borrow, pool-owned segments) as the acceptance
   test of the whole arc. `dialect.md` takes the new contract.

   *`KernelTest`: done.* The boot sample is written in reference style:
   `KernelTest` and the nine classes of its tier rounds carry no `[ByVal]`
   and no `?` (44 spellings dropped; only the `[Collected]` `GcNode` keeps
   its `?`). The instance is a `static readonly` inline member, built by
   `minuteos_init`, and the `Ptr.Cast(Unsafe.AsPointer(ref inst))` that
   manufactured a pointer to the by-value one is gone with the `unsafe`
   around it. One line had to change its meaning: `Parts.Hold` returned a
   `Part` by value, and a reference class has no such thing - written
   `return new Part(v);` it became a producer whose result an expression
   cannot drop, so it now hands out a static part. That is the model
   working: the copy was the only one in the file, and it was not meant.
   `RESULT:PASS` on gcc and clang. The image grows 44 bytes of text and 4
   of bss on gcc: the two `__cctor`s that build `inst` and the static part
   (20 and 12), `OrderRound` writing through it (8), one more call in
   `minuteos_init` (4), and the part's own word.

   *The pipe: ported, as far as the model reaches.* `components/io/Pipe.cs`
   is the 1.x pipe's shape in reference style, and `KernelTest` runs it:
   a writer task and a reader task share the static pipe, each through a
   holder of its own, the writer parking on the throttle and the reader on
   an empty pipe until the close wakes it, every byte checked against its
   position; and a pool-owned pipe lives and dies in one scope with a
   steady pool watermark. The four forms the step asked for are all in it:
   a singleton (`static readonly Pipe`, built inside `minuteos_init`), a
   composed member (the segment ring, inline in the pipe), handles holding a stored borrow (`PipeReader`,
   `PipeWriter`), and pool-owned segments (`[Owned]` slots, freed as the
   reader leaves them). `RESULT:PASS` on gcc and clang; a wrong expected
   byte, no throttle, or a close that wakes nobody each fail the boot.

   What 1.x does and the model cannot say:

   - *A segment the writer allocates and the reader frees.* Delivered
     by the owned slot (`handoff.md`, sequence 2): the ring holds only
     the segments in flight.
   - *A linked list of segments, grown on demand.* `[Owned] Segment next`
     is an ownership cycle, a borrow `next` may only hold an immortal, and
     there are no owned arrays: hence four named fields and an index.
   - *Handles copied into tasks and stored in long-lived objects.* A holder
     lives in a scope, or inline in an object when its pipe is immortal.
     Each task builds its own from the static pipe; an inline reader of a
     pipe that is itself an inline member is refused.
   - *Zero-copy spans into a segment.* Delivered by step 6: the port's
     reader and writer work on spans of a segment.
   - *Sharing a pipe's lifetime* (`Copy`, `Move`): not ported.
   - *Timeouts and aborts as exceptions*: the floor has no user exception
     type; not ported.

6. **Views.** A `ref struct` is a view, and a view a call returns lives no
   longer than what the call was given ("Views" above). *Shipped.*
   `Span<T>` and `ReadOnlySpan<T>` are `ref struct` stubs, the pair related
   by the conversion .NET has instead of a base class. The pipe hands out
   `Readable()` and `Writable()`, each the part of the ring that lies in
   one segment, and has no byte-at-a-time call: `KernelTest` fills and
   checks the bytes in place, through holders, on the static pipe and on a
   pool-owned one, with the reader off the segment grid so that the
   writer's room ends mid-segment. `ViewTests` holds the rule's cases and
   `Shapes/view.shapes` compiles them.

## Decisions (taken)

All five were accepted as recommended.

1. **The two-model framing.** `[ByVal]` means today's dialect entire,
   including raw `T?` pointers, and is where kernel and hardware types
   live; reference classes get no raw pointers at all. *Recommended.* The
   alternative - `[ByVal]` as "value type" only, with a third spelling for
   manually managed pointers - is one more concept for the same code.
2. **`readonly` as the inline signal.** *Recommended* over a new attribute:
   it is C#'s own word for the property, and a non-`readonly` member stays
   explicit (`[Owned]`) or a borrow. The cost: `readonly` gains a storage
   meaning it does not have in C#.
3. **The immortal rule as the only stored-borrow rule** (plus the scoped
   holder). *Recommended for a first version.* It refuses a real class of
   program - a pool- or frame-resident object referenced from a long-lived
   field - and the answer there is `[Collected]` or a redesign. Regions
   would accept more and are a much larger analysis; nothing measured
   demands them yet, but measurement 1 is library code, not applications.
4. **Mechanisms first, default last.** *Recommended*, including slice 0
   before anything else.
5. **`new` to a raw `T?` on `[ByVal]` classes stays.** *Recommended*: it is
   what the 154 pointer-only test classes exercise, and what a kernel type
   that wants a placed release will use.

## What this does not solve

- **Collections.** A list of reference objects needs a container whose
  ownership the analysis understands (`memory.md`, intrusive collections);
  arrays of references stay unsupported. The pipe port will want one.
- **Interfaces and delegates.** A reference stored in a closure or behind
  an interface is a stored borrow like any other; nothing here designs the
  dispatch.
- **Null safety.** `C` versus `C?` becomes meaningful and enforceable, and
  is left unenforced.
- **Applications.** Every measurement is of library, kernel or test code.
  Whether the immortal rule is enough for application code is the largest
  unknown, and slice 5 is the first evidence.
