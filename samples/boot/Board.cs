// Decentralized init, the 2.0 way: any file marks a public static method [Init]
// and the transpiler - which sees the whole program - collects them into one
// generated minuteos_init() of direct, ordered, inlinable calls. This replaces
// minuteOS 1.x's linker-section function registry (.rospec.hwinit.fn pointer
// arrays walked at runtime between __hwinit_start/__hwinit_end): no tables, no
// indirection, deterministic order ([Init(order)] ascending, then name).
using MinuteOS.Attributes;

public static unsafe class Board
{
    //! Init sequence tracker: each step must observe its predecessor's value.
    public static uint InitSeq;

    //! "Clocks" come up first (negative order runs before default 0).
    [Init(-10)] public static void EarlyInit() { InitSeq = InitSeq == 0 ? 1u : 0xBAD; }

    //! Default-order init from another file's perspective (see Program.LateInit).
    [Init] public static void MidInit() { InitSeq = InitSeq == 1 ? 2u : 0xBAD; }
}
