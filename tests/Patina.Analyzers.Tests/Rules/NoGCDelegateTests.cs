using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Testing;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Creating a delegate in [NoGC] code: a capturing lambda or local function allocates a closure and a delegate, an
/// instance method group a delegate; a lambda that captures nothing, a static lambda, and (from C# 11) a static method
/// group or non-capturing local function are cached by the compiler. Also: what [NoGC] leaves out on purpose (static
/// constructors and static initializers), and what <c>new S()</c> and <c>default</c> run on a struct.
/// </summary>
public class NoGCDelegateTests
{
    private const string Items = """
        using System;
        using System.Collections.Generic;
        using Patina;

        public struct Item { public int Key; }

        public sealed class C
        {
            private int _scale = 1;
            [NoGC] static void Sort(Span<Item> items, Comparison<Item> compare) { }
            static int Compare(Item a, Item b) => a.Key - b.Key;
            int CompareScaled(Item a, Item b) => (a.Key - b.Key) * _scale;

            [NoGC]
            public void Report(Span<Item> items, int offset)
            {
                BODY
            }
        }
        """;

    private static Task VerifyBody(string body, params DiagnosticResult[] expected)
        => VerifyAnalyzerAsync(Items.Replace("BODY", body), expected);

    private const string ReadOnlyHint = "; it only reads what it captures, so pass that as state to an overload that takes one and make it static (string.Create(length, state, static (span, s) => ...))";

    [Fact]
    public Task A_Lambda_That_Captures_A_Local_Is_Reported_With_Its_Name()
        => VerifyBody("Sort(items, {|#0:(a, b) => a.Key - offset|});",
            Error(0, "lambda captures 'offset': allocates a closure and a delegate" + ReadOnlyHint));

    [Fact]
    public Task Every_Captured_Variable_Is_Named_And_A_Write_Drops_The_State_Hint()
        => VerifyBody("var total = 0; Sort(items, {|#0:(a, b) => { total++; return a.Key - offset; }|});",
            Error(0, "lambda captures 'total' and 'offset': allocates a closure and a delegate"));

    [Fact]
    public Task A_Static_Lambda_Is_Quiet() => VerifyBody("Sort(items, static (a, b) => a.Key - b.Key);");

    [Fact]
    public Task A_Lambda_That_Captures_Nothing_Is_Quiet() => VerifyBody("Sort(items, (a, b) => a.Key - b.Key);");

    [Fact]
    public Task A_Lambda_That_Captures_This_Says_So()
        => VerifyBody("Sort(items, {|#0:(a, b) => (a.Key - b.Key) * _scale|});",
            Error(0, "lambda captures 'this': allocates a delegate bound to 'this' each time; pass the instance as state to an overload that takes one, and make it static"));

    [Fact]
    public Task An_Instance_Method_Group_Is_Reported()
        => VerifyBody("Sort(items, {|#0:CompareScaled|});",
            Error(0, "converting the instance method 'CompareScaled' to a delegate allocates a delegate each time; use a static method or a static lambda"));

    [Fact]
    public Task A_Static_Method_Group_Is_Cached_From_CSharp_11() => VerifyBody("Sort(items, Compare);");

    [Fact]
    public Task A_Static_Method_Group_Allocates_Before_CSharp_11()
        => VerifyAnalyzerAsync(
            Items.Replace("BODY", "Sort(items, {|#0:Compare|});"),
            test => test.LanguageVersion = LanguageVersion.CSharp10,
            Error(0, "converting the method 'Compare' to a delegate allocates a delegate each time before C# 11, which caches it; use a static lambda, or C# 11 or later"));

    [Fact]
    public Task A_Capturing_Local_Function_Passed_As_A_Delegate_Is_Reported()
        => VerifyBody("""
            int Local(Item a, Item b) => a.Key - offset;
            var direct = Local(items[0], items[0]);
            Sort(items, {|#0:Local|});
            """,
            Error(0, "local function 'Local' captures 'offset': as a delegate, it allocates a closure and a delegate" + ReadOnlyHint));

    [Fact]
    public Task Local_Functions_That_Capture_Nothing_Or_Are_Only_Called_Are_Quiet()
        => VerifyBody("""
            int Plain(Item a, Item b) => a.Key - b.Key;
            static int Static(Item a, Item b) => a.Key - b.Key;
            int Called(int k) => k + offset;
            Sort(items, Plain);
            Sort(items, Static);
            var direct = Called(1);
            """);

    [Fact]
    public Task Static_Constructors_And_Static_Initializers_Are_Not_Checked() => VerifyAnalyzerAsync("""
        using System.Collections.Generic;
        using Patina;

        public static class Cache
        {
            public static readonly List<int> Values = new() { 1, 2 };
            public static int Count;
            static Cache() { Count = Values.Count; }
        }

        [NoGC]
        public sealed class Marked
        {
            private static readonly List<int> s_list = new();
            static Marked() { s_list.Add(1); }
            public static int Peek() => s_list.Count;
        }

        public static class C
        {
            [NoGC] public static int Run() => Cache.Count + Cache.Values.Count + Marked.Peek();
        }
        """);

    [Fact]
    public Task A_Structs_Initializers_Run_Only_In_A_Constructor_It_Declares() => VerifyAnalyzerAsync("""
        using Patina;

        public struct WithArgs
        {
            public int[]? A = new int[1];
            public int B;
            public WithArgs(int b) { B = b; }
        }

        public struct Parameterless
        {
            public int[]? A = new int[1];
            public Parameterless() { }
        }

        public sealed class Holder
        {
            private WithArgs _value;
            private Parameterless _other;
            [NoGC] public Holder() { }
        }

        public static class C
        {
            [NoGC]
            public static int Run()
            {
                var zeroed = new WithArgs();
                WithArgs byDefault = default;
                var typed = default(Parameterless);
                var withArgs = {|#0:new WithArgs(1)|};
                var declared = {|#1:new Parameterless()|};
                return zeroed.B + byDefault.B + withArgs.B;
            }
        }
        """,
        Error(0, "'WithArgs..ctor' allocates: field initializer 'A': 'new int[1]' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New", "C.Run"),
        Error(1, "'Parameterless..ctor' allocates: field initializer 'A': 'new int[1]' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New", "C.Run"));

    private static DiagnosticResult Error(int location, string what, string member = "C.Report")
        => new DiagnosticResult("PAT051", DiagnosticSeverity.Error).WithLocation(location).WithArguments(member, what);
}
