using System.Linq;
using System.Threading.Tasks;

namespace Patina.Generators.Tests;

/// <summary>PAT013-PAT016, reported by the analyzer over code the generator has already run on.</summary>
public class DiagnosticTests
{
    private const string Usings = """
        using System;
        using System.Buffers;
        using System.IO;
        using System.Threading.Tasks;
        using Patina;

        """;

    private static async Task<string[]> IdsAsync(string source, bool allowUnsafe = true)
        => (await GeneratorHarness.AnalyzeAsync(Usings + source, allowUnsafe))
            .Select(d => d.Id)
            .Where(id => id is "PAT006" or "PAT013" or "PAT014" or "PAT015" or "PAT016")
            .ToArray();

    [Fact]
    public async Task PAT013_Async_Field_With_Only_Dispose()
        => Assert.Equal(new[] { "PAT013" }, await IdsAsync("""
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly Stream _stream = Stream.Null;
                public partial void Dispose();
            }
            """));

    [Fact]
    public async Task PAT013_Not_Reported_When_DisposeAsync_Is_Generated()
        => Assert.Empty(await IdsAsync("""
            public sealed partial class Owner : IDisposable, IAsyncDisposable
            {
                [Owns] readonly Stream _stream = Stream.Null;
                public partial void Dispose();
                public partial ValueTask DisposeAsync();
            }
            """));

    [Fact]
    public async Task PAT014_No_Owned_Fields()
        => Assert.Equal(new[] { "PAT014" }, await IdsAsync("""
            public sealed partial class Owner : IDisposable
            {
                readonly Stream _stream = Stream.Null;
                public partial void Dispose();
            }
            """));

    [Fact]
    public async Task PAT014_Not_Partial()
        => Assert.Equal(new[] { "PAT014" }, await IdsAsync("""
            [Owned]
            public sealed class Owner : IDisposable
            {
                [Owns] readonly Stream _stream = Stream.Null;
            }
            """));

    [Fact]
    public async Task PAT014_Base_Without_Overridable_Dispose()
        => Assert.Equal(new[] { "PAT014" }, await IdsAsync("""
            public class Base : IDisposable { public void Dispose() { } }

            [Owned]
            public sealed partial class Derived : Base, IDisposable
            {
                [Owns] readonly Stream _stream = Stream.Null;
            }
            """));

    [Fact]
    public async Task Base_Without_Overridable_Dispose_Asks_For_A_Hand_Written_One()
        => Assert.Equal(new[] { "PAT006" }, await IdsAsync("""
            public class Base : IDisposable { public void Dispose() { } }

            public sealed partial class Derived : Base
            {
                [Owns] readonly Stream _stream = Stream.Null;
            }
            """));

    [Fact]
    public async Task PAT015_Missing_Pool_And_Release()
        => Assert.Equal(new[] { "PAT015", "PAT015" }, await IdsAsync("""
            public sealed partial class Owner : IDisposable
            {
                [Owns(Pool = "_missing")] readonly byte[] _buffer = new byte[1];
                [Owns(Release = "Shutdown")] readonly object _thing = new();
                public partial void Dispose();
            }
            """));

    [Fact]
    public async Task PAT016_No_Known_Release()
        => Assert.Equal(new[] { "PAT016" }, await IdsAsync("""
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly string _name = "";
                [Owns] readonly Stream _stream = Stream.Null;
                public partial void Dispose();
                public partial ValueTask DisposeAsync();
            }
            """));

    [Fact]
    public async Task PAT016_Native_Memory_Without_Unsafe()
        => Assert.Equal(new[] { "PAT016" }, await IdsAsync("""
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly nint _handle;
                public partial void Dispose();
            }
            """, allowUnsafe: false));

    [Fact]
    public async Task Generated_Dispose_Never_Triggers_PAT006()
        => Assert.Empty(await IdsAsync("""
            public sealed partial class Declared : IDisposable, IAsyncDisposable
            {
                [Owns] readonly Stream _a = Stream.Null;
                [Owns] readonly Stream _b = Stream.Null;
                public partial void Dispose();
                public partial ValueTask DisposeAsync();
            }

            [Owned]
            public partial class Attributed : IDisposable, IAsyncDisposable
            {
                [Owns] readonly Stream _c = Stream.Null;
            }
            """));

    [Fact]
    public async Task Hand_Written_Dispose_Is_Still_Checked_By_PAT006()
        => Assert.Equal(new[] { "PAT006" }, await IdsAsync("""
            [Owned]
            public sealed partial class Manual : IDisposable
            {
                [Owns] readonly Stream _a = Stream.Null;
                public void Dispose() { }
            }
            """));
}
