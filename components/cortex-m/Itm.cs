// ITM stimulus-port trace (architectural: ITM at 0xE0000000, CoreDebug at
// 0xE000EDF0 - the same on every Cortex-M3/M4/M7). This is the v2 C# floor for
// what minuteOS 1.x spelled as Cortex_DebugWrite, plus the trace-enable a
// debug probe normally performs: a byte reaches the probe's trace stream
// synchronously. Registers are reached as pinned single-field views - the
// T? = T* pointer contract - so a volatile field store is the honest MMIO write
// (a [CppName] property setter would emit a call, not the pinned address).
using MinuteOS.Attributes;

//! One 32-bit MMIO register, reached through a pinned pointer.
public class Reg32 { public volatile uint V; }
//! Stimulus port, byte view: an 8-bit write is one trace packet (one char).
public class ItmStim { public volatile byte U8; }

public static unsafe class Itm
{
    [CppName("((Reg32*)0xE000EDFC)")] static Reg32? Demcr => null;   // DEMCR: TRCENA
    [CppName("((Reg32*)0xE0000FB0)")] static Reg32? Lar => null;     // lock access
    [CppName("((Reg32*)0xE0000E80)")] static Reg32? Tcr => null;     // trace control
    [CppName("((Reg32*)0xE0000E00)")] static Reg32? Ter => null;     // port enable
    [CppName("((Reg32*)0xE0000000)")] static Reg32? Fifo => null;    // port 0 status
    [CppName("((ItmStim*)0xE0000000)")] static ItmStim? Stim => null;

    const uint Trcena = 1u << 24;

    //! Power on trace and enable stimulus port 0. A debug probe normally does
    //! this out of band; a self-contained image (or a trace model like Renode)
    //! needs it done in software before Write emits anything.
    public static void Enable()
    {
        Demcr.V |= Trcena;
        Lar.V = 0xC5ACCE55;   // unlock the ITM registers
        Tcr.V = 1;            // ITMENA
        Ter.V = 1;            // stimulus port 0
    }

    //! Push one byte to stimulus port 0, synchronously. Drops it if trace is
    //! off or the FIFO never drains - never blocks the caller indefinitely.
    public static void Write(byte b)
    {
        if ((Demcr.V & Trcena) == 0 || (Ter.V & 1) == 0) return;
        uint wait = 2550;
        while (Fifo.V == 0) if (--wait == 0) return;
        Stim.U8 = b;
    }
}
