// binary-trees with native backing, in C# with Patina: Keen#'s binarytrees.ks written by hand with [NativeObject].
//
// TreeNode is a struct in native memory: [NativeObject] makes the generator write TreeNodeRef, a handle holding one
// pointer whose members forward to the node's, so the tree code reads like class code (node.Left.ItemCheck()) with no
// pointers and no unsafe. arena.New<TreeNode>(left, right) allocates a node in a NativeArena and runs its constructor
// in place. Each worker has one arena, reset after every tree; nothing touches the GC heap outside Run's setup and
// output. Compare Keen#'s BinaryTrees.NoGC (the same program with TreeNode* by hand) and BinaryTrees.KeenNative
// (binarytrees.ks compiled by Keen#).

using System;
using System.IO;
using System.Threading.Tasks;
using Patina.Runtime.Native;

namespace BinaryTrees.CSharpNative;

[NativeObject]
internal partial struct TreeNode
{
    internal TreeNodeRef Left, Right;

    internal TreeNode(TreeNodeRef left, TreeNodeRef right)
    {
        Left = left;
        Right = right;
    }

    internal int ItemCheck() => Left.IsNull ? 1 : 1 + Left.ItemCheck() + Right.ItemCheck();

    // The children are built first, then the node: the order binarytrees.ks evaluates new(arena) TreeNode(l, r) in.
    // The arena comes by 'ref', as in BinaryTrees.NoGC: NativeAOT compiles this recursion about 13% slower with 'in'.
    internal static TreeNodeRef BottomUpTree(ref NativeArena arena, int depth)
        => depth > 0
            ? arena.New<TreeNode>(BottomUpTree(ref arena, depth - 1), BottomUpTree(ref arena, depth - 1))
            : arena.New<TreeNode>(TreeNodeRef.Null, TreeNodeRef.Null);
}

public static class Program
{
    private const int MinDepth = BenchHost.MinDepth;

    public static int Main(string[] args) => BenchHost.Execute("csharpnative", args, Run);

    /// <summary>Main's body: thread setup and output, once per run.</summary>
    public static void Run(int n, int workers, TextWriter output)
    {
        int maxDepth = BenchHost.MaxDepth(n);

        BenchHost.WriteLine(output, BenchHost.Stretch(maxDepth + 1, StretchCheck(maxDepth + 1)));

        var longLivedArena = new NativeArena();          // the long-lived tree's nodes, freed when Run returns
        try
        {
            RunTrees(ref longLivedArena, maxDepth, workers, output);
        }
        finally
        {
            longLivedArena.Dispose();
        }
    }

    // A 'using' variable can't be passed by ref, so the arenas are released in a finally (as in BinaryTrees.NoGC).
    private static void RunTrees(ref NativeArena longLivedArena, int maxDepth, int workers, TextWriter output)
    {
        var longLivedTree = TreeNode.BottomUpTree(ref longLivedArena, maxDepth);

        int depths = (maxDepth - MinDepth) / 2 + 1;
        var checks = new int[workers * depths];
        var tasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            int worker = w;
            tasks[w] = Task.Run(() => Worker(worker, workers, maxDepth, checks.AsSpan(worker * depths, depths)));
        }

        Task.WaitAll(tasks);

        for (int d = 0; d < depths; d++)
        {
            int depth = MinDepth + 2 * d, check = 0;
            for (int w = 0; w < workers; w++)
            {
                check += checks[w * depths + d];
            }

            BenchHost.WriteLine(output, BenchHost.Trees(1 << (maxDepth - depth + MinDepth), depth, check));
        }

        BenchHost.WriteLine(output, BenchHost.LongLived(maxDepth, longLivedTree.ItemCheck()));
    }

    private static int StretchCheck(int depth)
    {
        var arena = new NativeArena();
        try
        {
            return TreeNode.BottomUpTree(ref arena, depth).ItemCheck();
        }
        finally
        {
            arena.Dispose();
        }
    }

    /// <summary>One worker's trees: every <paramref name="workers"/>-th tree of every depth, from one arena reset after each.</summary>
    private static void Worker(int worker, int workers, int maxDepth, Span<int> checks)
    {
        var arena = new NativeArena();
        try
        {
            for (int depth = MinDepth, d = 0; depth <= maxDepth; depth += 2, d++)
            {
                int iterations = 1 << (maxDepth - depth + MinDepth);
                int check = 0;
                for (int i = worker; i < iterations; i += workers)
                {
                    check += TreeNode.BottomUpTree(ref arena, depth).ItemCheck();
                    arena.Reset();                       // this tree's nodes are freed at once
                }

                checks[d] = check;
            }
        }
        finally
        {
            arena.Dispose();
        }
    }
}
