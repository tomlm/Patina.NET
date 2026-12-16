using System;
using System.Collections.Generic;
using System.IO;

namespace Patina.Runtime.Tests;

/// <summary>
/// <see cref="RecyclableAttribute"/>: recycled objects built by their real constructors, through the generated
/// <c>arena.New&lt;T&gt;(...)</c> and <c>pool.New(...)</c>.
/// </summary>
public partial class RecyclableTests
{
    [Recyclable]
    public partial class Node
    {
        public static int Constructed;

        public readonly int Key;
        public Node? Next;
        public List<int> Tags = new();     // a field initializer: part of the constructor
        public string? Note;               // the constructor never assigns it

        public Node(int key, Node? next = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(key);
            Key = key;
            Next = next;
            Constructed++;
        }

        public Node()
            : this(0)
        {
        }

        public int Length() => Next is null ? 1 : 1 + Next.Length();
    }

    [Recyclable]
    public partial class Shape
    {
        public string Name { get; }
        public int Edits;

        public Shape(string name) => Name = name;
    }

    [Recyclable]
    public sealed partial class Circle : Shape
    {
        public double Radius { get; }
        public double Scale = 1;

        public Circle(double radius)
            : base("circle")
            => Radius = radius;
    }

    [Recyclable]
    public sealed partial class Box<T>
    {
        public readonly T Value;
        public T? Previous;

        public Box(T value) => Value = value;
    }

    [Patina.Owned]
    [Recyclable]
    public sealed partial class Message : IDisposable
    {
        [Patina.Owns] private MemoryStream _body;
        public readonly int Id;

        public Message(int id, int length)
        {
            Id = id;
            _body = new MemoryStream(new byte[length]);
        }

        public long Length => _body.Length;

        public bool BodyDisposed => !_body.CanRead;
    }

    [Patina.Owned]
    [Recyclable]
    public partial class Pooled : IDisposable
    {
        public int Value;

        public Pooled(int value) => Value = value;
    }

    [Recyclable]
    public sealed partial class PooledLeaf : Pooled
    {
        public string Label;

        public PooledLeaf(int value, string label)
            : base(value)
            => Label = label;
    }

    [Fact]
    public void A_Readonly_Field_Is_Set_By_The_Constructor_Each_Time_The_Arena_Hands_The_Object_Out()
    {
        var arena = new Arena();
        try
        {
            var first = arena.New<Node>(1);
            Assert.Equal(1, first.Key);
            arena.Reset();

            var second = arena.New<Node>(2);
            Assert.Same(first, second);                 // the same object, recycled
            Assert.Equal(2, second.Key);                // its readonly field set again by Node(int, Node?)
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Field_Initializers_Run_Again()
    {
        var arena = new Arena();
        try
        {
            var first = arena.New<Node>(1);
            var tags = first.Tags;
            tags.Add(42);
            arena.Reset();

            var second = arena.New<Node>(2);
            Assert.Same(first, second);
            Assert.Empty(second.Tags);
            Assert.NotSame(tags, second.Tags);          // a new list from the initializer, not the old one
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void A_Field_The_Constructor_Does_Not_Assign_Is_Default_Not_Stale()
    {
        var arena = new Arena();
        try
        {
            var first = arena.New<Node>(1);
            first.Note = "the last user's";
            var link = arena.New<Node>(2, first);
            arena.Reset();

            var reused = arena.New<Node>(3);
            Assert.Same(first, reused);
            Assert.Null(reused.Note);
            var reusedLink = arena.New<Node>(4);
            Assert.Same(link, reusedLink);
            Assert.Null(reusedLink.Next);               // the optional parameter's default, not the old link
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Constructor_Checks_Run()
    {
        var arena = new Arena();
        try
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => arena.New<Node>(-1));
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Parameterless_New_Is_The_Generated_Factory()
    {
        var arena = new Arena();
        try
        {
            var before = Node.Constructed;
            var node = arena.New<Node>();               // not Arena.New<T>() where T : unmanaged
            Assert.Equal(0, node.Key);
            Assert.Equal(before + 1, Node.Constructed);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Plain_New_Still_Allocates_On_The_Heap()
    {
        var node = new Node(5);
        Assert.Equal(5, node.Key);
        Assert.Empty(node.Tags);
    }

    [Fact]
    public void A_Recyclable_Base_And_Derived_Class_Both_Reset_And_The_Base_Constructor_Runs()
    {
        var arena = new Arena();
        try
        {
            var first = arena.New<Circle>(2);
            Assert.Equal("circle", first.Name);         // the base constructor, run through Circle(double)
            first.Edits = 7;                            // a base field the constructors don't assign
            first.Scale = 3;                            // a derived field set by its initializer
            arena.Reset();

            var second = arena.New<Circle>(5);
            Assert.Same(first, second);
            Assert.Equal(5, second.Radius);
            Assert.Equal("circle", second.Name);
            Assert.Equal(0, second.Edits);              // the base class's reset ran
            Assert.Equal(1, second.Scale);              // the derived class's initializer ran again

            var shape = arena.New<Shape>("square");     // the base has its own list in the arena
            Assert.Equal("square", shape.Name);
            Assert.IsType<Shape>(shape);
        }
        finally
        {
            arena.Dispose();
        }
    }

#if NET9_0_OR_GREATER // before .NET 9, [UnsafeAccessor] can't reach a generic class's constructor (PAT036)
    [Fact]
    public void A_Generic_Class()
    {
        var arena = new Arena();
        try
        {
            var first = arena.New<Box<string>, string>("a");
            first.Previous = "stale";
            arena.Reset();

            var second = arena.New<Box<string>, string>("b");
            Assert.Same(first, second);
            Assert.Equal("b", second.Value);
            Assert.Null(second.Previous);

            var number = RecyclableTests_BoxRecycling<int>.Construct(ref arena, 3);
            Assert.Equal(3, number.Value);

            using var pool = new ObjectPool<Box<int>>();
            Assert.Equal(4, pool.New(4).Value);
        }
        finally
        {
            arena.Dispose();
        }
    }
#endif

    [Fact]
    public void Generic_Code_Over_IArena_Uses_Construct()
    {
        static Node Chain<TArena>(ref TArena arena, int length)
            where TArena : struct, IArena
        {
            Node? head = null;
            for (var i = 0; i < length; i++)
            {
                head = RecyclableTests_NodeRecycling.Construct(ref arena, i, head);
            }

            return head!;
        }

        var arena = new Arena();
        try
        {
            Assert.Equal(10, Chain(ref arena, 10).Length());
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void A_Pool_Object_Goes_Back_On_Dispose_And_The_Next_New_Runs_The_Constructor_On_It()
    {
        using var pool = new ObjectPool<Message>(capacity: 4);
        var first = pool.New(1, 16);
        Assert.Equal(0, pool.Idle);
        first.Dispose();
        Assert.True(first.BodyDisposed);                // the [Owns] field was released first...
        Assert.Equal(1, pool.Idle);                     // ...then the object went back to the pool

        var second = pool.New(2, 32);
        Assert.Same(first, second);
        Assert.Equal(2, second.Id);
        Assert.Equal(32, second.Length);
        Assert.False(second.BodyDisposed);
        second.Dispose();
        second.Dispose();                               // a second dispose does nothing
        Assert.Equal(1, pool.Idle);
    }

    [Fact]
    public void The_Shared_Pool_Works_Through_Its_Reference()
    {
        var message = ObjectPool<Message>.Shared.New(7, 8);
        Assert.Equal(7, message.Id);
        message.Dispose();
        var again = ObjectPool<Message>.Shared.New(8, 8);
        Assert.Equal(8, again.Id);
        again.Dispose();
    }

    [Fact]
    public void A_Derived_Object_Disposed_Through_The_Base_Dispose_Goes_Back_To_Its_Own_Pool()
    {
        using var leaves = new ObjectPool<PooledLeaf>(capacity: 4);
        var leaf = leaves.New(1, "a");
        leaf.Dispose();                                 // Pooled's generated Dispose: ObjectPool<Pooled>.ReturnToPool
        Assert.Equal(1, leaves.Idle);

        var again = leaves.New(2, "b");
        Assert.Same(leaf, again);
        Assert.Equal(2, again.Value);
        Assert.Equal("b", again.Label);
        again.Dispose();
    }

    [Fact]
    public void An_Arena_Object_With_A_Generated_Dispose_Does_Not_Go_To_A_Pool()
    {
        var arena = new Arena();
        try
        {
            var message = arena.New<Message>(1, 4);
            message.Dispose();                          // releases its body; there is no pool to go back to
            Assert.True(message.BodyDisposed);
            arena.Reset();
            var again = arena.New<Message>(2, 4);
            Assert.Same(message, again);
            Assert.False(again.BodyDisposed);
            again.Dispose();                            // disposable again: the reset cleared the generated flag
            Assert.True(again.BodyDisposed);
        }
        finally
        {
            arena.Dispose();
        }
    }

#if DEBUG // ThrowIfStale is [Conditional("DEBUG")]: a Release build has no check to test
    [Fact]
    public void Debug_Builds_Catch_An_Object_Used_After_Its_Arena_Was_Reset()
    {
        var arena = new Arena();
        try
        {
            var node = arena.New<Node>(1);
            node.ThrowIfStale();
            arena.Reset();
            var e = Assert.Throws<StaleArenaObjectException>(() => node.ThrowIfStale());
            Assert.Equal("Node", e.TypeName);

            var circle = arena.New<Circle>(1);         // a derived class stamps the base class's field
            circle.ThrowIfStale();
            arena.Reset();
            Assert.Throws<StaleArenaObjectException>(() => circle.ThrowIfStale());

            new Node(1).ThrowIfStale();                 // a heap object is never stale
            using var pool = new ObjectPool<Node>();
            pool.New(1).ThrowIfStale();                 // nor is a pool object
        }
        finally
        {
            arena.Dispose();
        }
    }
#endif

    [Fact]
    public void Build_And_Reset_Cycles_Allocate_Nothing_After_Warmup()
    {
        static Node Build(ref Arena arena, int length)
        {
            Node? head = null;
            for (var i = 0; i < length; i++)
            {
                head = arena.New<Node>(i, head);
            }

            return head!;
        }

        var arena = new Arena();
        try
        {
            // Warm up: the arena grows its list of Nodes, and each Node's Tags list is a new List<int> per construction,
            // so measure a class without initializers too.
            Assert.Equal(100, Build(ref arena, 100).Length());
            arena.Reset();
            var circles = 0.0;
            for (var i = 0; i < 100; i++)
            {
                circles += arena.New<Circle>(i).Radius;
            }

            arena.Reset();
            for (var i = 0; i < 100; i++)
            {
                arena.New<Circle>(i);
            }

            arena.Reset();

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var round = 0; round < 20; round++)
            {
                for (var i = 0; i < 100; i++)
                {
                    circles += arena.New<Circle>(i).Radius;
                }

                arena.Reset();
            }

            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.True(circles > 0);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Pool_Cycles_Allocate_Nothing_After_Warmup()
    {
        using var pool = new ObjectPool<Pooled>(capacity: 8);
        pool.New(0).Dispose();

        var total = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            var item = pool.New(i);
            total += item.Value;
            item.Dispose();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(999 * 1000 / 2, total);
    }
}
