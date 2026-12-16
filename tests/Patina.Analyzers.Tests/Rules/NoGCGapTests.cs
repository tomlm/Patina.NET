using System.Threading.Tasks;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>[NoGC] cases from #27: operators, Deconstruct, expression trees, base calls, records, nameof, messages.</summary>
public class NoGCGapTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Linq.Expressions;
        using Patina;

        """;

    private const string Vector = """

        public struct V
        {
            public object? Tag;
            public static V operator -(V v) => new V { Tag = new object() };
            public static V operator ++(V v) => new V { Tag = new object() };
            public static V operator +(V a, V b) => new V { Tag = new object() };
            public void Deconstruct(out int a, out int b) { Tag = new object(); a = 1; b = 2; }
        }

        """;

    // ---------------------------------------------------------------------------------------------
    // Calls the scanner didn't judge
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_User_Defined_Unary_Operator_Is_Judged() => VerifyAnalyzerAsync(Usings + Vector + """
        public static class C
        {
            [NoGC] public static V Neg(V v) => {|PAT051:-v|};
        }
        """);

    [Fact]
    public Task A_User_Defined_Increment_Is_Judged() => VerifyAnalyzerAsync(Usings + Vector + """
        public static class C
        {
            [NoGC] public static V Inc(V v) { {|PAT051:v++|}; return v; }
        }
        """);

    [Fact]
    public Task A_Deconstruct_Method_Is_Judged() => VerifyAnalyzerAsync(Usings + Vector + """
        public static class C
        {
            [NoGC] public static int Sum(V v) { {|PAT051:var (a, b) = v|}; return a + b; }
        }
        """);

    [Fact]
    public Task Deconstructing_A_Tuple_Calls_Nothing() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            [NoGC] public static int Sum((int, int) t) { var (a, b) = t; return a + b; }
        }
        """);

    [Fact]
    public Task A_Lambda_Converted_To_An_Expression_Tree_Allocates() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            [NoGC] public static object Tree() { Expression<Func<int, int>> e = {|PAT051:x => x + 1|}; return e; }
        }
        """);

    [Fact]
    public Task A_Deconstructing_Foreach_Is_Checked_Like_Any_Foreach() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            [NoGC]
            public static int Sum(IEnumerable<(int, int)> pairs)
            {
                var total = 0;
                foreach (var (a, b) in {|PAT051:pairs|})
                {
                    total += a + b;
                }

                return total;
            }
        }
        """);

    [Fact]
    public Task A_Primary_Constructors_Explicit_Base_Call_Is_Judged() => VerifyAnalyzerAsync(Usings + """
        public class B2 { public object? O; public B2(int x) { O = new object(); } public B2() { } }
        public class D2(int x) : B2(x) { }
        public class E2 : D2
        {
            [NoGC] public E2() {|PAT051:: base(1)|} { }
        }
        """);

    // ---------------------------------------------------------------------------------------------
    // Code that runs nothing, or nothing that allocates
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Positional_Record_Properties_Are_Auto_Properties() => VerifyAnalyzerAsync(Usings + """
        public readonly record struct P(int X, int Y);
        public static class C
        {
            [NoGC] public static int Sum(P p) => p.X + p.Y;
        }
        """);

    [Fact]
    public Task Nameof_Runs_Nothing() => VerifyAnalyzerAsync(Usings + """
        public sealed class Cfg { public string Name => new string('x', 3); }
        public static class C
        {
            [NoGC] public static int Length(Cfg c) => nameof(c.Name).Length;
        }
        """);

    [Fact]
    public Task A_Records_Synthesized_ToString_Still_Allocates() => VerifyAnalyzerAsync(Usings + """
        public readonly record struct P(int X, int Y);
        public static class C
        {
            [NoGC] public static int Length(P p) => {|PAT051:p.ToString()|}.Length;
        }
        """);

    // ---------------------------------------------------------------------------------------------
    // Messages and PAT053
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Recursive_Reason_Is_Not_Repeated() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            static int NG2(int n) { var r = n == 0 ? 0 : NG3(n - 1); var a = new int[1]; return r + a[0]; }
            static int NG3(int n) => n == 0 ? 0 : NG2(n - 1);

            [NoGC] public static int Run(int n) => {|#0:NG2(n)|};
        }
        """,
        Diagnostic("PAT051").WithSeverity(Microsoft.CodeAnalysis.DiagnosticSeverity.Error).WithLocation(0)
            .WithMessage("'C.Run' is [NoGC], but 'C.NG2' allocates: 'new int[1]' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New"));

    [Fact]
    public Task NoGC_On_An_Async_Local_Function_Is_Reported() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            public static void Run()
            {
                [NoGC] async System.Threading.Tasks.Task {|PAT053:Local|}() => await System.Threading.Tasks.Task.Yield();
                _ = Local();
            }
        }
        """);
}
