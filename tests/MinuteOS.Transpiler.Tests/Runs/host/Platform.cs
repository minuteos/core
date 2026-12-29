// The run gate's platform (docs/runs.md): time passes only where the kernel sleeps, so a run is the same every time.
public static class Platform
{
    // short of the 32-bit wrap, as on the emulation platform: a row that waits 4096 ticks crosses it
    static uint now = 0xFFFFF000;
    public static uint Mono() { return now; }
    public static void PreSleep() { }
    public static void Sleep(uint t, int maxSleep) { now = t + (uint)maxSleep; }
}
