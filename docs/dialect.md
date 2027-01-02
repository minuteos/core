# The minute-cs dialect

How C# expresses minuteOS C++ (see `ports/MANIFEST.md` for the lib port that
drove every rule, and `ports/README.md` for validation workflow).

## Core contracts

- **Two object models** (docs/byref.md). A class is a **reference class**
  unless it says otherwise: an identity, never copied, and a pointer however
  its type is spelled - `T` and `T?` are both `T*`, `?` means only that it may
  be null, `a = b` rebinds, an argument is a borrow, `a == b` is identity. A
  `new` of one is an object the ownership tiers place (docs/memory.md), or an
  error. A class marked **`[ByVal]`** has the model the rest of this section
  describes, as does a `struct`; a native stub (`[CppName]`) is a C++ type and
  needs no mark, a static class has no instances. A class and its base have
  one model.
- A `[ByVal]` `class` = C++ **value class** (inheritance included); C# `struct` = value
  struct; `internal` = `public` (no assembly visibility in C++).
- **A struct's member is called on the struct** (`Receivers`). C# calls one
  that may change it - any that the struct or an interface declares and
  does not mark `readonly` - on a copy wherever the struct is read-only
  there: a `readonly` field outside its constructor, an `in` or
  `ref readonly` parameter, a `ref readonly` local or result, `this` in a
  `readonly` member. C++ has one object. So such a member is called only on
  what both take for the same thing: a variable C# lets it change, or a
  value that is nobody else's (a call's result, a `new`). Anything else is
  refused - a conditional, an assignment or a cast of a variable as well,
  a value in C#: mark the member `readonly`, or call it on a local copy.
  What counts is what the emitted function can change: a getter and a
  `[Const]` method are const member functions, which change nothing but a
  field that one of them hands out by `ref` (it is declared `mutable`), so
  they are judged only in a struct that has such a field, its own or of a
  struct it holds. An extension block is given a copy of what its members
  are called on, in C# too, so `extension(ref T)` is refused outside a
  native holder: a `this ref` extension method is given the variable. A
  block with type parameters (`extension<T>(T t)`) is refused as well:
  its members are functions of the holder, which declare only their own. A
  static member of a block is such a function too, called on the type; a
  static property with a setter is refused beside one of its name that is
  called on a type which converts to or from its own, as C++ would choose
  between them by the value. A method of a number or an enum (`HasFlag`) changes
  nothing.
- **A `ref` local is a C++ reference**: it names one thing for good, so
  `r = ref other` is refused. A `ref` field is bound once, by
  `f = ref x` in a `[Constexpr]` constructor, which initializes it.
- **`T?` of a value type is refused**, wherever it is written, a native
  stub included, or an expression has it or is taken as it
  (`ObjectModel.Validate`): a struct, a scalar or an enum is emitted as its
  value, which has no room for `null`.
- **An array is a span, and is never `null`.** It is a value, empty by
  `default`: `T[]?`, a `null` given for an array, `a == null`, `a == b`
  and `a ?? b` are refused - test its `Length`.
- **There is no boxing.** `object` is a pointer to anything, and a value
  - a scalar, an enum, a struct, a string, an array - has no object to
  point at: taken as an `object`, or taken out of one, it is refused.
- What meets a native is its header's to say, in both of these: a value
  handed to one (an argument, as it stands: `Given`; a store to its
  member), a value one gives, and the types of its own declaration.
- **`T?` = `T*`** for a `[ByVal]` class: a nullable class type is a pointer (fields, params, locals);
  member access emits `->`, an indexer access derefs (`(*p)[i]` - the class
  `operator[]`, not C++ pointer subscript), `== null` compares NULL. Non-nullable
  = by value, which an interface is never held by: declared without `?`
  it is refused - a native member's types aside, which are its header's,
  and a type argument, which is the pointer wherever a template of the
  program says `T?`. Declared types decide, not flow state (`Held`): Roslyn's
  annotation of an expression, or of a `var`, says what is known at that
  spot, not what the C++ holds. One answer is read by everything that asks -
  `->` or `.`, a frame slot's or a temp's type, a copy or a binding in a
  split statement, the lifetime and ownership checks. It speaks for what
  C++ can hold either way: a class, an interface, a delegate. A string, an
  object, an array and a struct print one way: for those the answer is
  the declared type of what is named, else Roslyn's. A type parameter is
  whatever its argument makes it, so its value is reached through `_at`,
  which takes the object or the pointer (`u.M()` is `::_at(u)->M()`).
  Handed to what holds a pointer, or tested for `null`, it is printed as
  it stands and compiles for a pointer only: an object's address is not
  the dialect's to take, and an object is never null (`shapes.md`,
  `generic-held`). Its declaration may settle it: a `T?` held to `class`
  is a pointer,
  a `T` held to a class is what the class is, one held to a struct is the
  object, and one held to a `[Structural]` shape is used as it stands.
  - a parameter, a field, a property, a call and an explicitly typed local
    are what their declaration says, with its type parameters as C++ has
    them (`Declared`): a class's are the type arguments of what the member
    is reached through, a method's own what the call names, else what
    C++ deduces from the arguments as printed - `Wrap(p).f` of a `Gw<T>`
    is the pointer `p` is, whatever Roslyn inferred from flow state;
  - a `var` local is what initializes it, a `foreach` variable is the
    element (C++ deduces both), an array's element what the array declares;
  - `!`, parentheses and `ref` change nothing; a cast is its written type;
    `a ?? b` is `b`, `c ? a : b` a pointer where an arm is, `x = v` is `x`,
    an `await` its task's result;
  - `null` is a pointer; `this`, a `new` and a `default` are what they are
    handed to - a pointer where the parameter (a receiver's too), the
    store's target, the return, the local or what it is compared with
    holds one, the object otherwise; `default(T?)` is null.

  Where a pointer meets an object inside one expression nothing converts,
  so it is refused: a cast from one to the other (`(T)p`, `(T?)b`),
  `p ?? b` or `c ? p : b` over one of each, and `b ?? x` on an object,
  which is never null (a delegate held by value is tested). So is what
  would make C++ hold the object of a reference class: `new T()` where `T`
  is held to one, a call returning a type parameter C++ deduces from a
  `T?` - a parameter's, or one inside a parameter's type - and
  `new R()!` as a local's initializer. `new T()` of any other type
  parameter is made through `_made`, by which C++ refuses an
  instantiation that gives it a pointer (`shapes.md`, `generic-new`).
  So is a pointer handed to what is declared to hold an object, an object
  handed to what holds a pointer, and `p == b` over one of each (`b ==
  null` tests an object). What takes a value:
  - an argument's parameter - a call's, a constructor's, a chained
    constructor's, an indexer's - and the parameter an extension gives its
    receiver; a `ref`, `out` or `in` argument is the place itself, which
    C++ binds or rejects;
  - a store's target, a `return`'s member type (an async method's result),
    an explicitly typed local, field or property for its initializer;
  - for a method's own type parameter, where the call names no type
    argument: a `T?` parameter takes a pointer; a `T` whose body takes it
    for an object - it derives from a `[ByVal]` class, or has `new()` -
    takes an object; any other is what the first argument given as it
    that says a type is (`default` and `null` say none), and the others
    agree. C++ deduces it from the arguments as printed; what Roslyn
    infers for it is flow state.

  Left to C++, which converts nothing (constructors are `explicit`): a
  lambda's result, and an object read off a type argument C++ deduced
  that is handed to a pointer (`K(Wrap(b).f)`: printed right, not yet
  refused); a native `params` element, an array's initializer, a
  parameter's default, a function pointer's argument, an extension
  property's receiver; what a native stub's own operator or conversion is
  given, and a stub's body, which is never emitted.
  `G<T>` and `G<T?>` are two types in C++ where C# has one: a static of
  one is not the other's, and a type parameter C++ deduces as the pointer
  instantiates the second where C# names the first.
- **A lambda is a function, not a closure** (`Closures`). It is emitted as a
  C++ lambda that captures nothing, `[](...) { ... }`, which converts to a
  plain function pointer; its parameters are written as a method's are, by
  `ref` and `out` too, and a return type where it declares one. A
  `ref readonly` of a lambda is the value, and a declared return takes what
  a method's does: a `new` into a `T?` is refused. One that captures a local, a parameter or `this`
  is refused, and so is one that names a constant local, which is a local of
  the C++ function: a capture needs storage and a lifetime, and the dialect
  hands out neither behind the program's back. What a lambda needs it takes
  as an argument, or it is a static method. Debts: an instance method given
  where a delegate is expected captures its receiver in the same way and is
  not refused yet; and until delegates have a design, even a lambda that
  captures nothing has nowhere to go but a `var` local that no `await`
  is passed with (`docs/shapes.md`, key `delegate`).
- **A type is named so that only one can be meant.** A type in a namespace
  is written from the root (`::N1::C`), and a nested one through its
  containers (`Outer::Inner`), wherever it is used: emitted code does not
  always stand where the C# did (a frame's state function is no member of
  the class). A type in the global namespace keeps its bare name, unless a
  member, parameter or local of the program bears the same name
  (`Engine Engine`): where that name is in scope the bare name is not the
  type, so the type is `::Engine`. A name that runs through a generic class
  is not rooted inside the class, where C++ needs the short form; from
  outside it runs through the class with its type arguments
  (`G<int>::In`). Where those are type parameters of what names it
  (`G<U>.In` in `H<U>`), C++ cannot tell that `In` is a type, nor find
  `U` through it: refused.
- **An enum is an `enum class`, and its arithmetic is written out.** C++
  gives an `enum class` no operators but comparison with itself, so `a | b`
  is `(E)((U)a | (U)b)` on the underlying type `U`, `e |= x` and `e++` are
  stores of such a value, and the constant 0 that C# converts by itself is
  `(E)0`. The result is cast to the type C# gives the operator, so `a - b`
  of two enums is their underlying type. A `switch` on an enum switches on
  `(U)e` with `(U)` labels: C# takes any constant for a case and owes no
  member one, where C++ would warn. A `switch` section that declares locals
  is a block of its own; a local given its value where a label of the
  `switch` or a `goto` ahead jumps past it, as when another section names
  it, is refused: C++ does not jump past one. A `[Flags]` enum is no
  different, and neither is an operand that is awaited: the rule is one
  (`transpiler-architecture.md`, "One rule per construct"). Refused: a
  postfix step whose old value is used, a step through a property (but for
  a native instance property, which is a field), and a compound store
  through a target that cannot be evaluated twice where no temporary can
  stand. An enum the native side declares (`[CppName]`) is written the same
  way: the casts hold for a plain `enum`, an `enum class` and an integer
  type alike, and ask the header for no operator. One nested in a native
  type without a `[CppName]` of its own may group macros that have no such
  type there, and is left to its header: nothing is written out for it. An
  enum member of the program is written as the value C# counts, unless a
  native name is in it. A register field declared as an enum is that enum
  where it is read - the field's bits converted to it, so no wider than its
  underlying type - and bits of the register's word where it is stored,
  where it goes as its underlying type.
- **A number is computed in the type C# gave it.** C++ converts a
  printed operand as C# does wherever the two promote alike, and nothing
  is written. Where they do not - an `int` beside a `uint`, which C#
  widens to `long` and C++ makes unsigned - one operand is cast to the
  type C# computes in: for an operator, a comparison, a negation, and the
  arms of a conditional whose target names their type. What C++ counts
  in `size_t` and C# in `int` is cast where it is read: an array's or a
  string's `Length`, `sizeof`. A decimal literal past `int` is a `uint`;
  negated, one past the largest `int` or `long` is the smallest.
  Integers wrap as in C#: the build passes `-fwrapv`, so a signed
  overflow is the wrapped value and not the optimizer's to assume away,
  and a shift takes its count modulo the width of what it shifts
  (`x << (n & 31)`, `& 63` for a `long`; a constant count is folded).
  A `char` is one UTF-8 byte with no sign (the build passes
  `-funsigned-char`), not a UTF-16 unit: `sizeof(char)` is 1, a string
  counts and indexes its bytes, and a constant `char` that is no byte
  is refused: a value past 255, or a character past ASCII written as
  itself (`'é'` takes two bytes; `'\xE9'` and `(char)233` name one). A
  constant made of `sizeof(char)` is never written as C#'s value of it.
  Left to C++, and different there: a
  division C# would throw on (by zero, `int.MinValue / -1`), and a shift
  through generic math (`IShiftOperators`), whose count nothing masks.
- **C# chooses the callee, once** (`CppNames`, `BoundNames`,
  `CppConstructors`, `CppOverloads`). The emitted call reaches the one C#
  bound: C++ is given nothing to choose between.
  - A method is emitted as `Name__signature` where C++ could find
    something else by its name from a type that sees it - in the type, its
    bases, its interfaces, the types it is nested in: another method (an
    overload, a member a derived class hides it with), a property, a
    field, a nested type, or any class of that name. The signature is a
    generic one's arity and the parameter types, then `in_Type` for a
    hiding member or where that alone is not enough (`Ov__ushort`,
    `Ov__1_T`, `Left__uint_in_B`, `M__0_in_I`). An override and an
    implementation carry the name of what they override or implement. A
    name nothing contests is emitted as written.
  - A static member `using static` brings in is named through its type.
  - An operator or a conversion the program declares is a function of its
    .NET name (`op_Addition`, `op_Implicit__uint_V`: a conversion carries
    both its types), and every use of one is a call of it: `a + b` is
    `V::op_Addition(a, b)`, `a += b` is `a = V::op_Addition(a, b)` (an
    instance compound operator is `a.op_AdditionAssignment(b)`), an
    implicit conversion is written out (`transpiler-architecture.md`,
    front end): C++ gets no operator and no conversion of the program's
    to resolve. An overload is a method overload, named as above. An
    indexer stays `operator[]` where its class sees no other; where it
    sees one, each is `get_Item`, a named getter, and so is what one of
    them overrides or implements. A native type's operators stay C++'s,
    and so do its conversions, written as nothing: what a stub declares
    of them its header has, or C++ says so.
  - Refused, where no call can stand for the use: `&&` or `||` over a
    user `&` or `|`; a postfix step used for its value; a compound write
    whose target would be evaluated twice - one reached through a call,
    a property, `?.`, an index that does more than read or is converted
    by the program, or one that is a `ref` property or indexer of the
    program's - or is converted on the way; an instance compound operator
    used for its value; the
    element conversion of a `foreach`; `?[` on an indexer that is a named
    getter; a name the program writes that reaches the function made of
    an operator or an indexer (`V.op_Addition(a, 5)`); and any use the
    program does not compile with once written as a call, or binds
    another function in (`??` over a conversion, a lifted conversion, an
    operator of an extension block).
  - Two callees stay C++'s to pick. A `foreach` is a range-for, walked
    by `begin` and `end`, where C# binds `GetEnumerator`: an array, a
    span and a native type are walked so, and a type of the program's -
    one derived from a native range too - or a type parameter is
    refused. The variable is a copy of the element, or the element
    itself where it is declared `ref`. And an `[Operator]` method, which is that request: C++ runs
    it wherever its token stands between operands it takes, whatever C#
    bound there (`a == b` on two `[ByVal]` objects is identity in C#).
  - C++ names no constructor: it chooses among a class's by its own
    rules, and adds a copy of its own. A constructor it could take
    another for takes a tag first - an empty struct nested in its class,
    named by the parameters (`P(P::ctor__ushort(), b)`) - so the call C#
    bound reaches no other. That is one beside another constructor a call
    could write as many arguments for, the tags counted, and one a
    by-value type's copy could be taken for: callable with one argument
    that an object of the type's hierarchy can be given as - a type of
    that hierarchy, an interface, `object`, a type parameter; and one whose
    parameters all have defaults, which is what `{}` would initialize
    from. Every constructor that takes a parameter is `explicit`: C++
    would convert to the class by itself - a pointer, through `bool`; a
    brace list - where C# converts nothing, so native code names the
    class too. Where a tagged one is what C# calls with
    no argument written, the class also gets a default constructor that
    calls it: C++ constructs a member or a base with nothing. Not for a
    struct: there C# has the zero value - `default`, a static, `new S()` -
    whatever constructors it declares, so one that declares some is given
    back the constructor C++ would have had (`S() = default`). One it
    declares itself with no parameter is what C++ runs there instead
    (`runs.md`, `struct-zero`), and a struct that initializes a field
    where it is declared gets none, as C++ would run the initializer
    (`shapes.md`, `default-struct`). A `default`
    argument of a constructor is written with its type (`(S){}`), and
    so is one given as a type parameter C++ deduces.
  - A member inherited from a base that depends on a type parameter
    (`class D<T> : G<T>`), or through one, is reached as `this->x`, a
    static one as `G<T>::x`, from a class nested in `D<T>` too: C++ does
    not look an unqualified name up in such a base, and takes what an
    enclosing scope has of it. A type nested in such a base is refused
    where it is named without the base. A generic method called through
    a member access or as an extension carries the type arguments C# was
    given (`this->template M<int64_t>(x)`), unless one is an array.
  - Refused, since no name tells them apart in C++: two methods that
    still come to one name; two of a type or along its bases that implement one
    generic member (`I<ushort>`, `I<int>`); a member that stands for what a
    base class's member already does without overriding it - implementing
    an interface member again, or one that another type made the same
    function - which C# keeps apart and one virtual function cannot; a
    property or field that hides a base class's, which generic code would
    reach where C# reaches the hidden one; two constructors whose tags
    would be one; two `[ExternC]` methods of one name, which are one C
    function whichever classes declare them.
  - A name is read as it is written. One spelled with `@` or an escape
    (`@r`, `\u005fx`) is refused: every check and the emitter would read
    the spelling. A member, type, parameter or local that begins with `__`
    is refused, since the emitted code keeps its own there (`__drop`,
    `__ret`, `__t0`) - but for what the native side names: an `[ExternC]`
    method, a `[CppName]`, a native type's member, and their parameters.
  - The pool lookup is called from the global scope
    (`::MemPoolGet<T>()`), so no member of that name takes the call.
  - *Not reached:* everything else the emitted code names of its floor
    and of the native side is a plain name (`_drEnter`, `_ASYNC_RES`,
    `AsyncResult`), and so is an `[ExternC]` callee. C++ looks
    a plain name up in the class first: a program that gives a member, a
    nested type or an `[ExternC]` function one of those names - or calls
    an `[ExternC]` function from a class with a member of its name -
    takes its place, unrefused. Nothing here checks that none did.
  - Arguments are emitted as written, so a named one stands in its
    parameter's position, and an optional one left out is the default
    argument C++ declares.
  - A list of values (`[1, 2]`, `new[] { 1, 2 }`) and the elements a
    `params` parameter is given one by one are an array C# makes, which
    has no storage here: refused, except as the initializer of a static
    array (a C array, one rank) and where a native declaration takes an
    array - a parameter, a member stored to, its own conversion; a
    `[CppName]`, a member of a native type or of a `[Structural]` shape,
    one a reference brings - which reads the braces, or the elements, as
    its own. A span is this tree's own type and takes no braces. The
    braces cannot wait in a frame ahead of an `await`. An empty list is
    the empty value of what takes it, as `default` is. A class that
    declares no constructor over a base only a `params` constructor
    constructs from nothing is refused the same way: the call is C#'s.
  - Owed: what the native side names - a `[CppName]`, `[ExternC]` or
    `extern` overload set, a native type's operator - is still resolved
    by C++, from the arguments as emitted. So is an operator generic code
    reaches through a type parameter (Idioms, duck-typed templates): one
    an interface declares stays an operator in the template, and a type's
    operator that implements it is also a C++ operator calling its
    function (`op_Addition__fn`), found where the template is used; for
    `++` and `--` that operator stores what the function returns, as C#
    does. And so are a generic method's type arguments where C# inferred
    them or one is an array: C++ deduces them from the arguments as
    emitted.
- **A `ref struct` is a view** (`Span<T>`, `ReadOnlySpan<T>`): a value that
  may view what the call that returned it was given, and lives no longer
  (`byref.md`, "Views"). C# keeps it out of fields, statics and anything
  live across an `await`.
- `unsafe` pointers = native pointers; `nint`/`nuint` = `intptr_t`/`size_t`;
  C# `long`/`ulong` literals widen suffixes to `LL`/`ULL`; a real literal
  is written from its value (`10000000f` is `10000000.0f`). `%` is for
  integers: the remainder of a real is refused.
- **Fields are uninitialized unless explicitly initialized** (C++ semantics;
  C#'s zero-init does not apply - port initializers literally). And until
  they are: an object is built in C++'s order - the base's constructor,
  then the field initializers as declared, then the constructor's
  statements - where C# runs the initializers first. An inline member
  (next) is storage, never `null`, before the initializer or statement
  that makes it. Code that reads or calls a part ahead of that - from a
  base constructor handed `this`, an earlier initializer, a statement
  ahead of the one that makes it - reads what is not initialized. A
  virtual call from a constructor reaches the class being built, not an
  override. `default`
  of a struct is C++'s `S{}`: its field initializers and a constructor
  callable with no arguments run. A class with
  a **static instance** may have neither field initializers nor a
  constructor that does work: the image runs no static constructors, so a
  static that needs one is a link error - initialize it from an `[Init]`
  method, or declare it as a static inline member (next). A C# static
  constructor fails loud for the same reason. So do a record, a primary
  constructor and a delegate declaration: none has a lowering.
- **A property is a getter and a setter function** (`P()`, `P(value)`; an
  `init` accessor is a setter), replaced as a method is: `virtual` where
  C# says `virtual` or `abstract`, pure where it is `abstract`,
  `override` where it replaces one. An interface declares its members the
  same way - each a virtual function, pure where it has no body, so a
  default body is what a class that gives none inherits; a generic one
  is a class template, as a generic class is - and its
  constants, nested enums and nested interfaces as a class does; a
  `static abstract` member is a constraint on a type argument and
  declares nothing, and a `static virtual` one, whose default a type that
  declares none would not have, is refused. So is a generic method that
  can be replaced: C++ has no virtual template. What needs an implementation file has none there and
  is refused: a static with storage, a task member with a body, a nested
  class or struct. C++ has C#'s mapping of an interface's members only in
  the plain case, and the rest is refused: a class that leaves a member
  to one a base class brings (C++ would take the default body, or none),
  a class or an interface that reaches an interface two ways (two
  bases, which are plain: a virtual base costs every object a pointer), a
  member of an interface with the signature of one it derives, and a
  property of the name of a virtual one - a base's or an interface's -
  that C# keeps apart from it: C++ would take either to replace the
  other one. An indexer is replaced the same way. An interface derives
  in C++ from the interfaces of the program it lists, not from a
  `[Structural]` one or one of the library. A `[CppName]` member is a
  native's stand-in, which is not declared: in an interface the program
  declares it is refused.
  What C++ checks a replacement against is written so that it holds: a
  class a narrower return names is defined first, and an accessor
  replaced alone brings the other along (`using B::P;`). What cannot
  hold is refused: a `[Packed]` class that dispatches (it is copied as
  words), a replacement of a native's member under another name than
  the native's (`[CppName]`), and an abstract `[ByVal]` class held by
  value.
  A getter is a const member function, so a
  field it hands out by `ref` - or one held by value that it reaches
  through - is declared `mutable`; a `ref` through a pointer it holds needs
  nothing, like a span's. A write calls the setter, and a compound
  one the getter first (`P += x` -> `P(P() + x)`): its receiver prints
  twice, so one that runs code - a call, a getter, a step - fails loud.
  The value of such an assignment is the value assigned, as the
  property's type, and not a read of the getter: where it is used
  (`a.P = b.P = 0`, `x = (p.P = n) + 1`) it is taken ahead of the call
  and stands after it. Where no statement stands to take it - a body
  that is one `return`, an initializer, a loop's condition with nothing
  else in it to split - it is refused. Given to a discard
  (`_ = p.P = 5`) it is not used.
  `P++` fails loud, since
  there is no storage to step - write `P += 1`. A get-only auto-property
  written by its constructor is a store to its backing field, which `++`
  steps too. A property or indexer that returns a `ref` is written through
  like any lvalue (`p->R() = v`, `(*p)[i]++`); an indexer has a getter only,
  so a write to one that returns no `ref` fails loud.
- **`a ??= b`** tests and assigns pointer (`T?`) storage whose read runs no
  code (`a ? a : (a = b)`: the target prints three
  times); any other target fails loud. **`a ?? b`** is GNU `a ?: b`, which
  reads `a` once. Both test a pointer. Over an await the test runs
  ahead of it, and `??=` then stores whatever the target holds by then.
- **A discard has no storage.** `_ = x` is its right side, dropped
  explicitly as a statement (`(void)(x)`). `out _` is refused: the callee
  still writes somewhere, so declare a local and pass that.
- **Operands evaluate left to right**, as C# says: a read is not shown
  what the call after it writes, a receiver is reached before its
  arguments, an assignment's target before its value (`tac-ir.md`,
  "Evaluation order"). Where no temp can hold an operand - the arguments of
  a native callee, a lambda body, a field initializer, an arrow property -
  an order C++ does not promise fails loud: name the operand in a local,
  or give the member a block body. **A native getter only reads**: an
  `extern` property or indexer is taken for a read of storage, never for
  code that changes any, so one that does belongs in a method. What is
  still open across an await is residue 6 there.
- **`readonly T? f` given a `new` is an inline member** (`byref.md`,
  mechanism A): the object is embedded in the container as the created
  type and constructed in place - by the field's initializer, or by one
  top-level `f = new T(...)` in every constructor - and reading `f` is its
  address. No pool block, no pointer, no release. A `static readonly` one
  is static storage that the generated `minuteos_init()` constructs before
  any `[Init]` method runs; it lives for the program, and may be the
  instance of its own class (the singleton). An instance member is
  borrow-only (member access and arguments the callee does not keep).
- `async Task<T>` = the direct-resume ABI `async_res_t M(_drState __ret, void* __retf, args)` — the caller passes its resume state and frame as the call linkage;
  bare-Task forwarders are frameless; `throw new <[Exception] T>(value)` is
  the transpiled `async_throw`, propagating through awaits.

### Value vs reference — a recorded direction, not the current contract

In a `[ByVal]` class the `?` annotation carries **two** things at once:
nullability *and* the value/pointer choice (`T` = value, `T?` = pointer). Those
are orthogonal axes, and overloading them is the root of the `T?`/`T` interop
friction (the rejected `T?`→`T` by-value argument above is one symptom). A
reference class, the default, separates them: it is **by reference** - a
pool, stack or inline object under static ownership (`memory.md`) - and `?`
means only nullability. This is C#'s own reference model delivered without a
GC. What it may not do yet, and what it is still owed, is `byref.md`
(Sequence, step 4).

## Attributes

| attribute | meaning |
|---|---|
| `[Constexpr] [Inline] [Const]` | emit constexpr / ALWAYS_INLINE / const. A `[Constexpr]` constructor's leading stores to its class's own members are its initializers, each member once: from a second store to one, or a store to a base's, on, the body |
| `[Friend(typeof(X))]` | friend declaration |
| `[Operator("||")]` | static method emits as an operator C# cannot overload (incl. `+=`) |
| `[CppName("x")]` | native stub: referenced by that exact name, never emitted; on instance members = duck-typed field access. Its C# body runs in the run gate alone (`runs.md`): a stub a row reaches gives there what its C++ gives |
| `[Include("h")]` | header a native stub lives in. A stub without one, and a function or type the type map maps, bring the header the map's `includes` names for their C++ name; a type of the program brings none, whatever it is called |
| `[ExternC]` | static method emitted as a free `extern "C"` function under its C# name: the linker-facing surface (libc entry points, `__aeabi_` helpers). Declared after the class it is written in, in that class's namespace; one of a struct, after the struct, outside any namespace |
| `[CppType("const char*")]` | pins a parameter's emitted type (async pointer params travel as `nint`; call sites cast back, a `ref` or `out` argument as a reference to it). On a `string` it makes the parameter a C string, which only a native stub's or an `extern` method or constructor takes: given only a string C# knows whole, written as the literal (`string =` below) |
| `[ConstPointer]` | parameter is `const T*` |
| `[Owned]` | static ownership pin (docs/memory.md Tier 1). On a `T?` **return**: the method hands the caller an owner — its `return new T()` pool-allocates (`new (::MemPoolGet<T>()->Alloc()) T()`), the receiving local gets `::MemPoolGet<T>()->Free` placed on every exit; inferred without the pin when every return is an exact-type `new` or producer call. On a `T?` **parameter**: the callee assumes the release; the argument must carry ownership (fresh `new`, producer call, or a top-level non-awaited handoff of an owner). On a `T?` **field**: the container's teardown frees it; every ctor assigns it exactly once, it is borrow-only elsewhere, and the carrying type cannot travel by value. Declared `T?`, with `T` a reference class, the field is a **slot** (docs/handoff.md): it starts empty, `f = source;` refills it and `f = null;` empties it, releasing what it held, and `Own.Take(ref f)` hands that back as an owner |
| `[ByVal]` | the class has the value model: `T` is a value that is copied, `T?` a raw pointer the program manages. Without it a class is a reference class (Core contracts). For small values that are copied, hardware register blocks and the kernel's hand-managed nodes. A static class, a `[Collected]` class and a native stub (`[CppName]`) carry none; a class and its base agree. On a partial class it may be repeated on each part |
| `[Collected]` | Tier 2 (docs/gc.md): the class opts into the precise collector — instances live in the collected arena, may be freely shared and form cycles, and are reclaimed by tracing from the parked tasks' frames and the statics. The domain is closed at the declarations: a collected class is a non-static class whose base chain is collected and whose pointer fields point only at collected objects; `C?` may sit in a local or parameter (not a worker's), a static, or a collected object's field — never by value, as a type argument (`Span<C?>`, `Task<C?>`), an array element, an `object`, a `Ptr`/`Unsafe`/`[CppType]` surface, an address, or an `[Owned]` location; nor may interrupt-reachable code store one (see `[Handler]`). **`new C(args)` may suspend the task**: it is legal only in an async (non-worker) method's own body, where it lowers to the awaitable allocation — the arena bump, or a park-collect-retry when full (the suspension is the collector's safepoint). If a full collection still leaves no room, the allocation raises the kernel's `GcExhausted` exception in the task, which propagates through its awaits and ends it — so a method that allocates a collected type can throw |
| `[Packed(words)]` | out-of-line methods returning the type get the register-return impl/wrapper split; a virtual one returns the object |
| `[Worker]` | async method whose body runs straight through on a stack of its own; each await yields through the context switch (docs/workers.md) |
| `[AsyncOnce]` | frameless wait intrinsic (called bare; the wait subscription goes to the TCB) |
| `[Structural]` | C#-only constraint interface: gives the compiler the members a C++ template duck-types; never emitted |
| `[Exception]` | kernel exception type (DECLARE/DEFINE_EXCEPTION) |
| `[Peripheral("NAME","BASE")]` | memory-mapped peripheral: after the value class, emits `#undef NAME` / `#define NAME CM_PERIPHERAL(Class, BASE)`. `NAME` may be function-like (`"GPIO_P(n)"`) for a family at a computed base. On a **static class of extension methods** on a (generated) `X_TypeDef` register block, it instead synthesizes one `_X : X_TypeDef` subclass-view from the extensions (receiver → `this`) and emits one accessor; **repeat it** (`[Peripheral("I2C1","I2C1_BASE")] [Peripheral("I2C2",…)] …`) for an indexed peripheral — one type, one accessor per numbered instance, with a base-derived `Index()` that folds to a constant for a constant accessor (see docs/hardware-support.md) |
| `[Union]` / `[Bitfield(n)]` | bit-packed value type: data fields emit inside an anonymous union, public whatever access each is written with; a contiguous `[Bitfield]` run packs into an anonymous struct (`type name : n`) |
| `[IfDefined("MACRO")]` | member emitted inside `#if MACRO` / `#endif` (present only when a native macro, e.g. `GPIOx_BASE`, is defined for the part), its definition and its teardown too. What uses it is under the macro only where it says so itself |
| `[CppMacro("NAME","BODY",ifDef?)]` | emits `#define NAME BODY` after the type, optionally `#if`-gated (accessor aliases like `PA`/`pA(...)`); repeatable |
| `[DeferInline]` | ALWAYS_INLINE method declared in-class but defined after every type in the file, where a sibling it dereferences (`port->…`) is complete. A header body that names a later type is placed there without it |
| `[Handler(slot)]` | whole-program vector registration: every `[Handler]` public static parameterless method is collected at transpile time — slot 1 (reset) mandatory, duplicates fail hard, sized to the highest registered slot. What gets generated is a per-image **policy**: a direct-entry flash table (`__vectors.g.cpp` — bootloaders and static images; registering only reset yields the 8-byte 1.x table), or (with the kernel) RAM-table initialization — pre-placed static entries + trampoline defaults, VTOR→RAM — which is the 1.x scheme and **required** whenever interrupts must survive flash erases. Runtime-claimed IRQs always go through 1.x's delegate table + 5-instruction IPSR trampoline (its `ldmia {r0, pc}` is unwritable in C++); critical ISRs place their code in RAM with `[Section(".ramfunc")]`. In a program with `[Collected]` types, code reachable from a handler (every slot but reset) may read collected objects but never store a collected pointer or allocate one, and every call in it must be statically followable — collections run with interrupts enabled (docs/gc.md, the interrupt fence) |
| `volatile` field | passes straight through to C++ `volatile` — C#-*defined* MMIO register blocks (`public volatile uint CTRL;`) and ISR-shared state |
| `[Init(order = 0)]` | whole-program init registration: every `[Init]` public static parameterless method in the compilation is collected into one **generated** `minuteos_init()` of direct calls — ascending order, ties by qualified name (deterministic). The startup binds it with `[CppName("minuteos_init")]`. Replaces minuteOS 1.x's linker-section function registries (`.rospec.hwinit.fn` pointer arrays + `__hwinit_start..end` walking) and `__init_array` iteration: no tables, no indirection — the transpiler sees the whole program, so it just writes the calls. Ahead of them it calls the `__cctor` of every class with static inline members (class-name order). Emitted only when something registers or such a member exists |
| `[Section(".isr_vector")]` / `[Used]` / `[Weak]` | linker placement on fields/methods → `__attribute__((section/used/weak))` on the **definition** (declaration stays clean). A non-constexpr static array field with an initializer declares `static T x[];` in-class and defines out-of-line — the vector-table shape. Enables fully C#-authored startup (see `minuteos2/`) |
| `[RegisterFields("TIM_CCMR1")]` | register **field view**: a `[CppName("uint32_t")]` struct whose properties name one hardware register's fields, lowered through the CMSIS `<prefix>_<FIELD>_Pos/_Msk` defines. `reg = new() { F = v, … }` → one composed store (unlisted fields zero); `reg = reg with { F = v }` → one `MODMASK` (unlisted fields preserved); `reg.F = v` → single-field `MODMASK`; `reg.F` → masked extract. The access count/order is always exactly what the source says — writes are never merged behind your back, so ordered sequences (`WPR = 0xCA; WPR = 0x53;`) stay ordered; combining is the explicit `new`/`with` form. Compound ops on a field (`reg.F |= x`) are rejected (they would hide a second volatile read). A store to a field is a statement: where its value is used it is refused, as the `MODMASK` has none to give but the register. A `_raw` alias (`[CppName]` duck-typed to the same register) keeps `ref`-taking (`MODMASK`/`await_mask`) working |
| `partial` class, struct, interface | merged into one emitted C++ type across all its declarations (even in different files) — a generated driver partial (accessors + generated methods) composes with a hand-written partial's behaviour on one type; emitted at the declaration with the base clause, and members pulled in from other files bring their cross-file includes with them |

## Injected surfaces (never emitted)

- `MinuteOS.Async` - suspend intrinsics (Delay*/Sleep*/Yield/`*Timeout`) and
  the masked-wait family (`WaitMask[Not]`, `AcquireMask*`, `WaitSignal*`).
- `MinuteOS.Timeout` - the native `::Timeout`: its factories and `Infinite`.
- `MinuteOS.Ptr` - typed-pointer casts C# cannot express: `Cast<T>(void*)` =
  `(T*)p`, `Of(T?)` = the pointer itself, `Construct<T,...>(mem, args)` =
  placement new.
- `MinuteOS.Va` - varargs consumption: `Arg<T>/Ptr<T>` = `va_arg`,
  `Copy`/`End` = `va_copy`/`va_end` (C# consumes but never creates a va_list).
- `MinuteOS.KernelTask` - `Run(obj, Method[, args])` spawns any async method as a
  kernel task through the `_drTaskRun` runtime macro, which binds the call
  synchronously on the caller's stack (`obj->Method(root, args...)`) onto one
  shared, non-templated `DirectTask` - no per-signature bridge frame.
- `System.Runtime.CompilerServices.Unsafe` - `As<From,To>(ref)` = `(To&)x`
  (union punning), `Read/Write<T>(p)`, `AsPointer(ref x)` = `&x`, `SizeOf<T>`.

## BCL mappings

The .NET library is not there when the program runs. A member of a
`System` type is written only where a rule of the dialect writes it (a
`Length`, a delegate's call, `Unsafe`), where the type map names a function
for it, or where the map gives its type a C++ type whose member it then is
(`Span<T>`), or where an interface leaves it to whatever implements
it; a constant is the value C# gives it (`int.MaxValue`,
`Math.PI`), held to what a constant here can be (`char.MaxValue` is no
byte, `float.NaN` no finite number); any other is refused where it is
emitted. So is a type of the library the map gives no C++ type, where a
type is written for it: a declaration, a cast, a `new`, a constant of
it (`decimal`, `System.DayOfWeek.Friday`). A class or an interface
derives in C++ from what is a class there: a library interface it lists
(`IDisposable`, `IEquatable<T>`) and a `[Structural]` one are not, and
what implements them is found by name. The map's functions
(`TypeMap.cs`) live in `base/Math.h`, which needs no C or C++ library, and
behave as C# defines them: `Math.Min/Max/Abs/Clamp` =
`::_min<T>` and the rest, `T` being the overload C# chose (a NaN is handed
on, `-0` is below `+0`; where C# throws - `Abs` of the smallest integer,
`Clamp` with its bounds crossed, `HasFlag` of another enum - a value comes
back: `runs.md`, `throws`; `float` and `double` arithmetic is the core's
or libgcc's, as anywhere); `BitOperations.LeadingZeroCount/TrailingZeroCount/PopCount` =
`::_clz<T>`/`::_ctz<T>`/`::_popcount<T>` (a zero counts all its bits);
`BitConverter.SingleToUInt32Bits`/back = `::_bits<To, From>`; `Enum.HasFlag`
= `::_has`, a function of what it is called on; `Math.Sqrt` and `MathF.Sqrt/Sin/Cos/Tan/Abs/Atan2` = the
compiler's `__builtin_` of that name: an instruction where the core has
one, else a call of the C function, which the image must then bring.
`Task.Delay/Yield` =
suspends; array fields with initializers = C arrays (`.Length` = the
initializer's count; taken as a value, the span of its elements - a
`[Constexpr]` one only as a `ReadOnlySpan`; the native side takes the array
itself); any other array = a `Span` (`.Length` = `(int)Length()`);
`fixed T x[n]` = embedded arrays, whose size is written as the count C#
gives it, a character in it too, unless it names what is the native side's;
`stackalloc` = a local array, and beside it the view of it where a `Span`
takes it, or the pointer where that is written to (declared without
elements: an initializer is refused; it ends with its block, so a view of
it kept longer is refused, and what it holds at first is undefined);
`delegate*<A, R>` = C function pointers; string literals in `char[]` tables.
`string` = `ReadOnlySpan<char>` over static text, wherever it is read: in
what this side emits and in a native stub alike. Only a literal makes one,
a byte for each ASCII character. A string C# knows whole is written as
that view, not as a C literal whose type C++ would pick: a literal, a
`nameof` and a `+` of constants from the value C# gives them, each
character escaped as C++ needs; a join is refused where it is emitted and
a piece of it is the native side's to say. A constant's name is written as
its value too, wherever it is read - not one the native side declares,
which is read by its name whatever its stub puts in its place. A `\x80` to
`\xFF` names a byte, as in a `char`, and stays that byte through the joins
and the constants that carry it, where any other character past ASCII is
its UTF-8 bytes; a constant in a form that is not written from its pieces
(`$"..."` of constants) and half of a surrogate pair are refused.
`null` is the view of nothing, which is
not the empty string. `==` and `!=` compare what two strings say
(`::_same`, `base/Span.h`). A `switch` over a string, and `??` and `??=`
over one, are refused: C++ has no form of them for a view.
A C string is what a native stub takes where it says so: a `string`
parameter that a method or a constructor of a native stub, or an `extern`
one, pins to a C++ type (`[CppType("const char*")] string s`), a stub's
pinned `params` of them, and what a stub does not call a string at all -
an `object`, a `params object[]` - behind which C's `...` may stand. The
argument given there is written as the C literal - bare for a
`const char*`, which a macro may take apart, cast to any other pin, `null`
as `nullptr` - and must be a string C# knows whole written in its place: a
constant, or what a conditional picks among constants, since the view any
other string is has no terminator; a pick that an `await`, or the order
of its statement, holds in a temp ahead of the call is a view there, and
is refused the same. A stub's type parameter that C++ deduces takes the
literal of a string C# knows whole and any other as the view (one the call
names is the view C# says), and a pinned parameter that is not a `string`
takes that literal cast to the pin, any other string cast as it was. A stub that says `string` unpinned
where the native takes `...` hands it a view and C++ says nothing: pin it.
The pin anywhere else is refused: on a parameter this side emits, where
the string would be read as a view, on a `ref`, `out` or `in` one, and on
an operator's, a conversion's or an indexer's operand, an extension's
receiver and a `string[]`, which no argument list hands a C string to. Any other built-in `+` or `+=` of a string is refused, as the
joined bytes have nowhere to stand.
Open: `$"..."`, also refused, is the form a string built as the program
runs is to take, through C#'s interpolated string handlers into a sink the
program names, with no string made on the way.

## Idioms

- **Pointer-to-link** (`T** p`): a `void*` field + `Unsafe.Read/Write<T?>` +
  `Unsafe.AsPointer(ref x.next)` (see SelfLinkedList, MemPool, Pipe).
- **Duck-typed templates**: generic classes with `[Structural]` constraints
  (or System.Numerics operator interfaces, dropped at emission).
- **Size template params** have no C# surface - ports take external storage
  (RingBuffer, MovingAverage) or stay native (pool selection layers).
- **Async + pointers**: pointer work sits in `unsafe {}` blocks (emitted as
  plain scopes), awaits outside; pointer params travel as `[CppType]` nints.
- **Frame-as-object** originals (Receiver/Transmitter) move their frame state
  onto the instance and spawn helpers via `KernelTask.Run`.
