using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// What runs in [NoGC] code beyond the body as written: the field and property initializers a constructor runs and
/// its base constructor chain, and the lambdas written in it, wherever the delegate goes. And <c>lock</c>, allowed.
/// </summary>
public class NoGCConstructorAndLambdaTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using Patina;

        """;

    [Fact]
    public Task A_Constructor_Runs_Its_Initializers_And_Its_Base_Constructor() => VerifyAnalyzerAsync(Usings + """
        public sealed class Bag
        {
            private List<int> _items = {|#0:new()|};
            public List<string> Names { get; } = {|#1:new()|};
            private readonly int _size;
            [NoGC] public Bag(int size) { _size = size; }
            [NoGC] public Bag() : this(4) { }
        }

        public class Base { protected int[] Data = new int[4]; }
        public sealed class Implicit : Base { [NoGC] public {|#2:Implicit|}() { } }
        public sealed class Explicit : Base { [NoGC] public Explicit() {|#3:: base()|} { } }

        public struct Cell
        {
            public int[] Values = new int[1];
            public Cell() { }
        }

        public static class C
        {
            [NoGC]
            public static int Run() => {|#4:new Cell()|}.Values.Length;
        }
        """,
        Error(0, "Bag..ctor", "field initializer '_items': 'new()' allocates a List<int>"),
        Error(1, "Bag..ctor", "property initializer 'Names': 'new()' allocates a List<string>"),
        Error(2, "Implicit..ctor", "'Base..ctor' allocates: field initializer 'Data': 'new int[4]' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New"),
        Error(3, "Explicit..ctor", "'Base..ctor' allocates: field initializer 'Data': 'new int[4]' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New"),
        Error(4, "C.Run", "'Cell..ctor' allocates: field initializer 'Values': 'new int[1]' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New"));

    [Fact]
    public Task Lambdas_Written_In_NoGC_Code_Are_NoGC_Code() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            [NoGC] static int Apply(Func<int, int> f, int x) => x;

            [NoGC]
            public static int Run(Span<int> span)
            {
                span.Sort(static (a, b) => string.CompareOrdinal({|#0:a.ToString()|}, {|#1:b.ToString()|}));
                var fromLambda = Apply(static x => {|#2:new int[x]|}.Length, 3);
                var fromAnonymous = Apply(static delegate (int x) { return {|#3:new int[x]|}.Length; }, 3);
                var nested = Apply(static x =>
                {
                    int Local(int y) => {|#4:new int[y]|}.Length;
                    return Local(x);
                }, 3);
                var clean = Apply(static x => x * 2, 3);
                return fromLambda + fromAnonymous + nested + clean;
            }
        }
        """,
        Error(0, "C.Run", "'int.ToString' builds a new string; format into a Span<char> with TryFormat instead"),
        Error(1, "C.Run", "'int.ToString' builds a new string; format into a Span<char> with TryFormat instead"),
        Error(2, "C.Run", ArrayText("new int[x]")),
        Error(3, "C.Run", ArrayText("new int[x]")),
        Error(4, "C.Run", ArrayText("new int[y]")));

    [Fact]
    public Task Lock_Is_Allowed() => VerifyAnalyzerAsync(Usings + """
        public sealed class Counter
        {
            private readonly object _gate = new();
            private int _count;

            [NoGC]
            public int Increment()
            {
                lock (_gate)
                {
                    return ++_count;
                }
            }
        }
        """);

    private static string ArrayText(string expression)
        => $"'{expression}' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New";

    private static DiagnosticResult Error(int location, string member, string what)
        => new DiagnosticResult("PAT051", DiagnosticSeverity.Error).WithLocation(location).WithArguments(member, what);
}
