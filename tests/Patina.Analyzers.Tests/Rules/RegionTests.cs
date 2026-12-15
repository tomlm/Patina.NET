using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Arena regions: <c>[ArenaObject]</c> values may be shared freely inside their arena's region but can't leave it
/// (PAT032), can't be used after an <c>await</c> when borrowed from the caller (PAT033) or after their arena's
/// <c>Reset()</c> (PAT035), and the region annotations must name something (PAT034). The stand-ins are an arena local, arena
/// classes and arena parameters, as code using Patina.Runtime's <c>Arena</c> has them.
/// </summary>
internal static class Regions
{
    public static string Members(string members) => """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Patina;

        partial class C
        {
            static Node? s_node;
            static Action? s_action;
            Node? _node;
            Holder _holder = new();
            event Action? Changed;

            static void Keep(Node node) => s_node = node;
            static void Look([Borrowed] Node node) { }
            protected virtual void Run(Action action) => action();   // virtual: nothing is inferred, so it may keep 'action'
            static void RunNow([Borrowed] Action action) => action();

        """ + members + """

        }

        sealed class Holder
        {
            public Node? Node;
        }

        [Owned]
        public sealed class Arena : IDisposable
        {
            [return: RegionOf]
            public T NewObject<T>() where T : class, new() => new T();

            [InvalidatesBorrows]
            public void Reset() { }

            public void Dispose() { }
        }

        [ArenaObject]
        public sealed partial class Node
        {
            public Node? Left, Right;

            [return: This]
            public Node Init([StoredIn] Node? left, [StoredIn] Node? right)
            {
                Left = left;
                Right = right;
                return this;
            }

            [return: RegionOf("arena")]
            public static Node New(Arena arena, [StoredIn("arena")] Node? left, [StoredIn("arena")] Node? right)
                => arena.NewObject<Node>().Init(left, right);

            [return: RegionOf("arena")]
            public static Node Tree(Arena arena, int depth)
                => depth > 0 ? New(arena, Tree(arena, depth - 1), Tree(arena, depth - 1)) : New(arena, null, null);

            public int Check() => Left is null ? 1 : 1 + Left.Check() + Right!.Check();

            public Node? First() => Left;
        }
        """;

    public static DiagnosticResult Escape(int location, string subject, string region, string action)
        => new DiagnosticResult("PAT032", DiagnosticSeverity.Error).WithLocation(location).WithArguments(subject, region, action);
}

public class PAT032_ArenaObjectEscapesTests
{
    [Fact]
    public Task BinaryTrees_Pattern_Is_Clean() => VerifyAnalyzerAsync(Regions.Members("""
        static int Run(int depth, int workers)
        {
            int stretch;
            {
                var arena = new Arena();
                try
                {
                    stretch = Node.Tree(arena, depth + 1).Check();
                }
                finally
                {
                    arena.Dispose();
                }
            }

            var outer = new Arena();
            try
            {
                var longLived = Node.Tree(outer, depth);
                var checks = new int[workers];
                Parallel.For(0, workers, w => checks[w] = Worker(depth) + longLived.Check());
                return stretch + checks[0] + longLived.Check();
            }
            finally
            {
                outer.Dispose();
            }
        }

        static int Worker(int depth)
        {
            var check = 0;
            var arena = new Arena();
            try
            {
                for (var i = 0; i < 4; i++)
                {
                    try
                    {
                        var tree = Node.Tree(arena, depth);
                        var alias = tree;
                        var shared = alias.Left;
                        check += tree.Check() + (shared is null ? 0 : shared.Check());
                    }
                    finally
                    {
                        arena.Reset();
                    }
                }
            }
            finally
            {
                arena.Dispose();
            }

            return check;
        }
        """));

    [Fact]
    public Task Inner_Region_May_Point_To_Outer() => VerifyAnalyzerAsync(Regions.Members("""
        static void M()
        {
            using var outer = new Arena();
            var root = Node.New(outer, null, null);
            {
                using var inner = new Arena();
                var child = Node.New(inner, root, null);   // the inner object points to the outer one
                child.Right = root;
                child.Init(root, root);
                Look(child);
            }
        }
        """));

    [Fact]
    public Task Outer_Region_May_Not_Point_To_Inner() => VerifyAnalyzerAsync(Regions.Members("""
        static void M()
        {
            using var outer = new Arena();
            var root = Node.New(outer, null, null);
            {
                using var inner = new Arena();
                var child = Node.New(inner, null, null);
                root.Left = {|#0:child|};
                root.Init({|#1:child|}, null);
                var other = Node.New(outer, {|#2:child|}, null);
            }
        }
        """),
        Regions.Escape(0, "'child'", "the arena 'inner' declared on line 24", "be stored in 'root.Left', which belongs to the arena 'outer' declared on line 21 and may outlive it"),
        Regions.Escape(1, "'child'", "the arena 'inner' declared on line 24", "be passed to 'left' of 'Node.Init', which keeps it in an object from the arena 'outer' declared on line 21, which may outlive it"),
        Regions.Escape(2, "'child'", "the arena 'inner' declared on line 24", "be passed to 'left' of 'Node.New', which keeps it in an object from the arena 'outer' declared on line 21, which may outlive it"));

    [Fact]
    public Task Stored_In_A_Static_Or_A_Heap_Object() => VerifyAnalyzerAsync(Regions.Members("""
        void M(Holder holder)
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            s_node = {|#0:node|};
            holder.Node = {|#1:node|};
            _holder.Node = {|#2:node|};
            _node = {|#3:node|};
        }
        """),
        Regions.Escape(0, "'node'", "the arena 'arena' declared on line 21", "be stored in static 's_node', which outlives it"),
        Regions.Escape(1, "'node'", "the arena 'arena' declared on line 21", "be stored in 'holder.Node', which may outlive it"),
        Regions.Escape(2, "'node'", "the arena 'arena' declared on line 21", "be stored in '_holder.Node', which may outlive it"),
        Regions.Escape(3, "'node'", "the arena 'arena' declared on line 21", "be stored in '_node', which belongs to the arena of this C and may outlive it"));

    [Fact]
    public Task Returned_Past_Its_Region() => VerifyAnalyzerAsync(Regions.Members("""
        static Node Leak()
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            return {|#0:node|};
        }

        [return: RegionOf("arena")]
        static Node Make(Arena arena) => Node.New(arena, null, null);

        // Virtual: nothing is inferred. A private Untied would get [return: RegionOf(nameof(arena))] from its body.
        protected virtual Node Untied(Arena arena)
        {
            return {|#1:Node.New(arena, null, null)|};
        }

        static Node Through(Node node) => node;          // unannotated: callers can't pass an arena object

        static Node Borrowed([Borrowed] Node node) => node.Left ?? node;   // the result is tied to the argument
        """),
        Regions.Escape(0, "'node'", "the arena 'arena' declared on line 21", "be returned from 'Leak', which outlives it"),
        Regions.Escape(1, "This Node", "the caller's arena", "be returned from 'Untied', which outlives it; mark the result [return: RegionOf(nameof(arena))] to tie it to the caller's arena"));

    [Fact]
    public Task Results_Are_Tied_To_Their_Arguments() => VerifyAnalyzerAsync(Regions.Members("""
        static Node? Pick([Borrowed] Node a) => a.First();

        static void M()
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            var first = Pick(node);
            var left = node.First();
            s_node = {|#0:first|};
            s_node = {|#1:left|};
        }
        """),
        Regions.Escape(0, "'first'", "the arena 'arena' declared on line 23", "be stored in static 's_node', which outlives it"),
        Regions.Escape(1, "'left'", "the arena 'arena' declared on line 23", "be stored in static 's_node', which outlives it"));

    [Fact]
    public Task Passed_To_A_Parameter_That_May_Keep_It() => VerifyAnalyzerAsync(Regions.Members("""
        static void M()
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            Look(node);
            node.Equals(node);                               // borrowed (built-in manifest)
            ReferenceEquals(node, node);
            Keep({|#0:node|});
            new Holder { Node = {|#1:node|} };
        }
        """),
        Regions.Escape(0, "'node'", "the arena 'arena' declared on line 21", "be passed to 'node' of 'C.Keep', which may keep it. Copy it to the heap, or mark 'node' [Borrowed] if 'C.Keep' doesn't keep it"),
        Regions.Escape(1, "'node'", "the arena 'arena' declared on line 21", "be stored in 'Node', which may outlive it"));

    [Fact]
    public Task Borrowed_Parameter_Kept_Is_Reported_In_The_Callee() => VerifyAnalyzerAsync(Regions.Members("""
        static void Stash([Borrowed] Node node)
        {
            s_node = {|#0:node|};
            Look(node);
        }

        static void Link([StoredIn("parent")] Node child, [Borrowed] Node parent, [Borrowed] Node other)
        {
            parent.Left = child;
            other.Left = {|#1:child|};
        }
        """),
        Regions.Escape(0, "'node'", "the caller's arena", "be stored in static 's_node', which outlives it"),
        Regions.Escape(1, "'child'", "the caller's arena", "be stored in 'other.Left', which belongs to the caller's arena and may outlive it"));

    [Fact]
    public Task This_Of_An_Arena_Object_Stays_In_Its_Region() => VerifyAnalyzerAsync("""
        using Patina;

        [ArenaObject]
        sealed partial class Node
        {
            static Node? s_last;
            Node? _next;

            public void Remember() => s_last = {|#0:this|};

            public void Link([StoredIn] Node next) => _next = next;

            public void Bad([Borrowed] Node next) => _next = {|#1:next|};
        }
        """,
        new DiagnosticResult("PAT032", DiagnosticSeverity.Error).WithLocation(0).WithArguments("'this'", "its caller's arena", "be stored in static 's_last', which outlives it"),
        new DiagnosticResult("PAT032", DiagnosticSeverity.Error).WithLocation(1).WithArguments("'next'", "the caller's arena", "be stored in '_next', which belongs to its caller's arena and may outlive it"));

    [Fact]
    public Task Captured_By_A_Task_Or_A_Thread() => VerifyAnalyzerAsync(Regions.Members("""
        void M()
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            var task = Task.Run(() => {|#0:node|}.Check());
            task.Wait();
            new Thread(() => {|#1:node|}.Check()).Start();
            Changed += () => {|#2:node|}.Check();
            s_action = () => {|#3:node|}.Check();
            Run(() => {|#4:node|}.Check());
        }
        """),
        Regions.Escape(0, "'node'", "the arena 'arena' declared on line 21", "be captured by a task that outlives it. Give the task its own arena, or copy what it needs to the heap"),
        Regions.Escape(1, "'node'", "the arena 'arena' declared on line 21", "be captured by a thread that outlives it. Give the thread its own arena, or copy what it needs to the heap"),
        Regions.Escape(2, "'node'", "the arena 'arena' declared on line 21", "be captured by an event handler, which may outlive it"),
        Regions.Escape(3, "'node'", "the arena 'arena' declared on line 21", "be captured by a lambda stored in static 's_action', which outlives it"),
        Regions.Escape(4, "'node'", "the arena 'arena' declared on line 21", "be captured by a lambda passed to 'action' of 'C.Run', which may keep it. Mark 'action' [Borrowed] if 'C.Run' only calls it before returning"));

    [Fact]
    public Task Captured_By_A_Lambda_That_Does_Not_Escape() => VerifyAnalyzerAsync(Regions.Members("""
        static int M(List<int> items)
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            var total = 0;
            Parallel.For(0, 4, i => total += node.Check());
            Parallel.ForEach(items, i => total += node.Check());
            Parallel.Invoke(() => node.Check(), () => node.Check());
            items.ForEach(i => total += node.Check());
            RunNow(() => node.Check());
            Func<int> local = () => node.Check();
            total += local();
            total += Local();
            return total;

            int Local() => node.Check();
        }

        static Task Own()
        {
            return Task.Run(() =>
            {
                using var arena = new Arena();          // the task's own arena
                var node = Node.New(arena, null, null);
                return node.Check();
            });
        }
        """));

    [Fact]
    public Task Lambda_Parameters_Are_Borrowed() => VerifyAnalyzerAsync(Regions.Members("""
        static void M(List<Node> nodes)
        {
            nodes.ForEach(n => s_node = {|#0:n|});
            nodes.ForEach(n => Look(n));
        }
        """),
        Regions.Escape(0, "'n'", "its caller's arena", "be stored in static 's_node', which outlives it"));

    [Fact]
    public Task Local_Containers_Carry_Their_Elements_Region() => VerifyAnalyzerAsync(Regions.Members("""
        static object[]? s_all;

        static void M()
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            var array = new Node[] { node };
            var list = new List<Node>();
            list.Add(node);
            foreach (var item in list)
            {
                Look(item);
            }

            s_node = {|#0:array[0]|};
            s_all = {|#1:array|};
            s_node = {|#2:list[0]|};
        }
        """),
        Regions.Escape(0, "'array'", "the arena 'arena' declared on line 23", "be stored in static 's_node', which outlives it"),
        Regions.Escape(1, "'array'", "the arena 'arena' declared on line 23", "be stored in static 's_all', which outlives it"),
        Regions.Escape(2, "'list'", "the arena 'arena' declared on line 23", "be stored in static 's_node', which outlives it"));

    [Fact]
    public Task Class_Scoped_Arena_Lives_As_Long_As_Its_Instance() => VerifyAnalyzerAsync("""
        using System;
        using Patina;

        [Owned]
        sealed class Router : IDisposable
        {
            static Node? s_node;
            [Owns] Arena _arena = new();
            Node? _pending;

            public void Pump(Router other)
            {
                var node = _arena.NewObject<Node>();
                _pending = node;
                other._pending = {|#0:node|};
                s_node = {|#1:_pending|};
            }

            public Node Peek() => {|#2:_pending|}!;

            public void Dispose() => _arena.Dispose();
        }

        [Owned]
        public struct Arena : IDisposable
        {
            public Arena() { }

            [return: RegionOf]
            public readonly T NewObject<T>() where T : class, new() => new T();

            public void Dispose() { }
        }

        [ArenaObject]
        public sealed partial class Node
        {
        }
        """,
        new DiagnosticResult("PAT032", DiagnosticSeverity.Error).WithLocation(0).WithArguments("'node'", "the arena of this Router", "be stored in 'other._pending', which may outlive it"),
        new DiagnosticResult("PAT032", DiagnosticSeverity.Error).WithLocation(1).WithArguments("'_pending'", "the arena of this Router", "be stored in static 's_node', which outlives it"),
        new DiagnosticResult("PAT032", DiagnosticSeverity.Error).WithLocation(2).WithArguments("'_pending'", "the arena of this Router", "be returned from 'Peek', which outlives it"));

    [Fact]
    public Task Native_Handles() => VerifyAnalyzerAsync("""
        using System;
        using Patina;

        unsafe static class Program
        {
            static Node* s_node;

            static void M()
            {
                var outer = new NativeArena();
                try
                {
                    var root = Node.New(ref outer, null, null);
                    var inner = new NativeArena();
                    try
                    {
                        var child = Node.New(ref inner, root, null);
                        child->Right = root;
                        root->Left = {|#0:child|};
                        s_node = {|#1:root|};
                    }
                    finally
                    {
                        inner.Dispose();
                    }
                }
                finally
                {
                    outer.Dispose();
                }
            }
        }

        [Owned]
        public unsafe struct NativeArena : IDisposable
        {
            [return: RegionOf("arena")]
            public static T* Allocate<T>(ref NativeArena arena) where T : unmanaged => null;

            public void Dispose() { }
        }

        [ArenaObject]
        public unsafe struct Node
        {
            public Node* Left, Right;

            private void Init([StoredIn] Node* left, [StoredIn] Node* right)
            {
                Left = left;
                Right = right;
            }

            [return: RegionOf("arena")]
            public static Node* New(ref NativeArena arena, [StoredIn("arena")] Node* left, [StoredIn("arena")] Node* right)
            {
                var self = NativeArena.Allocate<Node>(ref arena);
                self->Init(left, right);
                return self;
            }
        }
        """,
        new DiagnosticResult("PAT032", DiagnosticSeverity.Error).WithLocation(0).WithArguments("'child'", "the arena 'inner' declared on line 14", "be stored in 'root->Left', which belongs to the arena 'outer' declared on line 10 and may outlive it"),
        new DiagnosticResult("PAT032", DiagnosticSeverity.Error).WithLocation(1).WithArguments("'root'", "the arena 'outer' declared on line 10", "be stored in static 's_node', which outlives it"));

    [Fact]
    public Task Code_Without_Arena_Objects_Is_Not_Affected() => VerifyAnalyzerAsync(Code.Members("""
        static object? s_last;

        static void M([Borrowed] object value)
        {
            s_last = value;
            Task.Run(() => s_last = value);
        }
        """));
}

public class PAT033_ArenaObjectUsedAfterAwaitTests
{
    [Fact]
    public Task Borrowed_Arena_Object_Used_After_Await() => VerifyAnalyzerAsync(Regions.Members("""
        static async Task<int> M([Borrowed] Node node)
        {
            var before = node.Check();
            await Task.Yield();
            return before + {|#0:node|}.Check();
        }

        static async Task<int> Loop([Borrowed] Node node)
        {
            var total = 0;
            for (var i = 0; i < 3; i++)
            {
                total += {|#1:node|}.Check();
                await Task.Yield();
            }

            return total;
        }
        """),
        new DiagnosticResult("PAT033", DiagnosticSeverity.Error).WithLocation(0).WithArguments("'node'", "the caller's arena", 22),
        new DiagnosticResult("PAT033", DiagnosticSeverity.Error).WithLocation(1).WithArguments("'node'", "the caller's arena", 32));

    [Fact]
    public Task Own_Arena_Lives_Across_Awaits() => VerifyAnalyzerAsync(Regions.Members("""
        static async Task<int> M()
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            await Task.Yield();
            return node.Check();
        }
        """));
}

public class PAT035_ArenaObjectUsedAfterResetTests
{
    private static DiagnosticResult AfterReset(int location, string subject, string region, string call, int line)
        => new DiagnosticResult("PAT035", DiagnosticSeverity.Error).WithLocation(location).WithArguments(subject, region, call, line);

    [Fact]
    public Task Used_After_A_Reset_In_The_Same_Block() => VerifyAnalyzerAsync(Regions.Members("""
        static int M()
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            var before = node.Check();
            arena.Reset();
            return before + {|#0:node|}.Check();
        }
        """),
        AfterReset(0, "'node'", "the arena 'arena' declared on line 21", "arena.Reset()", 24));

    [Fact]
    public Task Allocating_Again_After_A_Reset_And_A_Reset_That_Returns_Are_Fine_But_A_Value_Carried_Into_A_Loop_Is_Not()
        => VerifyAnalyzerAsync(Regions.Members("""
            static int Fine(bool early)
            {
                using var arena = new Arena();
                var total = 0;
                for (var i = 0; i < 3; i++)
                {
                    var node = Node.New(arena, null, null);
                    total += node.Check();
                    arena.Reset();
                }

                var again = Node.New(arena, null, null);
                if (early)
                {
                    arena.Reset();
                    return total;
                }

                return total + again.Check();
            }

            static int Loop()
            {
                using var arena = new Arena();
                var kept = Node.New(arena, null, null);
                var total = 0;
                for (var i = 0; i < 3; i++)
                {
                    total += {|#0:kept|}.Check();
                    arena.Reset();
                }

                var seen = new List<Node>();
                seen.Add(Node.New(arena, null, null));
                arena.Reset();
                return total + seen.Count;          // fine: the list's count, not an arena object
            }
            """),
            AfterReset(0, "'kept'", "the arena 'arena' declared on line 42", "arena.Reset()", 48));

    [Fact]
    public Task An_Arena_Parameter_Reset_And_An_Arena_Released_Early() => VerifyAnalyzerAsync(Regions.Members("""
        static int Param([Borrowed] Arena arena)
        {
            var node = Node.New(arena, null, null);
            arena.Reset();
            return {|#0:node|}.Check();
        }

        static int Disposed()
        {
            Node node;
            var arena = new Arena();
            try
            {
                node = Node.New(arena, null, null);
            }
            finally
            {
                arena.Dispose();
            }

            return {|#1:node|}.Check();
        }
        """),
        AfterReset(0, "'node'", "the caller's arena", "arena.Reset()", 22),
        AfterReset(1, "'node'", "the arena 'arena' declared on line 29", "arena.Dispose()", 36));
}

public class PAT034_InvalidRegionAnnotationTests
{
    [Fact]
    public Task Annotations_Must_Name_A_Receiver_Or_Parameter() => VerifyAnalyzerAsync("""
        using Patina;

        [ArenaObject]
        sealed partial class Node
        {
            [return: RegionOf]
            static Node {|#0:A|}() => new Node();

            [return: RegionOf("missing")]
            Node {|#1:B|}() => new Node();

            static void C([StoredIn] Node {|#2:n|}) { }

            void D([StoredIn("n")] Node {|#3:n|}) { }
        }
        """,
        new DiagnosticResult("PAT034", DiagnosticSeverity.Error).WithLocation(0).WithArguments("[return: RegionOf] on static method 'A' names its receiver, and it has none; name a parameter: [return: RegionOf(nameof(arena))]"),
        new DiagnosticResult("PAT034", DiagnosticSeverity.Error).WithLocation(1).WithArguments("[return: RegionOf(\"missing\")] on 'B' names no parameter of it"),
        new DiagnosticResult("PAT034", DiagnosticSeverity.Error).WithLocation(2).WithArguments("[StoredIn] on 'n' names the receiver, and static method 'C' has none; name a parameter: [StoredIn(nameof(arena))]"),
        new DiagnosticResult("PAT034", DiagnosticSeverity.Error).WithLocation(3).WithArguments("[StoredIn(\"n\")] on 'n' names no other parameter of 'D'"));
}

public class ParallelBorrowTests
{
    [Fact]
    public Task Parallel_Lambdas_Borrow_Owned_Values_Only_For_The_Call() => VerifyAnalyzerAsync(Code.Members("""
        static void M(string path, int[] items)
        {
            var log = File.OpenWrite(path);
            Parallel.For(0, 4, i => log.WriteByte((byte)i));
            Parallel.ForEach(items, i => log.WriteByte((byte)i));
            Parallel.Invoke(() => log.WriteByte(1), () => log.WriteByte(2));
            log.Dispose();                                   // no PAT021: every lambda has finished
        }
        """));
}
