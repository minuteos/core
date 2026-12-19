#!/usr/bin/env python3
"""The livability probe of docs/byref.md: everyday reference-style C# idioms,
written as C# writes them - a class type is a reference, with no `?` - and
run one by one through the transpiler. It measures how much ordinary object
code the ownership tiers can carry: every idiom passes except the one whose
rejection is the point (marked REJECT). This probe only transpiles; the
shapes gate compiles the same programs
(tests/MinuteOS.Transpiler.Tests/Shapes/ref.shapes).

    dotnet build src/MinuteOS.Transpiler.Cli && python3 docs/byref/idioms.py
"""
import glob, os, re, subprocess, sys, tempfile

ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
BINS = glob.glob(os.path.join(ROOT, "src/MinuteOS.Transpiler.Cli/bin/**/minute-cs.dll"), recursive=True)
if not BINS:
    sys.exit("build the CLI first: dotnet build src/MinuteOS.Transpiler.Cli")

PRELUDE = """using System.Threading.Tasks;
using MinuteOS;
using MinuteOS.Attributes;
public class Engine { public int rpm = 0; public void Start() { rpm = 1; } public int Rpm() { return rpm; } }
public class Bus { public int n = 0; public void Send(int v) { n += v; } }
public class Shape { public virtual int Area() { return 0; } }
public class Circle : Shape { public int r = 1; public override int Area() { return 3 * r * r; } }
public static class Util { public static int Use(Engine e) { return e.Rpm(); } public static Engine Make() { return new Engine(); } }
"""

# (name, source, expected) - expected is "pass", or "REJECT" for a program that
# static ownership must refuse.
IDIOMS = [
    ("local object, used and dropped",
     "public class W { static int F() { Engine e = new Engine(); e.Start(); return e.Rpm(); } }", "pass"),
    ("passed to a function that only reads it",
     "public class W { static int F() { Engine e = new Engine(); return Util.Use(e); } }", "pass"),
    ("alias in a second local",
     "public class W { static int F() { Engine e = new Engine(); Engine g = e; g.Start(); return e.Rpm(); } }", "pass"),
    ("temporary as an argument",
     "public class W { static int F() { return Util.Use(new Engine()); } }", "pass"),
    ("call on a temporary",
     "public class W { static int F() { return new Engine().Rpm(); } }", "pass"),
    ("object created inside a loop body",
     "public class W { static int F() { int s = 0; for (int i = 0; i < 3; i++) { Engine e = new Engine(); e.Start(); s += e.Rpm(); } return s; } }", "pass"),
    ("object created inside an if",
     "public class W { static int F(bool c) { int s = 0; if (c) { Engine e = new Engine(); s = e.Rpm(); } return s; } }", "pass"),
    ("local reassigned to a second object",
     "public class W { static int F() { Engine e = new Engine(); e.Start(); e = new Engine(); return e.Rpm(); } }", "pass"),
    ("virtual call on a local object",
     "public class W { static int F() { Shape s = new Circle(); return s.Area(); } }", "pass"),
    ("factory result used and dropped",
     "public class W { static int F() { Engine e = Util.Make(); return e.Rpm(); } }", "pass"),
    ("factory result inside an if",
     "public class W { static int F(bool c) { int s = 0; if (c) { Engine e = Util.Make(); s = e.Rpm(); } return s; } }", "pass"),
    ("composition: field built in the constructor",
     "public class Car { readonly Engine e; public Car() { e = new Engine(); } public int Go() { e.Start(); return e.Rpm(); } }\n"
     "public class W { static int F() { Car c = new Car(); return c.Go(); } }", "pass"),
    ("composition: field initializer",
     "public class Car { readonly Engine e = new Engine(); public int Go() { e.Start(); return e.Rpm(); } }\n"
     "public class W { static int F() { Car c = new Car(); return c.Go(); } }", "pass"),
    ("composition with the [Owned] pin",
     "public class Car { [Owned] Engine e; public Car() { e = new Engine(); } public int Go() { e.Start(); return e.Rpm(); } }\n"
     "public static class Cars { public static Car Make() { return new Car(); } }\n"
     "public class W { static int F() { Car c = Cars.Make(); return c.Go(); } }", "pass"),
    ("static singleton",
     "public class W { static readonly Bus bus = new Bus(); static int F() { bus.Send(1); return bus.n; } }", "pass"),
    ("collaborator injected through the constructor",
     "public class Driver { Bus bus; public Driver(Bus b) { bus = b; } public void Tx() { bus.Send(1); } }\n"
     "public class W { static int F() { Bus b = new Bus(); Driver d = new Driver(b); d.Tx(); return b.n; } }", "pass"),
    ("getter exposing a member object",
     "public class Car { [Owned] Engine e; public Car() { e = new Engine(); } public Engine Engine => e; }\n"
     "public static class Cars { public static Car Make() { return new Car(); } }\n"
     "public class W { static int F() { Car c = Cars.Make(); return c.Engine.Rpm(); } }", "pass"),
    ("method passing `this` to a helper",
     "public class Sender { public int Go() { return Peek(this); } static int Peek(Sender s) { return 1; } }\n"
     "public class W { static int F() { Sender s = new Sender(); return s.Go(); } }", "pass"),
    ("object alive across an await",
     "public class W { static async Task<int> F() { Engine e = new Engine(); e.Start(); await Async.DelayTicks(1); return e.Rpm(); } }", "pass"),
    ("conditional choice between two new objects",
     "public class W { static int F(bool c) { Shape s = c ? new Circle() : new Shape(); return s.Area(); } }", "pass"),
    ("inferred spelling of a local (`var`)",
     "public class W { static int F() { var e = new Engine(); e.Start(); return e.Rpm(); } }", "pass"),
    ("a local object stored into a static for later",
     "public class W { static Engine kept; static void F() { Engine e = new Engine(); kept = e; } }", "REJECT"),
]

met = 0
for name, src, expected in IDIOMS:
    d = tempfile.mkdtemp()
    with open(os.path.join(d, "W.cs"), "w") as f:
        f.write(PRELUDE + src + "\n")
    r = subprocess.run(["dotnet", BINS[0], "transpile", d, "-d", os.path.join(d, "out"), "-q",
                        "--async-include", "minuteos/async.h", "--async-abi-include", "minuteos/abi.h"],
                       capture_output=True, text=True)
    passed = r.returncode == 0
    ok = passed == (expected == "pass")
    met += ok
    verdict = ("pass" if passed else "fail") + ("" if ok else "   <-- expected " + expected)
    print(f"{verdict:8s} {name}")
    if not passed:
        m = re.search(r"TranspileCommand: (.*)", r.stdout + r.stderr, re.S)
        msg = re.sub(r"W\.cs: \(\d+,\d+\)-\(\d+,\d+\)", "<loc>", (m.group(1) if m else r.stderr).replace("\n", " "))
        print(f"         {msg[:200]}")
print(f"\n{met} of {len(IDIOMS)} behave as static ownership should")
sys.exit(0 if met == len(IDIOMS) else 1)
