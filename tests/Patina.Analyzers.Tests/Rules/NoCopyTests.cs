using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>PAT026: non-copyable ([Owned]) types used as type arguments of generics that may copy them.</summary>
public class PAT026_OwnedTypeInCopyingGenericTests
{
    /// <summary>Test members plus an owned struct, an owned class, and a disposable that is tracked but not [Owned].</summary>
    private static string Types(string members) => Code.Members(members) + """

        [Owned]
        public struct Handle<T> : IDisposable
        {
            public T Value;

            public void Dispose() { }
        }

        [Owned]
        public sealed class Session : IDisposable
        {
            public void Dispose() { }
        }

        public sealed class Plain : IDisposable
        {
            public void Dispose() { }
        }

        public delegate void RefAction<T>(ref T state);

        public delegate void InAction<T>(in T state);

        public sealed class NoCopyList<[NoCopy] T>
        {
            private T _last = default!;

            public void Add([Owns] T item) => _last = Own.Escape(item);
        }

        public static class Helpers
        {
            public static void Zero<TState>(ref TState state, RefAction<TState> body) => body(ref state);

            public static void Read<TState>(in TState state, InAction<TState> body) => body(in state);

            public static bool TryGet<TValue>(out TValue value) { value = default!; return false; }

            public static T Identity<T>(T value) => value;
        }
        """;

    [Fact]
    public Task Creating_A_Copying_Collection_Of_A_Non_Copyable_Type() => VerifyAnalyzerAsync(Types("""
        void M()
        {
            var leases = new {|PAT026:List<Handle<int>>|}();
            var sessions = new {|PAT026:Dictionary<string, Session>|}();
            var queue = new {|PAT026:Queue<Session>|}();
            var nested = new List<{|PAT026:List<Session>|}>();
            var array = new {|PAT026:List<Session>|}[4];
        }
        """));

    [Fact]
    public Task A_Container_That_Lends_Memory_Holds_T_Without_Copying_It() => VerifyAnalyzerAsync("""
        using System;
        using System.Buffers;
        using Patina;

        // Memory<T>, ReadOnlyMemory<T> and IMemoryOwner<T> are borrows, like Span<T>: they never duplicate an element. A
        // copy out of one goes through .Span[i], which is PAT010. So a [NoCopy] container may lend them (#6).
        [Owned]
        public struct Inner<[NoCopy] T> : IDisposable
        {
            private T[] _items;

            public Inner(int n) => _items = new T[n];

            public Memory<T> Memory => _items;

            public ReadOnlyMemory<T> ReadOnly => _items;

            public void Dispose() { }
        }

        [Owned]
        public struct Outer<[NoCopy] T> : IDisposable
            where T : IDisposable?
        {
            [Owns] private Inner<T> _items;

            public Outer(int n) { _items = new Inner<T>(n); }

            public void Dispose() { _items.Dispose(); }
        }
        """);

    [Fact]
    public Task Declarations_Of_A_Copying_Generic() => VerifyAnalyzerAsync(Types("""
        private readonly {|PAT026:List<Handle<int>>|} _leases = new();

        {|PAT026:IReadOnlyList<Session>|} Sessions { get; } = [];

        {|PAT026:IEnumerable<Session>|} Find({|PAT026:Func<Session, bool>|} match) => [];

        void Locals()
        {
            {|PAT026:List<Handle<int>>|} explicitType = new();
            {|PAT026:Action<Handle<int>>|} callback = _ => { };
            int Local({|PAT026:HashSet<Session>|} set) => set.Count;
        }
        """));

    [Fact]
    public Task Message_Names_The_Type_And_The_Generic() => VerifyAnalyzerAsync(
        Types("""
            void M()
            {
                var leases = new {|#0:List<Handle<int>>|}();
            }
            """),
        Diagnostic("PAT026").WithLocation(0).WithArguments("Handle<int>", "non-copyable ([Owned])", "List<T>", "T"));

    [Fact]
    public Task Generic_Methods_With_Explicit_Or_Inferred_Type_Arguments() => VerifyAnalyzerAsync(Types("""
        void M([Owns] Handle<int> lease)
        {
            var empty = Array.{|PAT026:Empty<Session>|}();
            var copies = Enumerable.{|PAT026:Repeat|}(lease, 3);
        }

        Session Same([Owns] Session session) => Helpers.{|PAT026:Identity|}(session);
        """).Replace("using System;", "using System;\nusing System.Linq;"));

    [Fact]
    public Task NoCopy_Type_Parameter_Forwarded_To_A_Copying_Generic() => VerifyAnalyzerAsync(
        Types("""
            sealed class Slots<[NoCopy] T>
            {
                private readonly {|#0:List<T>|} _copying = new();
                private readonly NoCopyList<T> _moving = new();
            }
            """),
        Diagnostic("PAT026").WithLocation(0).WithArguments("T", "[NoCopy] (it may be non-copyable)", "List<T>", "T"));

    [Fact]
    public Task By_Reference_Only_Generics_Are_Quiet() => VerifyAnalyzerAsync(Types("""
        void Zeroed()
        {
            var lease = new Handle<int>();
            Helpers.Zero(ref lease, static (ref Handle<int> state) => state.Value = 0);
            RefAction<Handle<int>> reset = static (ref Handle<int> state) => state.Value = 0;
            reset(ref lease);
            Helpers.Read(in lease, static (in Handle<int> state) => Console.WriteLine(state.Value));
            lease.Dispose();
        }

        void Out()
        {
            if (Helpers.TryGet(out Session? session))
            {
                session.Dispose();
            }
        }
        """));

    [Fact]
    public Task NoCopy_Generics_Are_Quiet() => VerifyAnalyzerAsync(Types("""
        void Spans(Span<Handle<int>> slots, ReadOnlySpan<Session> sessions)
        {
            slots[0].Value = sessions.Length;
        }

        void Collection()
        {
            var list = new NoCopyList<Handle<int>>();
            list.Add(new Handle<int>());
        }

        void OwnHelpers()
        {
            var lease = new Handle<int>();
            var given = Own.Give(lease);
            var explicitGive = Own.Give<Handle<int>>(given);
            explicitGive.Dispose();
        }

        async Task<Session> OpenAsync()
        {
            await Task.Yield();
            return new Session();
        }

        ValueTask<Handle<int>> RentAsync() => ValueTask.FromResult(new Handle<int>());

        Task<Session> Ready() => Task.FromResult(new Session());

        void Channels()
        {
            var channel = System.Threading.Channels.Channel.CreateUnbounded<Session>();
            channel.Writer.TryWrite(new Session());
        }
        """));

    [Fact]
    public Task Copyable_And_Merely_Disposable_Types_Are_Quiet() => VerifyAnalyzerAsync(Types("""
        private readonly Dictionary<string, Stream> _streams = new();

        void M()
        {
            var numbers = new List<int>();
            var names = new List<string>();
            var plain = new List<Plain>();
            var spans = new List<Memory<byte>>();
            var pairs = new Dictionary<string, List<int>>();
            numbers.Add(names.Count + plain.Count + spans.Count + pairs.Count);
        }
        """));

    [Fact]
    public Task A_Manifest_Marks_A_Library_Generic_NoCopy() => VerifyAnalyzerAsync(
        Types("""
            void M()
            {
                var ring = new Ring<Handle<int>>();
                var copies = new {|PAT026:Copies<Handle<int>>|}();
                var direct = Factory.{|PAT026:Copy|}(new Handle<int>());
                var passed = Factory.Pass(new Handle<int>());
                passed.Dispose();
            }
            """) + """

            public sealed class Ring<T> { }

            public sealed class Copies<T> { }

            public static class Factory
            {
                public static T Pass<T>(T value) => value;

                public static T Copy<T>(T value) => value;
            }
            """,
        test => test.TestState.AdditionalFiles.Add(("nocopy.patina.txt", """
            T:Ring`1 nocopy=true
            M:Factory.Pass``1 nocopy=true
            """)));

    [Fact]
    public Task Mentions_That_Create_No_Value_Are_Quiet() => VerifyAnalyzerAsync(Types("""
        void M(object value)
        {
            var type = typeof(List<Session>);
            var isList = value is List<Session>;
            var name = nameof(List<Session>);
        }
        """));
}
