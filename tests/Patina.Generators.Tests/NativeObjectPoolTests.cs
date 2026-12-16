using System.Linq;
using System.Threading.Tasks;

namespace Patina.Generators.Tests;

/// <summary>
/// <c>NativeObjectPool&lt;T&gt;</c>: a <c>[NativeObject]</c> struct that declares <c>IDisposable</c> comes from a pool, its
/// handle owns its slot, and disposing the handle returns it. What it does at run time, and what Patina reports.
/// </summary>
public class NativeObjectPoolTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Patina;
        using Patina.Runtime;
        using Patina.Runtime.Native;

        """;

    private const string Node = """
        [NativeObject]
        public partial struct Node : IDisposable
        {
            public int Key;
            public NodeRef Next;

            public Node(int key, NodeRef next)
            {
                Key = key;
                Next = next;
            }

            public int Sum() => Key + (Next.IsNull ? 0 : Next.Sum());
        }

        """;

    private static async Task<string[]> IdsAsync(string source)
        => (await GeneratorHarness.AnalyzeAsync(Usings + Node + source)).Select(d => d.Id).ToArray();

    [Fact]
    public void The_Constructor_Runs_In_Place_And_Dispose_Returns_The_Slot_For_Reuse()
        => Assert.Equal("3 1 0 True 9 1 0", GeneratorHarness.Execute(Usings + Node + """
            public static class Program
            {
                public static unsafe string Run()
                {
                    using var pool = new NativeObjectPool<Node>(capacity: 2);
                    var first = pool.New(1, NodeRef.Null);
                    var second = pool.New(2, first);
                    var sum = second.Sum();                        // through two handles
                    var address = first.Pointer;
                    second.Dispose();
                    var outAfterOne = pool.RentedCount();
                    first.Dispose();
                    var outAfterTwo = pool.RentedCount();

                    var again = pool.New(9, NodeRef.Null);          // the last slot back is the first out
                    var reused = again.Pointer == address;
                    var key = again.Key;
                    var outNow = pool.RentedCount();
                    again.Dispose();
                    return $"{sum} {outAfterOne} {outAfterTwo} {reused} {key} {outNow} {pool.RentedCount()}";
                }
            }
            """));

    [Fact]
    public void A_Second_Dispose_Of_The_Same_Handle_Does_Nothing()
        => Assert.Equal("0 True 1", GeneratorHarness.Execute(Usings + Node + """
            public static class Program
            {
                public static string Run()
                {
                    using var pool = new NativeObjectPool<Node>(capacity: 2);
                    var node = pool.New(1, NodeRef.Null);
                    node.Dispose();
                    node.Dispose();                                // the handle cleared itself
                    var other = pool.New(2, NodeRef.Null);         // not handed out twice
                    var count = pool.RentedCount();
                    other.Dispose();
                    return $"{pool.RentedCount()} {node.IsNull} {count}";
                }
            }
            """));

    [Fact]
    public void At_The_Limit_New_Throws_And_TryNew_Returns_False()
        => Assert.Equal("True True 1", GeneratorHarness.Execute(Usings + Node + """
            public static class Program
            {
                public static string Run()
                {
                    using var pool = new NativeObjectPool<Node>(capacity: 4).WithLimit(1);
                    var held = pool.New(1, NodeRef.Null);
                    var threw = false;
                    try
                    {
                        pool.New(2, NodeRef.Null).Dispose();
                    }
                    catch (InvalidOperationException)
                    {
                        threw = true;
                    }

                    var refused = !pool.TryNew(3, NodeRef.Null, out var none);
                    var count = pool.RentedCount();
                    held.Dispose();
                    if (pool.TryNew(4, NodeRef.Null, out var later))
                    {
                        later.Dispose();
                    }

                    return $"{threw} {refused} {count}";
                }
            }
            """));

    [Fact]
    public async Task What_TryNew_Hands_Out_Is_The_Callers()
    {
        // The generated TryNew's out parameter is [Owned]: kept without a Dispose, the object leaks (PAT001).
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Usings + Node + """
            public static class Program
            {
                public static int Kept(NativeObjectPool<Node> pool)
                {
                    if (pool.TryNew(1, NodeRef.Null, out var node))
                    {
                        return node.Key;
                    }

                    return 0;
                }

                public static int Released(NativeObjectPool<Node> pool)
                {
                    if (!pool.TryNew(1, NodeRef.Null, out var node)) return 0;
                    using (node) return node.Key;
                }
            }
            """);
        var leak = Assert.Single(diagnostics, d => d.Id == "PAT001");
        Assert.Contains("'node'", leak.GetMessage());
    }

    [Fact]
    public void An_Object_From_An_Arena_Disposes_To_Nowhere()
        => Assert.Equal("5 0", GeneratorHarness.Execute(Usings + Node + """
            public static class Program
            {
                public static string Run()
                {
                    using var arena = new NativeArena();
                    using var pool = new NativeObjectPool<Node>(capacity: 1);
                    var node = arena.New<Node>(5, NodeRef.Null);
                    var key = node.Key;
                    node.Dispose();                                // not a pool's: nothing happens
                    return $"{key} {pool.RentedCount()}";
                }
            }
            """));

    [Fact]
    public void Shared_Serves_Eight_Threads_With_Objects_Disposed_On_Another_Thread()
        => Assert.Equal("80000 0", GeneratorHarness.Execute(Usings + Node + """
            public static class Program
            {
                public static string Run()
                {
                    // Each thread takes objects and hands them to the next thread, which disposes them.
                    var queues = new System.Collections.Concurrent.BlockingCollection<NodeRef>[8];
                    for (var i = 0; i < queues.Length; i++)
                    {
                        queues[i] = new(boundedCapacity: 64);
                    }

                    var total = 0;
                    var threads = new Thread[8];
                    for (var t = 0; t < threads.Length; t++)
                    {
                        var me = t;
                        threads[t] = new Thread(() =>
                        {
                            var next = queues[(me + 1) % queues.Length];
                            var mine = queues[me];
                            var sum = 0;
                            for (var i = 0; i < 10_000; i++)
                            {
                                next.Add(NativeObjectPool<Node>.Shared.New(1, NodeRef.Null));
                                var other = mine.Take();
                                sum += other.Key;
                                other.Dispose();
                            }

                            Interlocked.Add(ref total, sum);
                        });
                        threads[t].Start();
                    }

                    foreach (var thread in threads)
                    {
                        thread.Join();
                    }

                    return $"{total} {NativeObjectPool<Node>.Shared.RentedCount()}";
                }
            }
            """));

    [Fact]
    public void A_Debug_Build_Poisons_A_Returned_Slot_And_Reports_A_Stale_Handle()
        => Assert.Equal("True ObjectDisposedException", GeneratorHarness.Execute(Usings + Node + """
            public static class Program
            {
                public static unsafe string Run()
                {
                    AppContext.SetSwitch("Patina.Runtime.DebugGuards", true);   // may be read already: checked below
                    using var pool = new NativeObjectPool<Node>(capacity: 1);
                    var node = pool.New(42, NodeRef.Null);
                    var copy = node;                                          // a copy outlives the dispose
                    var address = node.Pointer;
                    node.Dispose();
                    var poisoned = !DebugGuards.IsEnabled || address->Key != 42;
                    try
                    {
                        _ = copy.Key;
                        return $"{poisoned} none";
                    }
                    catch (Exception e)
                    {
                        return $"{poisoned} {e.GetType().Name}";
                    }
                }
            }
            """, debug: true));

    [Fact]
    public async Task A_Clean_Program_Has_No_Diagnostics()
        => Assert.Empty(await IdsAsync("""
            public static class Use
            {
                static NodeRef s_kept;

                public static int Run()
                {
                    using var pool = new NativeObjectPool<Node>(capacity: 4);
                    using var first = pool.New(1, NodeRef.Null);
                    var shared = NativeObjectPool<Node>.Shared.New(2, NodeRef.Null);
                    s_kept = Own.Escape(shared);                   // owned, not region-bound: kept past the method
                    return first.Sum();
                }
            }
            """));

    [Fact]
    public async Task PAT001_A_Leaked_Handle()
        => Assert.Contains("PAT001", await IdsAsync("""
            public static class Use
            {
                public static int Run(NativeObjectPool<Node> pool)
                {
                    var node = pool.New(1, NodeRef.Null);
                    return node.Key;
                }
            }
            """));

    [Fact]
    public async Task PAT002_A_Handle_Used_After_Dispose()
        => Assert.Contains("PAT002", await IdsAsync("""
            public static class Use
            {
                public static int Run(NativeObjectPool<Node> pool)
                {
                    var node = pool.New(1, NodeRef.Null);
                    node.Dispose();
                    return node.Key;
                }
            }
            """));

    [Fact]
    public async Task PAT004_A_Handle_Disposed_Twice()
        => Assert.Contains("PAT004", await IdsAsync("""
            public static class Use
            {
                public static void Run(NativeObjectPool<Node> pool)
                {
                    var node = pool.New(1, NodeRef.Null);
                    node.Dispose();
                    node.Dispose();
                }
            }
            """));
}
