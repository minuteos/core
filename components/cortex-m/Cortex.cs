// Cortex-M architectural surface, C#-first: the vector slot numbers, the
// SysTick register block and the interrupt controller's words. Unlike the
// ports, the block is *defined* here, not bound to a CMSIS typedef -
// `volatile` fields carry the MMIO semantics, and the accessor pins the
// architectural address (same on every Cortex-M).
using MinuteOS.Attributes;

//! Vector table slot numbers (architectural).
public static class Vec
{
    public const int Reset = 1;
    public const int Nmi = 2;
    public const int HardFault = 3;
    public const int SvCall = 11;
    public const int PendSv = 14;
    public const int SysTick = 15;
    public const int Irq0 = 16;   // external IRQs start here
}

//! The worker context switch (docs/workers.md): [Worker] method bodies run
//! linearly on private stacks, bridged through SVC. The handler is naked asm
//! in the native floor; the [CppName] stub registers it in the vector table.
public static class Workers
{
    [Handler(Vec.SvCall), CppName("_wkSvc"), Include("minuteos/worker.h")]
    public static void SvcHandler() { }
}

//! The SysTick timer register block (architectural, 0xE000E010 on every part).
[ByVal] public unsafe class SysTickRegs
{
    public volatile uint CTRL;
    public volatile uint LOAD;
    public volatile uint VAL;
    public volatile uint CALIB;

    public const uint ENABLE = 1 << 0;      // count
    public const uint TICKINT = 1 << 1;     // fire the SysTick exception
    public const uint CLKSOURCE = 1 << 2;   // core clock
}

//! The interrupt controller's set-enable and set-pending words (architectural), indexed by external interrupt number.
public static unsafe class Nvic
{
    [CppName("((volatile uint32_t*)0xE000E100)")] static uint* SetEnable => null;
    [CppName("((volatile uint32_t*)0xE000E200)")] static uint* SetPending => null;

    public static void Enable(int irq) { SetEnable[irq / 32] = 1u << irq % 32; }
    public static void Pend(int irq) { SetPending[irq / 32] = 1u << irq % 32; }
}

public static unsafe class Cortex
{
    //! The SysTick instance at its architectural address.
    [CppName("((SysTickRegs*)0xE000E010)")] public static SysTickRegs? SysTick => null;
}
