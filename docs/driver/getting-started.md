# Getting started

A first project: one task that prints three times, built for the
Cortex-M3 board QEMU emulates and run there.

## What you need

- Linux (nothing else has been tried)
- .NET SDK 10
- a Cortex-M toolchain: `gcc-arm-none-eabi`, or `clang` with `lld` and
  `llvm`
- `qemu-system-arm`
- `git`
- a checkout of this repository, built: `dotnet build MinuteOS.slnx`

There is no installed `mn` yet, so run it from the checkout. An alias
keeps the commands below short:

```sh
alias mn='dotnet <core>/src/MinuteOS.Cli/bin/Debug/net10.0/mn.dll'
```

## The project

`mn new` makes a directory with a `minuteos.yaml` and a `src/` folder.
What it puts there is a C++ "hello" for the build machine, so replace
the source file and the project file:

```sh
mn new mini && cd mini
rm src/main.cpp
cp <core>/eng/harness/semihosting.h src/    # lets the program print through QEMU, and exit
```

`minuteos.yaml`:

```yaml
name: mini
components: [kernel]
configurations:
  qemu:
    targets: [qemu-lm3s6965]
    steps:
      - name: qemu
        phase: Run
        config:
          args: '-machine lm3s6965evb -monitor null -serial null -nographic -icount shift=6,sleep=off -semihosting -kernel "{image}"'
```

- `components` names what the project is built from. `kernel` brings
  the scheduler and what it needs.
- `targets` names the machine. `qemu-lm3s6965` brings the Cortex-M3
  settings, the startup code and a linker script. Add `clang` to the
  list to build with clang; with no `arm-none-eabi-g++` installed you
  must.
- The `qemu` step tells `mn run` how to start the image.

`src/Program.cs`:

```csharp
using System.Threading.Tasks;
using MinuteOS;
using MinuteOS.Attributes;

public class Program
{
    static readonly Program inst = new Program();

    [CppName("sh_write0"), Include("semihosting.h")] static void Print(string s) { }
    [CppName("sh_exit"), Include("semihosting.h")] static void Exit(int code) { }

    async Task Ticker()
    {
        for (uint i = 0; i < 3; i++)
        {
            await Async.DelayTicks(100000);
            Print("tick\n");
        }
        Exit(0);
    }

    public static void Main()
    {
        KernelTask.Run(inst, inst.Ticker);
        Kernel.Run();
    }
}
```

The bodies of `Print` and `Exit` are never used: `[CppName]` binds each
to a C function from the header `[Include]` names. An editor will not
resolve `using MinuteOS;` yet; there is no project file for it.

## Build and run

```sh
mn restore     # fetches the core package from GitHub, pins it in minuteos.lock
mn build       # -> out/qemu/mini.elf
mn run         # tick, tick, tick
```

The image is 1.3 KB of code. QEMU also prints `Timer with period zero,
disabling`; ignore it.

`mn restore` takes the current `core` from GitHub, which can be newer
than your checkout. To build against the checkout, put
`sources: { core: <core> }` in `minuteos.yaml` before the first build and
skip `mn restore`. Do not switch between the two later without `mn clean`:
a defect in `mn` then deletes source files
([build status](../status/build.md)).

## Commands

`mn --help` lists them all. The ones a first project meets:

| Command | What it does |
|---|---|
| `mn new <name>` | makes a project directory |
| `mn restore` | fetches the packages the project names |
| `mn build [-c <configuration>]` | builds one configuration, or all of them |
| `mn run [-c <configuration>]` | builds, then starts the image |
| `mn info` | shows the resolved targets, components and settings |
| `mn clean` | deletes `out/` |

A second `mn build` with nothing changed runs no compiler.

## Where next

- [The build driver's status](../status/build.md): what works and what
  to watch out for.
- [`configuration.md`](configuration.md): the project file. Partly out of
  date: `dependencies:` no longer loads, and steps on a target are
  ignored.
- [`packages.md`](packages.md): where components and targets come from.
- [The dialect's status](../status/transpiler.md): which C# is accepted.
