using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// <c>[NoGC]</c>: every kind of allocation is PAT051, the allowed forms are quiet, calls through virtual members and
/// delegates are PAT052 unless the member is <c>[NoGC]</c>, overrides of a <c>[NoGC]</c> member are checked (PAT054),
/// and async methods and iterators can't be <c>[NoGC]</c> (PAT053).
/// </summary>
public class NoGCTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Diagnostics;
        using System.Runtime.CompilerServices;
        using Patina;

        """;

    [Fact]
    public Task Every_Kind_Of_Allocation_Is_Reported() => VerifyAnalyzerAsync(Usings + """
        public struct Point { public int X; }
        public enum Color { Red }
        public sealed class Node { }

        public static class C
        {
            static event Action? Changed;
            [NoGC] static void Take(object o) { }
            [NoGC] static void Many(params object[] items) { }
            [NoGC] static void Ints(params int[] items) { }
            [NoGC] static void Run2() { }

            [NoGC]
            public static void Run(int n, string s, IEnumerable<int> seq, Point p)
            {
                var a = {|PAT051:new Node()|};
                Node b = {|PAT051:new()|};
                var c = {|PAT051:new int[4]|};
                List<int> d = {|PAT051:[1, 2]|};
                int[] e = {|PAT051:[1, 2]|};
                object f = {|PAT051:n|};
                IComparable<int> g = {|PAT051:n|};
                Enum h = {|PAT051:Color.Red|};
                ValueType i = {|PAT051:p|};
                Take({|PAT051:n|});
                {|#0:Many({|PAT051:1|}, {|PAT051:2|})|};
                {|#1:Ints(1, 2)|};
                Ints();
                var j = {|#2:s + {|PAT051:n|}|};
                var k = {|#3:$"x{n}"|};
                Func<int> l = {|#4:() => n|};
                Func<string> m = {|#5:s.ToString|};
                foreach (var x in {|#6:seq|}) { }
                var o = {|PAT051:new { X = 1 }|};
                {|#7:Changed += Run2|};
                var q = {|#8:p.GetHashCode()|};
            }
        }
        """,
        Error(0, "the params array for 'Many' is allocated on every call"),
        Error(1, "the params array for 'Ints' is allocated on every call"),
        Error(2, "'s + n' builds a new string; format into a Span<char> instead"),
        Error(3, "the interpolated string '$\"x{n}\"' builds a string; pass it to a method that takes an interpolated string handler instead"),
        Error(4, "lambda captures 'n': allocates a closure and a delegate; it only reads what it captures, so pass that as state to an overload that takes one and make it static (string.Create(length, state, static (span, s) => ...))"),
        Error(5, "converting the instance method 's.ToString' to a delegate allocates a delegate each time; use a static method or a static lambda"),
        Error(6, "foreach over 'seq' allocates its enumerator (IEnumerator<int>); use a type with a struct enumerator, a span, or a for loop"),
        Error(7, "'Changed += Run2' builds a new delegate list"),
        Error(8, "'p.GetHashCode()' boxes the Point to call 'GetHashCode', which it doesn't override"));

    [Fact]
    public Task Calls_Known_To_Allocate_Are_Reported() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            [NoGC]
            public static void Run(string s, int n)
            {
                var a = {|#0:string.Concat(s, s)|};
                var b = {|#1:n.ToString()|};
            }
        }
        """,
        Error(0, "'string.Concat' builds a new string; format into a Span<char> instead"),
        Error(1, "'int.ToString' builds a new string; format into a Span<char> with TryFormat instead"));

    [Fact]
    public Task Allowed_Forms_Are_Quiet() => VerifyAnalyzerAsync(Usings + """
        [NoGC]
        public struct Calc
        {
            public int Twice(int x) => x * 2;
            [NoGC(false)] public List<int> Slow() => new List<int>();
        }

        public static class C
        {
            [Conditional("NEVER")] static void Log(string s) { }
            [NoGC] static int Helper(int x) => x + 1;

            [NoGC]
            public static int Run(int n, ReadOnlySpan<int> span, int[] array)
            {
                if (n < 0) throw new ArgumentException($"bad {n}");
                var x = n > 5 ? n : throw new InvalidOperationException("no " + n);
                Log($"n = {n}");
                const string Name = "fixed";
                ReadOnlySpan<byte> utf8 = "abc"u8;
                Span<int> stack = stackalloc int[4];
                var calc = new Calc();
                Func<int, int> twice = static v => v * 2;
                Func<int, int> nonCapturing = v => v * 2;
                Func<int, int> group = Helper;
                foreach (var v in span) { x += v; }
                foreach (var v in array) { x += v; }
                var text = $"constant {Name}";
                object? none = null;
                return x + Helper(n) + calc.Twice(n);
            }
        }
        """);

    [Fact]
    public Task Struct_Enumerators_Are_Quiet_And_Catch_Blocks_Are_Checked() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            [NoGC] static int Parse(int n) => n;

            [NoGC]
            public static int Run(List<int> items, int n)
            {
                var total = 0;
                foreach (var item in items)
                {
                    total += item;
                }

                try
                {
                    total += Parse(n);
                }
                catch (InvalidOperationException)
                {
                    var fallback = {|PAT051:new int[1]|};
                    total += fallback.Length;
                }

                return total;
            }
        }
        """);

    [Fact]
    public Task A_Struct_Enumerator_Is_Judged_By_What_Foreach_Calls() => VerifyAnalyzerAsync(Usings + """
        public struct Noisy
        {
            public Enumerator GetEnumerator() => default;

            public struct Enumerator
            {
                private int _i;
                public int Current => _i;
                public bool MoveNext() => new object() is not null && ++_i < 3;
            }
        }

        public struct Quiet
        {
            public Enumerator GetEnumerator() => default;

            public struct Enumerator
            {
                private int _i;
                public int Current => _i;
                public bool MoveNext() => ++_i < 3;
            }
        }

        public static class C
        {
            [NoGC]
            public static int Run(Noisy noisy, Quiet quiet, List<int> list, Dictionary<int, int> map, HashSet<int> set, SortedSet<int> sorted)
            {
                var total = 0;
                foreach (var x in {|PAT051:noisy|}) total += x;     // its MoveNext allocates
                foreach (var x in quiet) total += x;                 // read, and allocation-free
                foreach (var x in list) total += x;                  // the BCL's, vouched for by the built-in manifest
                foreach (var pair in map) total += pair.Value;
                foreach (var key in {|PAT052:map.Keys|}) total += key;  // Keys allocates its collection on first use
                foreach (var x in set) total += x;
                foreach (var x in {|PAT052:sorted|}) total += x;    // its enumerator allocates a stack: not listed, so one PAT052
                return total;
            }
        }
        """);

    [Fact]
    public Task Virtual_And_Delegate_Calls_Need_NoGC() => VerifyAnalyzerAsync(Usings + """
        public abstract class Shape
        {
            [NoGC] public abstract int Area();
            public virtual int Sides() => 0;
        }

        public interface IFast { [NoGC] int Go(); }

        public static class C
        {
            [NoGC]
            public static int Run(Shape shape, IFast fast, Func<int> f)
                => shape.Area() + fast.Go() + {|#0:shape.Sides()|} + {|#1:f()|};
        }
        """,
        Warning(0, "Shape.Sides", "it is virtual, and only a [NoGC] member's overrides are checked"),
        Warning(1, "Func<int>.Invoke", "it invokes a delegate, whose target isn't known"));

    [Fact]
    public Task Overrides_And_Implementations_Of_NoGC_Members_Are_Checked() => VerifyAnalyzerAsync(Usings + """
        public abstract class Shape
        {
            [NoGC] public abstract int Area();
            [NoGC] public abstract System.Threading.Tasks.Task LaterAsync();
        }

        public sealed class Square : Shape
        {
            public override int Area() => ({|#0:new int[1]|})[0];
            public override async System.Threading.Tasks.Task {|#1:LaterAsync|}() => await System.Threading.Tasks.Task.Yield();
        }

        public interface IFast { [NoGC] int Go(); }

        [NoGC]
        public interface IAllFast { int Run(); }

        public sealed class Fast : IFast, IAllFast
        {
            public int Go() => {|#2:new Node()|}.GetHashCode();
            int IAllFast.Run() => {|#3:new Node()|}.GetHashCode();
        }

        public sealed class Node { [NoGC] public override int GetHashCode() => 1; }
        """,
        new DiagnosticResult("PAT054", DiagnosticSeverity.Error).WithLocation(0)
            .WithArguments("Square.Area", "Shape.Area", "'new int[1]' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New"),
        new DiagnosticResult("PAT054", DiagnosticSeverity.Error).WithLocation(1)
            .WithArguments("Square.LaterAsync", "Shape.LaterAsync", "it is an async method, which always allocates"),
        new DiagnosticResult("PAT054", DiagnosticSeverity.Error).WithLocation(2)
            .WithArguments("Fast.Go", "IFast.Go", "'new Node()' allocates a Node"),
        new DiagnosticResult("PAT054", DiagnosticSeverity.Error).WithLocation(3)
            .WithArguments("Fast.IAllFast.Run", "IAllFast.Run", "'new Node()' allocates a Node"));

    [Fact]
    public Task NoGC_On_A_Type_Or_The_Assembly_Covers_Its_Members_And_False_Opts_Out() => VerifyAnalyzerAsync("""
        using System.Collections.Generic;
        using Patina;

        [assembly: NoGC]

        public sealed class Hot
        {
            public int Count(int n) => n > 0 ? ({|PAT051:new int[1]|})[0] : 0;

            [NoGC(false)]
            public List<int> Setup() => new List<int>();
        }

        [NoGC(false)]
        public sealed class Cold
        {
            public List<int> Build() => new List<int>();

            [NoGC]
            public int[] Hot() => {|PAT051:new int[2]|};
        }
        """);

    [Fact]
    public Task Async_Methods_And_Iterators_Cannot_Be_NoGC() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            [NoGC] public static async System.Threading.Tasks.Task {|#0:LaterAsync|}() => await System.Threading.Tasks.Task.Yield();
            [NoGC] public static IEnumerable<int> {|#1:Items|}() { yield return 1; }
        }
        """,
        new DiagnosticResult("PAT053", DiagnosticSeverity.Error).WithLocation(0).WithArguments("C.LaterAsync", "an async method"),
        new DiagnosticResult("PAT053", DiagnosticSeverity.Error).WithLocation(1).WithArguments("C.Items", "an iterator"));

    [Fact]
    public Task Interpolated_Strings_To_A_Handler_Check_Each_Hole() => VerifyAnalyzerAsync(Usings + """
        public struct Point { public int X; }

        [InterpolatedStringHandler]
        public ref struct Text
        {
            [NoGC] public Text(int literalLength, int formattedCount) { }
            [NoGC] public void AppendLiteral(string s) { }
            [NoGC] public void AppendFormatted<T>(T value) { }
            [NoGC] public void AppendFormatted(ReadOnlySpan<char> value) { }
        }

        public static class C
        {
            [NoGC] static void Write(ref Text text) { }

            [NoGC]
            public static void Run(int n, string s, char c, ReadOnlySpan<char> span, Point p, double d)
            {
                Write($"n={n} s={s} c={c} span={span} d={d}");
                Write($"only text");
                Write($"p={{|#0:p|}}");
            }
        }
        """,
        Error(0, "the interpolation hole 'p' is a Point, which isn't ISpanFormattable, so it is formatted with ToString()"));

    private static DiagnosticResult Error(int location, string what)
        => new DiagnosticResult("PAT051", DiagnosticSeverity.Error).WithLocation(location).WithArguments("C.Run", what);

    private static DiagnosticResult Warning(int location, string callee, string reason)
        => new DiagnosticResult("PAT052", DiagnosticSeverity.Warning).WithLocation(location).WithArguments("C.Run", "is [NoGC]", callee, ": " + reason);
}
