using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// <c>nogc=true</c> in a manifest: the built-in one covers spans, formatting, Utf8, math, pools and Patina's allocators;
/// a project adds its own. Members known to allocate stay reported even under a type entry.
/// </summary>
public class NoGCManifestTests
{
    private const string Usings = """
        using System;
        using System.Buffers;
        using System.Buffers.Binary;
        using System.Text.Unicode;
        using System.Threading;
        using Patina;
        using Patina.Runtime;

        """;

    [Fact]
    public Task The_BuiltIn_Manifest_Covers_The_Span_Based_BCL_And_Patinas_Allocators() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            private static int s_count;

            [NoGC]
            public static int Run(ReadOnlySpan<byte> input, Span<char> output, string name, int n, ref Arena arena)
            {
                var written = 0;
                if (n.TryFormat(output, out var chars))
                {
                    written += chars;
                }

                output.TryWrite($"n={n} name={name}", out var formatted);
                Utf8.FromUtf16(name.AsSpan(), stackalloc byte[64], out _, out var bytes);
                var value = BinaryPrimitives.ReadInt32LittleEndian(input);
                var index = input.IndexOf((byte)'\n');
                Interlocked.Increment(ref s_count);

                var rented = ArrayPool<byte>.Shared.Rent(16);
                ArrayPool<byte>.Shared.Return(rented);

                using var buffer = ArrayPool<int>.Shared.New(n);
                buffer.Span.Fill(1);
                var values = arena.NewArray<int>(4);

                return written + formatted + bytes + value + index + name.Length + name[0] + Math.Max(n, 1) + buffer.Length + values.Length;
            }
        }
        """);

    [Fact]
    public Task Members_Known_To_Allocate_Stay_Reported_Under_A_Type_Entry() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            [NoGC]
            public static int Run(ReadOnlySpan<int> span)
            {
                var copy = {|#0:span.ToArray()|};
                var limited = {|#1:ArrayPool<byte>.Shared.WithLimit(2)|};
                return copy.Length;
            }
        }
        """,
        new DiagnosticResult("PAT051", DiagnosticSeverity.Error).WithLocation(0)
            .WithArguments("C.Run", "'ReadOnlySpan<T>.ToArray' allocates a new collection"),
        new DiagnosticResult("PAT051", DiagnosticSeverity.Error).WithLocation(1)
            .WithArguments("C.Run", "'ArrayPoolExtensions.WithLimit' allocates"));

    [Fact]
    public Task A_Project_Manifest_Vouches_For_Library_Members() => VerifyAnalyzerAsync(
        Usings + """
        public static class C
        {
            [NoGC]
            public static int Run(int n) => Lib.Plain(n) + Fast.One(n) + Fast.Two(n) + {|#0:Fast.Slow(n)|} + new Probe().Value;
        }
        """,
        test =>
        {
            test.TestState.AdditionalProjects["Lib"].Sources.Add(("Lib.cs", """
                public static class Lib { public static int Plain(int n) => n; }
                public static class Fast
                {
                    public static int One(int n) => n;
                    public static int Two(int n) => n;
                    public static int Slow(int n) => n;
                }
                public struct Probe { public int Value { get; set; } }
                """));
            test.TestState.AdditionalProjectReferences.Add("Lib");
            test.TestState.AdditionalFiles.Add(("/0/app.patina.txt", """
                M:Lib.Plain nogc=true
                T:Fast nogc=true
                M:Fast.Slow nogc=false
                P:Probe.Value nogc=true
                """));
        },
        new DiagnosticResult("PAT052", DiagnosticSeverity.Warning).WithLocation(0).WithArguments("C.Run", "is [NoGC]", "Fast.Slow", string.Empty));

    [Fact]
    public Task An_Invalid_NoGC_Line_Is_PAT900() => VerifyAnalyzerAsync(
        "public static class C { }",
        test => test.TestState.AdditionalFiles.Add(("/0/app.patina.txt", "M:C.Run {|#0:nogc=maybe|}")),
        new DiagnosticResult("PAT900", DiagnosticSeverity.Warning).WithLocation(0).WithArguments("Unknown value 'maybe' for 'nogc'; expected 'true' or 'false'"));
}
