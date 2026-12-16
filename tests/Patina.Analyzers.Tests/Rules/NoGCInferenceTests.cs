using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// <c>[NoGC]</c> code calls unmarked code in its own compilation when that code's body is allocation-free, through any
/// chain of calls, recursion included. Another assembly's code needs <c>[NoGC]</c> (or a manifest entry).
/// </summary>
public class NoGCInferenceTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using Patina;

        """;

    [Fact]
    public Task An_Allocation_Free_Call_Chain_Is_Quiet() => VerifyAnalyzerAsync(Usings + """
        public struct Point
        {
            public int X { get; set; }
            public Point(int x) { X = x; }
            public readonly int Twice => X * 2;
            public override readonly int GetHashCode() => X;
        }

        public sealed class Counter
        {
            private int _count;
            public int Count => _count;
            public void Add(int n) => _count += Step(n);
            private static int Step(int n) => n > 0 ? n : 0;
        }

        public static class C
        {
            public static int Sum(int a, int b) => Add(a, b);
            static int Add(int a, int b) => a + b;

            [NoGC]
            public static int Run(int n, Counter counter)
            {
                var p = new Point(n);
                p.X = Sum(p.X, 1);
                counter.Add(n);
                int Local(int v) => v + 1;
                return p.Twice + p.GetHashCode() + counter.Count + Local(n);
            }
        }
        """);

    [Fact]
    public Task An_Allocation_Anywhere_Down_The_Chain_Is_Reported_At_The_Call() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            static int Outer(int n) => Middle(n);
            static int Middle(int n) => Inner(n);
            static int Inner(int n) => new int[n].Length;

            [NoGC]
            public static int Run(int n) => {|#0:Outer(n)|};
        }
        """,
        new DiagnosticResult("PAT051", DiagnosticSeverity.Error).WithLocation(0).WithArguments(
            "C.Run",
            "'C.Outer' allocates: 'C.Middle' allocates: 'C.Inner' allocates: 'new int[n]' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New"));

    [Fact]
    public Task Recursion_And_Mutual_Recursion_Settle() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            static int Factorial(int n) => n <= 1 ? 1 : n * Factorial(n - 1);

            static bool IsEven(int n) => n == 0 || IsOdd(n - 1);
            static bool IsOdd(int n) => n != 0 && IsEven(n - 1);

            static int Ping(int n) => n <= 0 ? new int[1].Length : Pong(n - 1);
            static int Pong(int n) => Ping(n - 1);

            [NoGC]
            public static int Run(int n)
                => Factorial(n) + (IsEven(n) ? 1 : 0) + {|#0:Pong(n)|};
        }
        """,
        new DiagnosticResult("PAT051", DiagnosticSeverity.Error).WithLocation(0).WithArguments(
            "C.Run",
            "'C.Pong' allocates: 'C.Ping' allocates: 'new int[1]' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New"));

    [Fact]
    public Task Code_That_Calls_Something_Unknown_Is_Unknown_Too() => VerifyAnalyzerAsync(Usings + """
        public abstract class Shape { public abstract int Area(); }

        public static class C
        {
            static int Measure(Shape shape) => shape.Area();

            static async System.Threading.Tasks.Task<int> LaterAsync() { await System.Threading.Tasks.Task.Yield(); return 1; }

            [NoGC]
            public static int Run(Shape shape)
            {
                var task = {|#1:LaterAsync()|};
                return {|#0:Measure(shape)|};
            }
        }
        """,
        new DiagnosticResult("PAT052", DiagnosticSeverity.Warning).WithLocation(0).WithArguments(
            "C.Run", "is [NoGC]", "C.Measure", ": 'C.Measure' calls 'Shape.Area', which isn't known to be allocation-free"),
        new DiagnosticResult("PAT051", DiagnosticSeverity.Error).WithLocation(1).WithArguments(
            "C.Run", "'C.LaterAsync' is an async method, which allocates"));

    [Fact]
    public Task Another_Assemblys_Public_Method_Needs_NoGC() => VerifyAnalyzerAsync(
        Usings + """
        public static class C
        {
            [NoGC]
            public static int Run(int n) => Lib.Fast(n) + {|#0:Lib.Plain(n)|};
        }
        """,
        test =>
        {
            test.TestState.AdditionalProjects["Lib"].Sources.Add(("Lib.cs", """
                using Patina;

                public static class Lib
                {
                    [NoGC] public static int Fast(int n) => n + 1;
                    public static int Plain(int n) => n + 2;
                }
                """));
            test.TestState.AdditionalProjects["Lib"].AdditionalReferences.Add(TestCompilation.AnnotationsReference);
            test.TestState.AdditionalProjectReferences.Add("Lib");
        },
        new DiagnosticResult("PAT052", DiagnosticSeverity.Warning).WithLocation(0).WithArguments("C.Run", "is [NoGC]", "Lib.Plain", string.Empty));
}
