using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class TypeMapTests
{
    private readonly TypeMap _map = TypeMap.CreateDefault();

    [Theory]
    [InlineData("bool", "bool")]
    [InlineData("byte", "uint8_t")]
    [InlineData("int", "int")]
    [InlineData("long", "int64_t")]
    [InlineData("string", "ReadOnlySpan<char>")]
    [InlineData("uint", "unsigned")]
    public void PrimitiveMapping_CsToCpp(string csType, string expectedCpp)
    {
        Assert.Equal(expectedCpp, _map.MapPrimitiveToCpp(csType));
    }

    [Fact]
    public void GenericMapping_SpanToCpp()
    {
        // The ported pair carries the .NET names verbatim - the BCL spelling maps
        // onto the same C++ name.
        var mapping = _map.FindGenericCsToCpp("Span");
        Assert.NotNull(mapping);
        Assert.Equal("Span<T>", mapping.Cpp);
    }

    [Fact]
    public void GenericMapping_ReadOnlySpanToCpp()
    {
        var mapping = _map.FindGenericCsToCpp("ReadOnlySpan");
        Assert.NotNull(mapping);
        Assert.Equal("ReadOnlySpan<T>", mapping.Cpp);
    }

    [Fact]
    public void GenericMapping_ListToCpp()
    {
        var mapping = _map.FindGenericCsToCpp("List");
        Assert.NotNull(mapping);
        Assert.Equal("LinkedList<T>", mapping.Cpp);
    }

    [Fact]
    public void NamedMapping_TaskToCpp()
    {
        var mapping = _map.FindNamedCsToCpp("Task");
        Assert.NotNull(mapping);
        Assert.Equal("async_res_t", mapping.Cpp);
    }

    [Fact]
    public void NamedMapping_TimeSpanToCpp()
    {
        var mapping = _map.FindNamedCsToCpp("TimeSpan");
        Assert.NotNull(mapping);
        Assert.Equal("mono_t", mapping.Cpp);
    }

    [Fact]
    public void ReverseMapping_ReadOnlySpanToCs()
    {
        // The read-only ReadOnlySpan<T> reverses to the same .NET name.
        var mapping = _map.FindGenericCppToCs("ReadOnlySpan");
        Assert.NotNull(mapping);
        Assert.Equal("ReadOnlySpan<T>", mapping.CSharp);
    }

    [Fact]
    public void ReverseMapping_LinkedListToCs()
    {
        var mapping = _map.FindGenericCppToCs("LinkedList");
        Assert.NotNull(mapping);
        Assert.Equal("List<T>", mapping.CSharp);
    }

    [Fact]
    public void ReverseMapping_MonoTToCs()
    {
        var mapping = _map.FindNamedCppToCs("mono_t");
        Assert.NotNull(mapping);
        Assert.Equal("long", mapping.CSharp);
    }

    [Fact]
    public void IncludeMapping()
    {
        Assert.Equal("base/Span.h", _map.GetInclude("Span"));
        Assert.Equal("base/Span.h", _map.GetInclude("ReadOnlySpan"));
        Assert.Equal("base/Delegate.h", _map.GetInclude("Delegate"));
        Assert.Equal("collections/LinkedList.h", _map.GetInclude("LinkedList"));
        Assert.Equal("kernel/async.h", _map.GetInclude("async_res_t"));
        Assert.Null(_map.GetInclude("UnknownType"));
    }

    [Fact]
    public void MergeFrom_OverridesPrimitives()
    {
        var custom = new TypeMap
        {
            Primitives = new() { ["string"] = "MyString" },
        };

        var merged = TypeMap.CreateDefault();
        merged.MergeFrom(custom);

        Assert.Equal("MyString", merged.MapPrimitiveToCpp("string"));
        Assert.Equal("int", merged.MapPrimitiveToCpp("int")); // unchanged
    }

    [Fact]
    public void MergeFrom_AddsNewTypes()
    {
        var custom = new TypeMap
        {
            Types = new() { new() { CSharp = "MyClass", Cpp = "my_class_t" } },
            Includes = new() { ["my_class_t"] = "app/my_class.h" },
        };

        var merged = TypeMap.CreateDefault();
        merged.MergeFrom(custom);

        var mapping = merged.FindNamedCsToCpp("MyClass");
        Assert.NotNull(mapping);
        Assert.Equal("my_class_t", mapping.Cpp);
        Assert.Equal("app/my_class.h", merged.GetInclude("my_class_t"));
    }

    [Fact]
    public void SaveAndLoad_RoundTrip()
    {
        var path = Path.GetTempFileName();
        try
        {
            var original = TypeMap.CreateDefault();
            original.SaveToFile(path);
            var loaded = TypeMap.LoadFromFile(path);

            Assert.Equal(original.Primitives.Count, loaded.Primitives.Count);
            Assert.Equal(original.Generics.Count, loaded.Generics.Count);
            Assert.Equal(original.Types.Count, loaded.Types.Count);
            Assert.Equal(original.Includes.Count, loaded.Includes.Count);
            Assert.Equal("uint8_t", loaded.MapPrimitiveToCpp("byte"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
