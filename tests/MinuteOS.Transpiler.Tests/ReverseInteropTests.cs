using MinuteOS.Transpiler;
using MinuteOS.Transpiler.ReferenceGen;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MinuteOS.Transpiler.Tests;

// The reverse-interop loop: C++ headers -> generated C# reference assembly ->
// referenced by the forward transpiler, which emits native-interop calls.
public class ReverseInteropTests
{
    [Fact]
    public void RoundTrip_NativeAsync_HeaderToRefToNativeAwait()
    {
        var dir = Path.Combine(Path.GetTempPath(), "revi_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "radio.h"), """
            #pragma once
            struct AsyncFrame;
            typedef unsigned async_res_t;
            namespace hw {
            [ByVal] class Radio {
            public:
                async_res_t ReadReg(AsyncFrame** __pCallee, int reg);   // minuteOS async
                async_res_t WaitReady(AsyncFrame& __pCallee, int mask); // minuteOS async_once
                int SyncValue() const;
            };
            }
            """);

        // 1. Parse the header and generate the C# reference source. (Needs libclang;
        // skip where the native library isn't available, e.g. a trimmed test host.)
        CppAst.CppCompilation compilation;
        try
        {
            compilation = new CppHeaderParser(NullLogger.Instance).Parse(new[] { dir }, new[] { dir }, Array.Empty<string>());
        }
        catch (DllNotFoundException)
        {
            return;   // libclang unavailable (trimmed test host) - runs fully in CI
        }
        var sources = new CSharpRefGenerator(NullLogger.Instance, null, new CSharpTypeMapper(TypeMap.CreateDefault())).Generate(compilation);
        var refSource = string.Join("\n", sources.Select(s => s.Content));

        // Reverse: a namespaced class is emitted, the async method becomes a Task<>,
        // and an async_once (AsyncFrame&) carries the ABI marker.
        Assert.Contains("namespace hw", refSource);
        Assert.Contains("class Radio", refSource);
        Assert.Contains("Task<int> ReadReg(int reg)", refSource);
        Assert.Contains("[MinuteOS.Attributes.AsyncOnce]", refSource);
        Assert.Contains("Task<int> WaitReady(int mask)", refSource);
        Assert.Contains("int SyncValue()", refSource);

        // 2. Compile the reference source to an assembly.
        var dll = Path.Combine(dir, "Ref.dll");
        Assert.True(new ReferenceAssemblyCompiler(NullLogger.Instance).Compile(sources, dll, "Ref"));

        // 3. Forward-transpile C# that awaits the native async through the reference.
        var options = new TranspilerOptions();
        options.ReferencePaths.Add(dll);
        var result = new TranspilerDriver(options).Transpile("""
            using System.Threading.Tasks;
            namespace app;
            [ByVal] public class Driver
            {
                private hw.Radio radio;
                public async Task<int> Use()
                {
                    int v = await radio.ReadReg(5);
                    int w = await radio.WaitReady(0xFF);
                    return v + w;
                }
            }
            """, "Driver.cs");

        var cpp = result.OutputFiles.First(f => f.RelativePath.EndsWith(".cpp")).Content;
        // Forward: the full async child is called with the callee slot re-added;
        // the async_once child is called with our frame and never re-called.
        Assert.Contains("radio.ReadReg(&f.__async.callee, 5)", cpp);
        Assert.Contains("radio.WaitReady(f.__async, 0xFF)", cpp);
        Assert.Contains("f.w = f.__async.waitResult.u.value;", cpp);
        Assert.Contains("_drSuspend(&f.__async, __r.p)", cpp);
    }
}
