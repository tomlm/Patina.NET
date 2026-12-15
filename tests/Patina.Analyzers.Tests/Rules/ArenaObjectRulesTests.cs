using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// <c>[ArenaObject]</c> on a class implies <c>[Recyclable]</c>. PAT050: <c>[Recyclable]</c> written beside it. (PAT049,
/// such a class in an <c>ObjectPool&lt;T&gt;</c>, needs the generated code: see Patina.Generators.Tests.)
/// </summary>
public class ArenaObjectRulesTests
{
    [Fact]
    public Task PAT050_Recyclable_Beside_ArenaObject() => VerifyAnalyzerAsync("""
        using Patina;
        using Patina.Runtime;

        [ArenaObject, {|#0:Recyclable|}]
        public sealed partial class Node
        {
            public int Key;
        }

        [ArenaObject]
        [{|#1:Recyclable|}]
        public sealed partial class Leaf
        {
            public int Key;
        }

        [ArenaObject]
        public sealed partial class Plain
        {
            public int Key;
        }
        """,
        new DiagnosticResult("PAT050", DiagnosticSeverity.Info).WithLocation(0).WithArguments("Node"),
        new DiagnosticResult("PAT050", DiagnosticSeverity.Info).WithLocation(1).WithArguments("Leaf"));
}
