using System.Linq;
using System.Threading.Tasks;

namespace Patina.Generators.Tests;

/// <summary>
/// <c>[NoGC]</c> code may allocate through Patina's allocators, generated factories included, and may log through a
/// <c>ref DefaultInterpolatedStringHandler</c> overload, which formats into a pooled buffer with no string.
/// </summary>
public class NoGCAllocatorTests
{
    private const string Usings = """
        using System;
        using System.Buffers;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;
        using Patina;
        using Patina.Runtime;
        using Patina.Runtime.Native;

        """;

    private static async Task<string[]> NoGCDiagnosticsAsync(string source)
        => (await GeneratorHarness.AnalyzeAsync(Usings + source))
            .Where(d => d.Id is "PAT051" or "PAT052" or "PAT053" or "PAT054")
            .Select(d => d.Id + ": " + d.GetMessage())
            .ToArray();

    [Fact]
    public async Task Patinas_Allocators_And_Generated_Factories_Are_Allowed()
        => Assert.Empty(await NoGCDiagnosticsAsync("""
            [ArenaObject]
            public sealed partial class Node
            {
                public readonly int Key;
                public Node? Next;
                public Node(int key, [StoredIn] Node? next = null) { Key = key; Next = next; }
            }

            [Recyclable]
            public sealed partial class Message : IDisposable
            {
                public int Id;
                public Message(int id) => Id = id;
            }

            [NativeObject]
            public partial struct Leaf
            {
                public int Value;
                public Leaf(int value) => Value = value;
            }

            public static class Hot
            {
                [NoGC]
                public static int Run(ref Arena arena, ref NativeArena native, NativeArrayPool<int> slots, int n)
                {
                    var head = arena.New<Node>(1);
                    var second = arena.New<Node>(2, head);
                    using var message = ObjectPool<Message>.Shared.New(n);
                    var leaf = native.New<Leaf>(n);
                    using var slot = slots.New(4);
                    using var rented = ArrayPool<byte>.Shared.New(16);
                    using var zeroed = ArrayPool<byte>.Shared.NewZeroed(16);
                    return second.Key + message.Id + leaf.Value + slot.Length + rented.Length + zeroed.Length;
                }
            }
            """));

    [Fact]
    public async Task A_Factory_Call_Is_Judged_As_Its_Constructor_So_The_Recyclable_Example_Fails()
        => Assert.Equal(
            [
                "PAT051: 'Hot.Run' is [NoGC], but 'Node..ctor' allocates: field initializer 'Tags': 'new()' allocates a List<int>",
                "PAT051: 'Hot.Run' is [NoGC], but 'Node..ctor' allocates: field initializer 'Tags': 'new()' allocates a List<int>",
            ],
            await NoGCDiagnosticsAsync("""
                // docs/Recyclable.md's Node (as a [Recyclable] class, so both factories apply), used from [NoGC] code.
                [Recyclable]
                public partial class Node
                {
                    public readonly int Key;
                    public Node? Next;
                    public List<int> Tags = new();          // field initializers re-run too: they're part of the constructor

                    public Node(int key, Node? next = null) { Key = key; Next = next; }
                }

                public static class Hot
                {
                    [NoGC]
                    public static int Run(ref Arena arena, ObjectPool<Node> pool)
                    {
                        var n = arena.New<Node>(1);
                        var m = pool.New(2);
                        return n.Key + m.Key;
                    }
                }
                """));

    [Fact]
    public async Task A_Native_Factory_Is_Judged_As_Its_Constructor()
        => Assert.Equal(
            ["PAT051: 'Hot.Run' is [NoGC], but 'Leaf..ctor' allocates: 'new int[value]' allocates an array; use stackalloc, an [InlineArray] struct, or ArrayPool<T>.New"],
            await NoGCDiagnosticsAsync("""
                [NativeObject]
                public partial struct Leaf
                {
                    public int Value;
                    public Leaf(int value) => Value = new int[value].Length;
                }

                public static class Hot
                {
                    [NoGC]
                    public static int Run(ref NativeArena arena) => arena.New<Leaf>(3).Value;
                }
                """));

    [Fact]
    public async Task Lock_On_A_System_Threading_Lock_Is_Allowed()
        => Assert.Empty(await NoGCDiagnosticsAsync("""
            public sealed class Counter
            {
                private readonly System.Threading.Lock _gate = new();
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
            """));

    [Fact]
    public async Task A_Ref_DefaultInterpolatedStringHandler_Overload_Is_Allocation_Free()
        => Assert.Empty(await NoGCDiagnosticsAsync("""
            public sealed class Log
            {
                private readonly char[] _buffer = new char[256];
                private int _length;

                [NoGC]
                public void Write(ReadOnlySpan<char> text)
                {
                    var count = Math.Min(text.Length, _buffer.Length - _length);
                    text[..count].CopyTo(_buffer.AsSpan(_length));
                    _length += count;
                }

                [NoGC]
                public void Write(ref DefaultInterpolatedStringHandler text)
                {
                    try
                    {
                        Write(text.Text);
                    }
                    finally
                    {
                        text.Clear();
                    }
                }
            }

            public static class Hot
            {
                [NoGC]
                public static void Run(Log log, int count, double seconds, string name)
                    => log.Write($"{name}: {count} words in {seconds:F2}s");
            }
            """));

    [Fact]
    public async Task ToStringAndClear_In_The_Overload_Is_Reported()
        => Assert.Equal(
            ["PAT051: 'Log.Write' is [NoGC], but 'DefaultInterpolatedStringHandler.ToStringAndClear' builds a new string; format into a Span<char> instead"],
            await NoGCDiagnosticsAsync("""
                public sealed class Log
                {
                    [NoGC]
                    public void Write(ReadOnlySpan<char> text) { }

                    [NoGC]
                    public void Write(ref DefaultInterpolatedStringHandler text) => Write(text.ToStringAndClear());
                }
                """));
}
