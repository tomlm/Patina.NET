using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Patina.Runtime.Native;
using Patina;

namespace Patina.Runtime.Native.Tests;

/// <summary>
/// The allocators, managed (Patina.Runtime) and native (Patina.Runtime.Native), are ordinary Patina [Owned] types, so
/// Patina's existing rules check them with no special cases. These tests compile code that uses them and run the real
/// Patina analyzer over it.
/// </summary>
public class OwnershipRulesTests
{
    private static readonly Lazy<ImmutableArray<DiagnosticAnalyzer>> s_analyzers = new(LoadPatina);

    [Fact]
    public async Task Correct_Managed_Use_Is_Quiet()
    {
        var diagnostics = await AnalyzeAsync("""
            static int Sum(ReadOnlySpan<int> values)
            {
                var sum = 0;
                foreach (var v in values) sum += v;
                return sum;
            }

            static int Scoped()
            {
                var pool = ArrayPool<int>.Shared.WithLimit(4);
                using var lease = pool.New(16);
                lease.Span.Fill(2);
                return Sum(lease.Span);
            }

            static int Try(ArrayPool<int> pool)
            {
                if (!pool.TryNew(16, out var lease))
                    return 0;

                using (lease)
                    return lease.Memory.Length;
            }

            static void HandOff(ArrayPool<int> pool) => Keep(pool.New(16));
            static void Keep([Owns] RentedArray<int> lease) => lease.Dispose();

            // The shared pool lives forever: an array from it may go anywhere.
            static RentedArray<int> FromShared() => ArrayPool<int>.Shared.New(16);

            static int FromArena()
            {
                using var arena = new Arena();
                var values = arena.NewArray<int>(8);
                values.Fill(1);
                return Sum(values);
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Correct_Native_Use_Is_Quiet()
    {
        var diagnostics = await AnalyzeAsync("""
            static int Sum(ReadOnlySpan<int> values)
            {
                var sum = 0;
                foreach (var v in values) sum += v;
                return sum;
            }

            static int Scoped()
            {
                using var pool = new NativeArrayPool<int>(capacity: 4, slotLength: 16);
                using var lease = pool.New();
                lease.Span.Fill(2);
                return Sum(lease.Span);
            }

            static int Try(NativeArrayPool<int> pool)
            {
                if (!pool.TryNew(out var lease))
                    return 0;

                using (lease)
                    return lease.Length;
            }

            static void HandOff(NativeArrayPool<int> pool) => Keep(pool.New());
            static void Keep([Owns] NativeArray<int> lease) => lease.Dispose();

            static int FromArena()
            {
                using var arena = new NativeArena();
                var values = arena.NewArray<int>(8);
                values.Fill(1);
                return Sum(values);
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Allocating_Through_IAllocator_Is_Quiet()
    {
        var diagnostics = await AnalyzeAsync("""
            static unsafe long Churn<TAlloc>(ref TAlloc allocator) where TAlloc : INativeAllocator
            {
                long* value = NativeAllocator.New<long, TAlloc>(ref allocator);
                *value = 5;
                var result = *value;
                NativeAllocator.Free(ref allocator, value);
                return result;
            }

            static long All()
            {
                var heap = new NativeHeap();
                var arena = new NativeArena();
                var pool = new NativeArrayPool<long>(capacity: 2);
                try
                {
                    return Churn(ref heap) + Churn(ref arena) + Churn(ref pool);
                }
                finally
                {
                    pool.Dispose();
                    arena.Dispose();
                }
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("PAT001", """
        static void Leak(ArrayPool<int> pool)
        {
            var lease = pool.New(4);
            lease.Span.Fill(1);
        }
        """)]
    [InlineData("PAT008", """
        static int Discarded(ArrayPool<int> pool) => pool.New(4).Length;
        """)]
    [InlineData("PAT002", """
        static void UseAfterReturn(ArrayPool<int> pool)
        {
            var lease = pool.New(4);
            lease.Dispose();
            lease.Span.Fill(1);
        }
        """)]
    [InlineData("PAT004", """
        static void ReturnedTwice(ArrayPool<int> pool)
        {
            var lease = pool.New(4);
            lease.Dispose();
            lease.Dispose();
        }
        """)]
    [InlineData("PAT010", """
        static void Copied(ArrayPool<int> pool)
        {
            using var lease = pool.New(4);
            var copy = lease;
        }
        """)]
    [InlineData("PAT001", """
        static void ArenaLeak()
        {
            var arena = new Arena();
            arena.New<long>() = 1;
        }
        """)]
    // An array outlives the local pool it came from: pool.New(n) is [return: AllocatedFrom(nameof(pool))].
    [InlineData("PAT025", """
        static RentedArray<int> Escapes()
        {
            var pool = ArrayPool<int>.Shared.WithLimit(4);
            return pool.New(4);
        }
        """)]
    [InlineData("PAT025", """
        static RentedArray<int> s_kept;

        static void Stored()
        {
            var pool = ArrayPool<int>.Create(maxArrayLength: 64, maxArraysPerBucket: 4);
            var lease = pool.New(4);
            s_kept = lease;
        }
        """)]
    // Returned to another pool than the one it came from.
    [InlineData("PAT011", """
        static void WrongPool()
        {
            var pool = ArrayPool<byte>.Shared.WithLimit(4);
            var array = pool.Rent(16);
            ArrayPool<byte>.Shared.Return(array);
        }
        """)]
    // Arena memory used after Reset(): Arena.Reset() is [InvalidatesBorrows].
    [InlineData("PAT002", """
        static void AfterReset()
        {
            using var arena = new Arena();
            var values = arena.NewArray<int>(8);
            arena.Reset();
            values[0] = 1;
        }
        """)]
    // An arena allocation is a view into the arena (PAT021's model), so it can't escape past the arena either.
    [InlineData("PAT021", """
        static Span<int> Escapes()
        {
            using var arena = new Arena();
            return arena.NewArray<int>(4);
        }
        """)]
    public async Task Managed_Misuse_Is_Reported(string id, string members)
    {
        var diagnostics = await AnalyzeAsync(members);
        Assert.True(
            diagnostics.Any(d => d.Id == id),
            $"Expected {id}, got: {string.Join("; ", diagnostics.Select(d => d.ToString()))}");
    }

    [Theory]
    [InlineData("PAT001", """
        static void Leak(NativeArrayPool<int> pool)
        {
            var lease = pool.New();
            lease.Span.Fill(1);
        }
        """)]
    [InlineData("PAT008", """
        static int Discarded(NativeArrayPool<int> pool) => pool.New().Length;
        """)]
    [InlineData("PAT002", """
        static void UseAfterReturn(NativeArrayPool<int> pool)
        {
            var lease = pool.New();
            lease.Dispose();
            lease.Span.Fill(1);
        }
        """)]
    [InlineData("PAT004", """
        static void ReturnedTwice(NativeArrayPool<int> pool)
        {
            var lease = pool.New();
            lease.Dispose();
            lease.Dispose();
        }
        """)]
    [InlineData("PAT010", """
        static void Copied(NativeArrayPool<int> pool)
        {
            using var lease = pool.New();
            var copy = lease;
        }
        """)]
    [InlineData("PAT001", """
        static void PoolLeak()
        {
            var pool = new NativeArrayPool<int>(4);
            pool.New().Dispose();
        }
        """)]
    [InlineData("PAT001", """
        static void ArenaLeak()
        {
            var arena = new NativeArena();
            arena.New<long>() = 1;
        }
        """)]
    // A lease outlives its pool: NativeArrayPool<T>.New() is [return: AllocatedFrom].
    [InlineData("PAT025", """
        static void PoolFirst()
        {
            var pool = new NativeArrayPool<int>(4);
            var lease = pool.New();
            pool.Dispose();
            lease.Dispose();
        }
        """)]
    [InlineData("PAT025", """
        static NativeArray<int> Escapes()
        {
            using var pool = new NativeArrayPool<int>(4);
            return pool.New();
        }
        """)]
    // Arena memory used after Reset(): Arena.Reset() is [InvalidatesBorrows].
    [InlineData("PAT002", """
        static void AfterReset()
        {
            using var arena = new NativeArena();
            var values = arena.NewArray<int>(8);
            arena.Reset();
            values[0] = 1;
        }
        """)]
    // An arena allocation is a view into the arena (PAT021's model), so it can't escape past the arena either.
    [InlineData("PAT021", """
        static Span<int> Escapes()
        {
            using var arena = new NativeArena();
            return arena.NewArray<int>(4);
        }
        """)]
    // A span from NativeArray<T>.AsSpan or a range is a view of the array: it dies when the slot goes back.
    [InlineData("PAT002", """
        static void ViewAfterReturn(NativeArrayPool<int> pool)
        {
            var lease = pool.New();
            var tail = lease.AsSpan(1);
            lease.Dispose();
            tail[0] = 1;
        }
        """)]
    [InlineData("PAT021", """
        static Span<int> RangeEscapes(NativeArrayPool<int> pool)
        {
            using var lease = pool.New();
            return lease[1..];
        }
        """)]
    public async Task Native_Misuse_Is_Reported(string id, string members)
    {
        var diagnostics = await AnalyzeAsync(members);
        Assert.True(
            diagnostics.Any(d => d.Id == id),
            $"Expected {id}, got: {string.Join("; ", diagnostics.Select(d => d.ToString()))}");
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string members)
    {
        var source = $$"""
            using System;
            using System.Buffers;
            using Patina.Runtime;
            using Patina.Runtime.Native;
            using Patina;

            static partial class C
            {
            {{members}}
            }
            """;

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "netstandard.dll")
            .Append(typeof(RentedArray<>).Assembly.Location)
            .Append(typeof(NativeArrayPool<>).Assembly.Location)
            .Append(typeof(OwnedAttribute).Assembly.Location)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var compilation = CSharpCompilation.Create(
            "OwnershipRulesTest",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true));

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, "Test code does not compile: " + string.Join("; ", errors));

        return await compilation.WithAnalyzers(s_analyzers.Value).GetAnalyzerDiagnosticsAsync();
    }

    private static ImmutableArray<DiagnosticAnalyzer> LoadPatina()
    {
        var assembly = typeof(Patina.Analyzers.OwnershipAnalyzer).Assembly;
        return [.. assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(DiagnosticAnalyzer).IsAssignableFrom(t))
            .Select(t => (DiagnosticAnalyzer)Activator.CreateInstance(t)!)];
    }
}
