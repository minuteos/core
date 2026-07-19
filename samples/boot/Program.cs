// Boot + kernel proof. The memory checks verify the C#-authored reset handler
// ran (`initialized` only reaches RAM through its copy loop; `zeroed` must read
// 0), the init counter verifies the generated [Init] chain ran in order, and
// KernelTest then runs real C# async tasks on the C#-authored kernel. The
// verdict is reported via semihosting (QEMU) and left in RAM (Renode reads it).
using MinuteOS.Attributes;

public static unsafe class Program
{
    static uint initialized = 0xDEADBEEF;   // .data: present only if the copy ran
    static uint zeroed;                     // .bss: must read 0

    // semihosting test harness (the observer, not the OS)
    [CppName("sh_write0"), Include("semihosting.h")] static void Print(string s) { }
    [CppName("sh_exit"), Include("semihosting.h")] static void Exit(int code) { }

    //! Last [Init] step (order 10, after Board's -10 and 0), from another file -
    //! proves the generated sequence is whole-program and deterministic.
    [Init(10)] public static void LateInit() { Board.InitSeq = Board.InitSeq == 2 ? 3u : 0xBAD; }

    //! Final verdict, readable from outside the machine (Renode checks RAM).
    static uint bootResult;

    public static void Main()
    {
        bool ok = initialized == 0xDEADBEEF && zeroed == 0;
        // prove the values are RAM-backed, not read through to flash
        initialized += 1;
        zeroed += 2;
        ok = ok && initialized == 0xDEADBEF0 && zeroed == 2;
        // all three [Init] steps ran, in order, before main
        ok = ok && Board.InitSeq == 3;

        // the kernel: C# async tasks on the C#-authored scheduler
        ok = ok && KernelTest.RunAll();

        bootResult = ok ? 0x600DB007u : 0xBADB007u;

        // Trace the verdict over ITM - the interpolation expands to direct
        // stimulus-port writes (docs/interpolated-strings.md). Enable trace first
        // (no debug probe in the loop); a trace model such as Renode captures it.
        Itm.Enable();
        Debug.Line($"boot ok={ok} initseq={Board.InitSeq} verdict={KernelTest.verdict} done={KernelTest.doneCount}");

        Print(ok ? "RESULT:PASS\n" : "RESULT:FAIL\n");
        Exit(ok ? 0 : 8);
    }
}
