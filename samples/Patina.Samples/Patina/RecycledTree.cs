using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Patina.Runtime;

namespace Patina.Samples;

/// <summary>
/// [ArenaObject] and [Recyclable]: a tree built from an arena over and over, and boxed values from a pool, each object built by its real
/// constructor (readonly fields, initializers, checks) on an object the allocator recycles. The constructors run
/// through generated [UnsafeAccessor]s, which NativeAOT and the trimmer keep (publish with -p:PatinaAot=true).
/// Compare Original/RecycledTree.cs: hand-written pools and Init methods instead of constructors.
/// </summary>
internal static partial class RecycledTree
{
    [ArenaObject]                               // lives in arenas: recycled, and kept inside its arena's region
    public sealed partial class Node
    {
        public readonly int Depth;
        public readonly Node? Left;
        public readonly Node? Right;

        public Node(int depth, Node? left = null, Node? right = null)
        {
            Depth = depth;
            Left = left;
            Right = right;
        }

        public int Count() => 1 + (Left?.Count() ?? 0) + (Right?.Count() ?? 0);
    }

    [Owned]
    [Recyclable]
    public sealed partial class Box<T> : IDisposable
    {
        public readonly T Value;
        public List<string> Notes = new();      // an initializer: a new list on every construction

        public Box(T value) => Value = value;
    }

    /// <summary>Builds a tree of <paramref name="depth"/> levels <paramref name="rounds"/> times in one arena; returns the nodes counted.</summary>
    public static int BuildTrees(int depth, int rounds)
    {
        var total = 0;
        using var arena = new Arena();
        for (var round = 0; round < rounds; round++)
        {
            total += Build(arena, depth).Count();
            arena.Reset();                       // every Node goes back; the next round reuses them
        }

        return total;
    }

    /// <summary>A value boxed from the shared pool, disposed (and so returned) at once; then the same object again.</summary>
    public static bool BoxTwice(string value)
    {
        int first;
        using (var box = ObjectPool<Box<string>>.Shared.New(value))
        {
            box.Notes.Add("first");
            first = RuntimeHelpers.GetHashCode(box);    // the object's identity, without keeping a second reference
        }

        using var again = ObjectPool<Box<string>>.Shared.New(value + "!");
        return RuntimeHelpers.GetHashCode(again) == first && again.Value == value + "!" && again.Notes.Count == 0;
    }

    // [return: RegionOf(nameof(arena))] is inferred: Build is private, and every return comes from the arena.
    private static Node Build(in Arena arena, int depth)
        => depth == 0
            ? arena.New<Node>(0)
            : arena.New<Node>(depth, Build(arena, depth - 1), Build(arena, depth - 1));
}
