using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Ownership attributes Patina infers from the bodies of methods only this compilation calls (private and internal,
/// non-virtual, no interface): <c>[Owns]</c>, <c>[Borrowed]</c>, <c>[StoredIn]</c>, <c>[return: Owned]</c>,
/// <c>[return: RegionOf]</c> and <c>[return: This]</c>. A declared attribute always wins.
/// </summary>
public class InferenceTests
{
    [Fact]
    public Task Owns_Is_Inferred_From_A_Release() => VerifyAnalyzerAsync(Code.Members("""
        void Caller()
        {
            var s = File.OpenRead("p");
            Close(s);                       // moved: Close owns it now, so no PAT001 here
            {|PAT002:s|}.ReadByte();
        }

        void Close(Stream s) => s.Dispose(); // no PAT007: [Owns] is inferred

        internal void InternalClose(Stream s) => s.Dispose();

        void UsingIt(Stream s)
        {
            using var alias = s;
            alias.ReadByte();
        }

        void Handed(Stream s) => Close(s);  // passed on to an inferred owner: [Owns] too

        void Callers()
        {
            InternalClose(File.OpenRead("a"));
            UsingIt(File.OpenRead("b"));
            Handed(File.OpenRead("c"));
        }
        """));

    [Fact]
    public Task Owns_Is_Inferred_From_A_Store_In_An_Owns_Member() => VerifyAnalyzerAsync(Code.Members("") + """

        [Owned]
        sealed class Holder : IDisposable
        {
            [Owns] private Stream? _stream;

            public void Use() => Keep(File.OpenRead("p"));

            private void Keep(Stream stream) => Own.Replace(ref _stream, stream);

            public void Dispose() => _stream?.Dispose();
        }
        """);

    [Fact]
    public Task Constructors_And_Local_Functions_Are_Inferred() => VerifyAnalyzerAsync(Code.Members("""
        void Caller()
        {
            using var wrapper = new Wrapper(File.OpenRead("p"));    // the constructor keeps it: [Owns]

            Close(File.OpenRead("q"));

            void Close(Stream s) => s.Dispose();                    // a local function: [Owns]
        }
        """) + """

        [Owned]
        sealed class Wrapper : IDisposable
        {
            [Owns] private readonly Stream _stream;

            internal Wrapper(Stream stream) => _stream = stream;

            public void Dispose() => _stream.Dispose();
        }
        """);

    [Fact]
    public Task A_Parameter_Only_Read_Stays_Borrowed() => VerifyAnalyzerAsync(Code.Members("""
        void Caller()
        {
            var {|PAT001:s|} = File.OpenRead("p");
            Read(s);                         // a borrow: the caller still has to release it
        }

        int Read(Stream s) => s.ReadByte();
        """));

    [Fact]
    public Task Recursion_Reaches_A_Fixed_Point() => VerifyAnalyzerAsync(Code.Members("""
        void Caller()
        {
            Drain(File.OpenRead("p"), 3);    // Drain owns it: released at the bottom of the recursion

            var {|PAT001:kept|} = File.OpenRead("q");
            Count(kept, 3);                  // Count only reads it, recursion and all
        }

        void Drain(Stream s, int n)
        {
            if (n == 0)
            {
                s.Dispose();
                return;
            }

            Drain(s, n - 1);
        }

        int Count(Stream s, int n) => n == 0 ? s.ReadByte() : Count(s, n - 1);

        void Ping(Stream s, int n)
        {
            if (n == 0) s.Dispose();
            else Pong(s, n - 1);
        }

        void Pong(Stream s, int n) => Ping(s, n);

        void MutualCaller() => Pong(File.OpenRead("r"), 4);
        """));

    [Fact]
    public Task InternalsVisibleTo_Disables_Inference_For_Internal_Members() => VerifyAnalyzerAsync("""
        using System.IO;
        using System.Runtime.CompilerServices;

        [assembly: InternalsVisibleTo("Other")]

        class C
        {
            internal void {|PAT042:Close|}(Stream s) => {|PAT007:s|}.Dispose();   // another assembly may pass a borrow

            private void PrivateClose(Stream s) => s.Dispose();        // private: still inferred

            void M() => PrivateClose(File.OpenRead("p"));
        }
        """);

    [Fact]
    public Task A_Declared_Attribute_Wins_And_A_Contradiction_Is_Reported() => VerifyAnalyzerAsync(Code.Members("""
        void Declared([Borrowed] Stream s) => {|PAT007:s|}.Dispose();

        void Caller()
        {
            using var s = File.OpenRead("p");
            Declared(s);
        }
        """));

    [Fact]
    public Task The_Result_Is_Inferred_Owned_Or_Borrowed() => VerifyAnalyzerAsync(Code.Members("""
        static Stream s_current = Stream.Null;

        Stream Make() => File.OpenRead("p");                 // no factory name, but it hands over a new stream

        Stream MakeThroughALocal()
        {
            var s = File.OpenRead("p");
            s.ReadByte();
            return s;
        }

        static Stream Current() => s_current;                // static, which the convention would call owned

        void Caller()
        {
            var {|PAT001:a|} = Make();
            var {|PAT001:b|} = MakeThroughALocal();
            var c = Current();                                // a borrow: nothing to release
            c.ReadByte();
        }
        """));

    [Fact]
    public Task Returns_This_Is_Inferred_For_A_Class() => VerifyAnalyzerAsync(Code.Members("") + """

        [Owned]
        sealed class Builder : IDisposable
        {
            private string _url = "";

            private Builder Url(string url)
            {
                _url = url;
                return this;
            }

            public static void Use()
            {
                using var b = new Builder().Url("x");   // the owned temporary flows through Url
                b.Url("y");                             // a borrow of b: nothing new to release
            }

            public void Dispose() { }
        }
        """);

    [Fact]
    public Task Region_Facts_Are_Inferred() => VerifyAnalyzerAsync(Regions.Members("""
        static void Read(Node node) => node.Check();                          // [Borrowed]

        static void Link(Node parent, Node child) => parent.Left = child;      // [StoredIn(nameof(parent))]

        static void Attach(Holder holder, Node node) => holder.Node = node;    // a heap object: escapes, no attribute

        static void Stash(Node node) => s_node = node;                         // escapes: no attribute

        static Node Make(Arena arena) => Node.New(arena, null, null);          // [return: RegionOf(nameof(arena))]

        static int Walk(Node node) => node.Left is null ? 1 : Walk(node.Left); // recursive, and still [Borrowed]

        static void M()
        {
            using var arena = new Arena();
            var node = Make(arena);
            Read(node);
            Walk(node);
            Link(Make(arena), node);
            Attach(new Holder(), {|PAT032:node|});
            Stash({|PAT032:node|});
        }

        static Node Leak()
        {
            using var arena = new Arena();
            return {|PAT032:Make(arena)|};
        }
        """));
}
