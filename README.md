# minuteOS 2

An operating system for microcontrollers, written in C#.

There is no .NET runtime on the device and no interpreter. A transpiler
reads the whole program (startup code, kernel, drivers, your application)
and writes plain C++, which a stock GCC or clang embedded toolchain
compiles. An `async` method becomes a small state machine. Where each object
lives, and where it is freed, is decided at build time.

```csharp
async Task Ticker()
{
    for (uint i = 0; i < 3; i++)
    {
        await Async.DelayTicks(100000);
        Print("tick\n");
    }
}
```

That task, the kernel that runs it and the startup code around them make
a Cortex-M3 image of 1.3 KB.

## Try it

You need the .NET SDK 10, a Cortex-M toolchain (`gcc-arm-none-eabi`, or
`clang` with `lld` and `llvm`), `qemu-system-arm`, and a host `g++` for
the tests.

```sh
dotnet build MinuteOS.slnx
dotnet test
eng/check-boot.sh        # builds the sample image and boots it under QEMU
```

To build a project of your own, follow
[Getting started](docs/driver/getting-started.md).

## Where it stands

Early, and moving. Everything runs on emulators today (QEMU and Renode);
nothing has been run on a real chip yet.

| | |
|---|---|
| [The transpiler and the dialect](docs/status/transpiler.md) | builds and boots the whole sample image, with gcc and clang |
| [Memory](docs/status/memory.md) | where an object lives and dies is decided at build time; a borrow checker refuses what it cannot prove |
| [The garbage collector](docs/status/gc.md) | opt-in, for the objects that need to be shared |
| [Async, the kernel and workers](docs/status/async.md) | cooperative tasks, waits and interrupts, in a kernel of under 1 KB |
| [Byte streams](docs/status/io.md) | the pipe that the drivers are built on |
| [The build driver](docs/status/build.md) | `mn` builds a project and runs it in an emulator |
| [Hardware](docs/status/hardware.md) | Cortex-M3 and M4; chip support lives in [`pal`](https://github.com/minuteos/pal) |

Each page lists what works, the known limitations and what is not there
yet. The [documentation index](docs/README.md) has the design records
behind them.

## Related

- [`minuteos/pal`](https://github.com/minuteos/pal): platform support,
  with register blocks generated from vendor SVD files and the first
  driver.
- [`minuteos/lib`](https://github.com/minuteos/lib): minuteOS 1.x, in
  C++. Version 2 is written fresh in C#; nothing is ported.

## License

MIT. See [LICENSE.txt](LICENSE.txt).
