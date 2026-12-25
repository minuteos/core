// The emulation platform layer: the kernel's platform contract (monotonic time
// + sleep hooks) implemented for QEMU/Renode. Mono time derives from SysTick
// free-running at the emulated core clock (24-bit down-counter + a wrap
// accumulator in the [Handler] ISR). Sleep is a no-op - the 1.x qemu-arm
// platform makes the same call (PLATFORM_SLEEP() empty): emulated cycles are
// free, and the sleep/wake machinery (CORTEX_SCHEDULE_WAKEUP over an RTC/LPTIM
// + WFE) is per-target work that belongs to a real-silicon port. The kernel
// only ever sees Mono()/PreSleep()/Sleep().
using MinuteOS.Attributes;

public static unsafe class Platform
{
    // starts one rollover short of the 32-bit wrap: every boot runs with the top bit set, and its first rollover is the wrap
    static volatile uint wraps = 0xFF;   // SysTick rollovers (high bits of mono time)
    public static uint isrPulse;     // advances every wrap ISR - a waitable word for tests

    const uint Reload = 0xFFFFFF;    // full 24-bit range

    //! Starts the timebase (before any kernel activity).
    [Init(-100)] public static void Start()
    {
        var st = Cortex.SysTick;
        st.LOAD = Reload;
        st.VAL = 0;
        st.CTRL = SysTickRegs.ENABLE | SysTickRegs.TICKINT | SysTickRegs.CLKSOURCE;
    }

    //! SysTick rollover: accumulate the mono high bits (and pulse for tests).
    [Handler(Vec.SysTick)] public static void SysTickWrap()
    {
        wraps += 1;
        isrPulse += 1;
    }

    //! Monotonic time in SysTick clocks (the kernel's MONO_CLOCKS). The wrap
    //! counter and the live down-counter are combined with a re-read to close
    //! the rollover race.
    public static uint Mono()
    {
        uint w, v;
        do { w = wraps; v = Cortex.SysTick.VAL; } while (w != wraps);
        return (w << 24) + (Reload - v);
    }

    //! 1.x PLATFORM_CLEAR_WAKEUP_EVENT point: nothing to clear when sleep spins.
    [Inline] public static void PreSleep() { }

    //! 1.x PLATFORM_SLEEP(t, maxSleep): the emulation platform spins (see header
    //! comment); a silicon platform programs its wakeup compare and WFEs here.
    [Inline] public static void Sleep(uint t, int maxSleep) { }
}
