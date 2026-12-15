using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// [Recyclable] against the .NET 8 reference assemblies these tests compile with: [UnsafeAccessor] can't reach a generic
/// class's constructor before .NET 9 (the runtime throws BadImageFormatException), so a generic class is PAT036 there.
/// The generator itself is tested in Patina.Generators.Tests, against the test host's .NET.
/// </summary>
public class RecyclableTests
{
    [Fact]
    public Task A_Generic_Class_Needs_Net9() => VerifyAnalyzerAsync("""
        using Patina.Runtime;

        [Recyclable]
        public sealed partial class {|#0:Box|}<T>
        {
            public T Value;
            public Box(T value) => Value = value;
        }
        """,
        new DiagnosticResult("PAT036", DiagnosticSeverity.Error).WithLocation(0).WithArguments(
            "[Recyclable]",
            "Box",
            "is generic, and before .NET 9 [UnsafeAccessor] can't reach a generic class's constructor; target .NET 9 or later, or make it non-generic"));

    [Fact]
    public Task A_Class_Nested_In_A_Generic_Class_Needs_Net9() => VerifyAnalyzerAsync("""
        using Patina.Runtime;

        public static partial class Outer<T>
        {
            [Recyclable]
            public sealed partial class {|#0:Node|}
            {
                public T? Value;
            }
        }
        """,
        new DiagnosticResult("PAT036", DiagnosticSeverity.Error).WithLocation(0).WithArguments(
            "[Recyclable]",
            "Node",
            "is generic, and before .NET 9 [UnsafeAccessor] can't reach a generic class's constructor; target .NET 9 or later, or make it non-generic"));

    [Fact]
    public Task A_Non_Generic_Class_Is_Fine_On_Net8() => VerifyAnalyzerAsync("""
        using Patina.Runtime;

        [Recyclable]
        public sealed partial class Node
        {
            public readonly int Key;
            public Node(int key) => Key = key;
        }
        """);
}
