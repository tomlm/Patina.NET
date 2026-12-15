using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Patina.Samples.Original;

/// <summary>
/// RecycledTree as C# is written today, without Patina: object reuse means a hand-written pool per type, and since a
/// constructor can't run on an existing object, each class trades its constructor for an Init method. Its fields can't
/// be readonly, every field and collection has to be reset by hand, and every object has to be given back, by the
/// caller, on every path. Nothing checks that a node isn't used after its round was released.
/// Compare Patina/RecycledTree.cs, where [Recyclable] reruns the real constructor and the arena frees a round at once.
/// </summary>
internal static class RecycledTree
{
    public sealed class Node
    {
        public int Depth;           // not readonly: Init sets them on a reused object
        public Node? Left;
        public Node? Right;

        public Node Init(int depth, Node? left = null, Node? right = null)
        {
            Depth = depth;
            Left = left;
            Right = right;
            return this;
        }

        public int Count() => 1 + (Left?.Count() ?? 0) + (Right?.Count() ?? 0);
    }

    /// <summary>Hands out nodes and takes them all back at once: a hand-written stand-in for an arena.</summary>
    private sealed class NodePool
    {
        private readonly Stack<Node> _free = new();
        private readonly List<Node> _inUse = new();

        public Node Rent()
        {
            var node = _free.Count > 0 ? _free.Pop() : new Node();
            _inUse.Add(node);
            return node;
        }

        public void ReturnAll()
        {
            foreach (var node in _inUse)
            {
                node.Left = null;   // drop references so the old tree isn't kept alive
                node.Right = null;
                _free.Push(node);
            }

            _inUse.Clear();
        }
    }

    public sealed class Box<T>
    {
        public T Value = default!;
        public List<string> Notes = new();

        public Box<T> Init(T value)
        {
            Value = value;
            Notes.Clear();          // the initializer doesn't rerun: reset by hand, or the last user's notes stay
            return this;
        }
    }

    /// <summary>A thread-safe pool per type would need more than this; this one is for a single thread.</summary>
    private static class BoxPool<T>
    {
        private static readonly Stack<Box<T>> s_free = new();

        public static Box<T> Rent(T value) => (s_free.Count > 0 ? s_free.Pop() : new Box<T>()).Init(value);

        public static void Return(Box<T> box) => s_free.Push(box);   // nothing stops returning it twice
    }

    /// <summary>Builds a tree of <paramref name="depth"/> levels <paramref name="rounds"/> times from one pool; returns the nodes counted.</summary>
    public static int BuildTrees(int depth, int rounds)
    {
        var total = 0;
        var pool = new NodePool();
        for (var round = 0; round < rounds; round++)
        {
            total += Build(pool, depth).Count();
            pool.ReturnAll();       // every node goes back; a reference kept past here sees a reused node
        }

        return total;
    }

    /// <summary>A value boxed from the pool and returned at once; then the same object again.</summary>
    public static bool BoxTwice(string value)
    {
        int first;
        var box = BoxPool<string>.Rent(value);
        try
        {
            box.Notes.Add("first");
            first = RuntimeHelpers.GetHashCode(box);
        }
        finally
        {
            BoxPool<string>.Return(box);
        }

        var again = BoxPool<string>.Rent(value + "!");
        try
        {
            return RuntimeHelpers.GetHashCode(again) == first && again.Value == value + "!" && again.Notes.Count == 0;
        }
        finally
        {
            BoxPool<string>.Return(again);
        }
    }

    private static Node Build(NodePool pool, int depth)
        => depth == 0
            ? pool.Rent().Init(0)
            : pool.Rent().Init(depth, Build(pool, depth - 1), Build(pool, depth - 1));
}
