using System.Threading.Tasks;
using Patina.CodeFixes.Infrastructure;

namespace Patina.CodeFixes.Tests;

/// <summary>
/// PAT039: <c>NewObject</c> on a [Recyclable] class becomes the generated factory. These tests don't run the generator,
/// so each source declares by hand what it would write: the IRecyclable members and the extension methods.
/// </summary>
public class RecyclableFixTests
{
    private const string Generated = """

        public sealed partial class Node : IRecyclable<Node>
        {
            static Node IRecyclable<Node>.CreateBlank() => new();
            object? IRecyclable<Node>.Home { get; set; }
        }

        public static class NodeRecyclingExtensions
        {
            public static TSelf New<TSelf>(this in Arena arena) where TSelf : class, IRecyclable<TSelf>, IRecyclable<Node> => null!;
            public static Node New(this in InstancePool<Node> pool) => null!;
        }
        """;

    [Fact]
    public Task Arena_And_Pool_NewObject_Become_New() => VerifyFix<RecyclableFixer>.RunAsync(
        """
        using Patina.Runtime;

        [Recyclable]
        public sealed partial class Node
        {
            public int Key;
            public Node() => Key = 1;
        }

        static class Use
        {
            static int Run(ref Arena arena) => {|PAT039:arena.NewObject<Node>()|}.Key;

            static Node Take(in InstancePool<Node> pool) => {|PAT039:pool.NewObject()|};
        }
        """ + Generated,
        """
        using Patina.Runtime;

        [Recyclable]
        public sealed partial class Node
        {
            public int Key;
            public Node() => Key = 1;
        }

        static class Use
        {
            static int Run(ref Arena arena) => arena.New<Node>().Key;

            static Node Take(in InstancePool<Node> pool) => pool.New();
        }
        """ + Generated,
        EquivalenceKeys.UseRecyclableFactory);

    [Fact]
    public Task Not_Offered_When_The_Constructor_Needs_Arguments() => VerifyFix<RecyclableFixer>.NotOfferedAsync(
        """
        using Patina.Runtime;

        [Recyclable]
        public sealed partial class Node
        {
            public int Key;
            public Node(int key) => Key = key;
        }

        public sealed partial class Node : IRecyclable<Node>
        {
            static Node IRecyclable<Node>.CreateBlank() => new(0);
            object? IRecyclable<Node>.Home { get; set; }
        }

        static class Use
        {
            static int Run(ref Arena arena) => {|PAT039:arena.NewObject<Node>()|}.Key;
        }
        """,
        EquivalenceKeys.UseRecyclableFactory);
}
