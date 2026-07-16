using MinuteOS.Transpiler;

namespace MinuteOS.Transpiler.Tests;

public class CodeWriterTests
{
    private static string N(string s) => s.Replace("\r\n", "\n");

    [Fact]
    public void Line_IndentsWithFourSpaces_PerLevel()
    {
        var w = new CodeWriter();
        using (w.Block("void f()"))
        {
            w.Line("a();");
            using (w.Block("if (x)"))
                w.Line("b();");
        }
        Assert.Equal(N("""
            void f()
            {
                a();
                if (x)
                {
                    b();
                }
            }

            """), N(w.ToString()));
    }

    [Fact]
    public void Block_ClosesWithGivenCloser()
    {
        var w = new CodeWriter();
        using (w.Block("int t[] =", close: "};"))
            w.Line("1,");
        Assert.Equal(N("int t[] =\n{\n    1,\n};\n"), N(w.ToString()));
    }

    [Fact]
    public void Blank_IsNeverIndented()
    {
        var w = new CodeWriter();
        using (w.Block("x"))
        {
            w.Line("a;");
            w.Blank();
            w.Line("b;");
        }
        Assert.Equal(N("x\n{\n    a;\n\n    b;\n}\n"), N(w.ToString()));
    }

    [Fact]
    public void Line_Empty_IsIndented_LikeBaseWriteLine()
    {
        // Line indents even an empty string, matching the base generator's WriteLine,
        // so a migrated generator stays byte-identical; Blank() is the unindented form.
        var w = new CodeWriter();
        using (w.Block("x"))
        {
            w.Line("a;");
            w.Line("");
        }
        Assert.Equal(N("x\n{\n    a;\n    \n}\n"), N(w.ToString()));
    }
}
