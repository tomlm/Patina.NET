using System.Linq;

namespace Patina.Generators.Tests;

/// <summary>
/// [NativeObject] inputs the generated handle must compile for (#34): each case runs the generators and requires the
/// result to compile with no warnings or errors.
/// </summary>
public class NativeObjectCompileMatrixTests
{
    private const string Usings = """
        using System;
        using Patina;
        using Patina.Runtime.Native;

        """;

    public static TheoryData<string, string> Cases => new()
    {
        {
            "record struct",
            """
            [NativeObject]
            public partial record struct F1(int X);
            """
        },
        {
            "fixed-size buffer",
            """
            [NativeObject]
            public unsafe partial struct B1
            {
                public fixed byte Buf[16];
                public int Count;
            }
            """
        },
        {
            "handle of a native object in another namespace",
            """
            namespace A
            {
                [NativeObject]
                public partial struct H1 { public int V; }
            }

            namespace B
            {
                using A;

                [NativeObject]
                public partial struct H2
                {
                    public H1Ref Other;
                    public H2(H1Ref other) { Other = other; }
                }
            }
            """
        },
        {
            "explicit [ArenaObject]",
            """
            [NativeObject]
            [ArenaObject]
            public partial struct E1 { public int V; }
            """
        },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Generated_Handle_Compiles(string name, string source)
    {
        Assert.NotNull(name);
        GeneratorHarness.GenerateAndCompile(Usings + source);
    }

    [Fact]
    public void Generated_Source_Uses_LF_Line_Endings_On_Every_OS()
    {
        var driver = GeneratorHarness.GenerateAndCompile(Usings + """
            [NativeObject]
            public partial struct P1 { public int V; public P1(int v) { V = v; } }
            """);

        var native = driver.GetRunResult().GeneratedTrees.Single(t => t.FilePath.Contains("NativeObject"));
        Assert.DoesNotContain('\r', native.ToString());
    }

    [Fact]
    public void A_Fixed_Buffer_Is_Reached_As_A_Span_Of_Its_Length()
        => Assert.Equal("16,7", GeneratorHarness.Execute(Usings + """
            [NativeObject]
            public unsafe partial struct B1
            {
                public fixed byte Buf[16];
                public int Count;
                public B1(int count) { Count = count; }
            }

            public static class Program
            {
                public static string Run()
                {
                    using var arena = new NativeArena();
                    var b = arena.New<B1>(1);
                    b.Buf[3] = 7;
                    return b.Buf.Length + "," + b.Buf[3];
                }
            }
            """));
}
