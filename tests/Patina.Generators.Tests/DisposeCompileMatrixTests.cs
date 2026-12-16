namespace Patina.Generators.Tests;

/// <summary>
/// Inputs the generated Dispose must compile for (#31): each case runs the generators and requires the result to compile
/// with no warnings or errors.
/// </summary>
public class DisposeCompileMatrixTests
{
    private const string Usings = """
        using System;
        using System.IO;
        using System.Threading.Tasks;
        using Patina;

        """;

    public static TheoryData<string, string> Cases => new()
    {
        {
            "keyword-named field",
            """
            public sealed partial class K1 : IDisposable
            {
                [Owns] private Stream? @class = null;
                [Owns] private Stream? @event = null;
            }
            """
        },
        {
            "struct fields '_a' and 'a'",
            """
            public partial struct D1 : IDisposable
            {
                [Owns] private Stream? _a;
                [Owns] private Stream? a;

                public D1(Stream first, Stream second) { _a = first; a = second; }
            }
            """
        },
        {
            "partial Dispose with no access modifier",
            """
            public sealed partial class P1
            {
                [Owns] private Stream? _s = null;

                partial void Dispose();

                public void Close() => Dispose();
            }
            """
        },
        {
            "unsealed, async-only, with native memory",
            """
            public partial class B1 : IAsyncDisposable
            {
                [Owns] private nint _p = 0;
            }
            """
        },
        {
            "base with a public virtual Dispose(bool)",
            """
            public class PublicBase : IDisposable
            {
                public void Dispose() { Dispose(true); GC.SuppressFinalize(this); }
                public virtual void Dispose(bool disposing) { }
            }

            public partial class PublicDerived : PublicBase
            {
                [Owns] private Stream? _s = null;
            }
            """
        },
        {
            "base with a protected internal virtual Dispose(bool)",
            """
            public class InternalBase : IDisposable
            {
                public void Dispose() { Dispose(true); GC.SuppressFinalize(this); }
                protected internal virtual void Dispose(bool disposing) { }
            }

            public partial class InternalDerived : InternalBase
            {
                [Owns] private Stream? _s = null;
            }
            """
        },
        {
            "[property: Owns] on a positional record parameter",
            """
            public sealed partial record N1([property: Owns] Stream S) : IDisposable;
            """
        },
        {
            "types whose names differ only in case",
            """
            namespace Cased
            {
                public sealed partial class Foo : IDisposable { [Owns] private Stream? _s = null; }
                public sealed partial class foo : IDisposable { [Owns] private Stream? _s = null; }
            }
            """
        },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Generated_Dispose_Compiles(string name, string source)
    {
        Assert.NotNull(name);
        GeneratorHarness.GenerateAndCompile(Usings + source);
    }
}
