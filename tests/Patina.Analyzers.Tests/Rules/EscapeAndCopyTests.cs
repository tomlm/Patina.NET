using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

public class PAT005_EscapeTests
{
    [Fact]
    public Task Producer_Added_To_Collection_Reports() => VerifyAnalyzerAsync(Code.Members("""
        List<Stream> _cache = new();

        void M(string path)
        {
            _cache.Add({|PAT005:File.OpenRead(path)|});
        }
        """));

    [Fact]
    public Task Local_Added_To_Collection_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string path, List<Stream> list, Dictionary<string, Stream> map)
        {
            var s = File.OpenRead(path);
            list.Add({|PAT005:s|});

            var t = File.OpenRead(path);
            map[path] = {|PAT005:t|};

            var u = File.OpenRead(path);
            var initialized = new List<Stream> { {|PAT005:u|} };
        }
        """));

    [Fact]
    public Task Store_To_Unowned_Field_Reports() => VerifyAnalyzerAsync(Code.Members("""
        [Owns] Stream? _owned; // makes C ownership-aware
        Stream? _borrowed;

        public void Dispose() => _owned?.Dispose();
        static Stream? s_shared;

        void M(string p)
        {
            var s = File.OpenRead(p);
            _borrowed = {|PAT005:s|};

            var t = File.OpenRead(p);
            s_shared = {|PAT005:t|};

            _borrowed = {|PAT005:new FileStream(p, FileMode.Open)|};
        }
        """));

    [Fact]
    public Task Fields_Of_Types_That_Have_Not_Opted_In_Are_Not_Judged() => VerifyAnalyzerAsync(Code.Members("""
        Stream? _field;
        System.Threading.CancellationTokenSource _cts = new();
        static Stream? s_shared;

        void M(string p)
        {
            var s = File.OpenRead(p);
            _field = s;
            _field = new FileStream(p, FileMode.Open);

            var t = File.OpenRead(p);
            s_shared = {|PAT005:t|};
        }
        """));

    [Fact]
    public Task Store_To_Owns_Field_Lends() => VerifyAnalyzerAsync(Code.Members("""
        [Owns] Stream? _owned;
        [Owns] Stream? Owned { get; set; }

        public void Dispose()
        {
            _owned?.Dispose();
            Owned?.Dispose();
        }

        // The object owns it now; the local is a borrow: usable, not releasable.
        Stream M(string p)
        {
            var s = File.OpenRead(p);
            _owned = s;
            s.ReadByte();
            return s;
        }

        void Released(string p)
        {
            var s = File.OpenRead(p);
            Owned = s;
            {|PAT023:s|}.Dispose();
        }

        void Fresh(string p)
        {
            Owned = File.OpenRead(p);
            _owned = new FileStream(p, FileMode.Open);
        }
        """));

    [Fact]
    public Task Field_Initializers() => VerifyAnalyzerAsync(Code.Members("""
        System.Threading.CancellationTokenSource _unowned = {|PAT005:new()|};
        [Owns] System.Threading.CancellationTokenSource _owned = new();
        [Owns] System.Threading.SemaphoreSlim Gate { get; } = new(1);
        public void Dispose() { _owned.Dispose(); Gate.Dispose(); }
        static readonly System.Threading.SemaphoreSlim s_lock = new(1);
        MemoryStream _untracked = new();
        """));

    [Fact]
    public Task Store_To_Array_Element_And_Property_Reports() => VerifyAnalyzerAsync(Code.Members("""
        [Owned] sealed class Holder : IDisposable { public Stream? Stream { get; set; } public void Dispose() { } }
        sealed class PlainHolder { public Stream? Stream { get; set; } }

        void M(string p, Stream[] slots, Holder holder)
        {
            var s = File.OpenRead(p);
            slots[0] = {|PAT005:s|};

            var t = File.OpenRead(p);
            holder.Stream = {|PAT005:t|};

            var h = new Holder { Stream = {|PAT005:File.OpenRead(p)|} };
            h.Dispose();

            var plain = new PlainHolder { Stream = File.OpenRead(p) };
        }
        """));

    [Fact]
    public Task Escaped_Or_Released_Values_Do_Not_Report() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, List<Stream> list)
        {
            var s = File.OpenRead(p);
            list.Add(Own.Escape(s));

            var t = File.OpenRead(p);
            t.Dispose();
            list.Add({|PAT002:t|});
        }
        """));

    [Fact]
    public Task Lambda_Keeping_A_Capture_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            Task.Run(() => {|PAT005:s|}.ReadByte());
        }

        void TheLambdaDisposesIt(string p)
        {
            var s = File.OpenRead(p);
            Task.Run(() => s.Dispose());
        }

        void Escaped(string p)
        {
            var s = File.OpenRead(p);
            Own.Escape(s);
            Task.Run(() => s.Dispose());
        }
        """));

    [Fact]
    public Task Boxing_An_Owned_Struct_Reports() => VerifyAnalyzerAsync(Code.Members("""
        [Owned]
        struct Handle : IDisposable
        {
            public static Handle Create() => default;
            public void Dispose() { }
        }

        void M()
        {
            var h = Handle.Create();
            object boxed = {|PAT005:h|};

            using var k = Handle.Create();
            k.Dispose();
        }
        """));
}

public class PAT009_GiveAwayUsingTests
{
    [Fact]
    public Task Returning_A_Using_Local_Reports() => VerifyAnalyzerAsync(Code.Members("""
        Stream Open(string p)
        {
            using var conn = File.OpenRead(p);
            return {|PAT009:conn|};
        }

        IEnumerable<Stream> Yielded(string p)
        {
            using var conn = File.OpenRead(p);
            yield return {|PAT009:conn|};
        }

        Stream Escaped(string p)
        {
            using var conn = File.OpenRead(p);
            return Own.Escape({|PAT009:conn|});
        }
        """));

    [Fact]
    public Task Storing_A_Using_Local_Reports() => VerifyAnalyzerAsync(Code.Members("""
        [Owns] Stream? _owned;

        public void Dispose() => _owned?.Dispose();

        void M(string p)
        {
            using var s = File.OpenRead(p);
            _owned = {|PAT009:s|};
        }

        void N(string p)
        {
            using var s = File.OpenRead(p);
            Sink({|PAT009:s|});
        }
        """));

    [Fact]
    public Task Giving_A_Using_Local_Away_With_Own_Give_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        [Owns] Stream? _owned;

        public void Dispose() => _owned?.Dispose();

        Stream Returned(string p)
        {
            using var conn = File.OpenRead(p);
            return Own.Give(conn);
        }

        void Stored(string p)
        {
            using var s = File.OpenRead(p);
            _owned = Own.Give(s);
        }

        void Passed(string p, bool urgent)
        {
            using var s = File.OpenRead(p);
            if (urgent)
            {
                Sink(Own.Give(s));
                return;
            }

            s.ReadByte();
        }

        StreamReader Wrapped(string p)
        {
            using var fs = File.OpenRead(p);
            var reader = new StreamReader(Own.Give(fs));
            return reader;
        }
        """));

    [Fact]
    public Task Wrapper_Owned_By_A_Using_In_The_Same_Scope_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        string M(string p)
        {
            using var fs = File.OpenRead(p);
            using var reader = new StreamReader(Own.Give(fs));
            return reader.ReadToEnd();
        }

        int Nested(string p)
        {
            using var fs = File.OpenRead(p);
            using var gz = new System.IO.Compression.GZipStream(new BufferedStream(Own.Give(fs)), System.IO.Compression.CompressionMode.Decompress);
            return gz.ReadByte();
        }

        string Statement(string p)
        {
            using (var fs = File.OpenRead(p))
            using (var reader = new StreamReader(Own.Give(fs)))
            {
                return reader.ReadToEnd();
            }
        }
        """));

    [Fact]
    public Task Wrapper_That_Outlives_The_Using_Reports() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Wrapper : IDisposable
        {
            [Owns] private readonly Stream _inner;

            public Wrapper([Owns] Stream inner) => _inner = inner;

            public void Dispose() => _inner.Dispose();
        }

        Wrapper M(string p)
        {
            using var fs = File.OpenRead(p);
            var wrapper = new Wrapper({|PAT009:fs|});
            return wrapper;
        }
        """));
}

public class PAT010_ImplicitCopyTests
{
    [Fact]
    public Task Alias_Assignment_Reports_And_Gives() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var a = File.OpenRead(p);
            var b = {|PAT010:a|};
            {|PAT002:a|}.ReadByte();
            b.Dispose();
        }
        """));

    [Fact]
    public Task Alias_Takes_Over_The_Obligation() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var a = File.OpenRead(p);
            var {|PAT001:b|} = {|PAT010:a|};
        }
        """));

    [Fact]
    public Task Passing_To_Owning_Parameter_Gives_Without_Report() => VerifyAnalyzerAsync(Code.Members("""
        string M(string p)
        {
            var s = File.OpenRead(p);
            Sink(s);
            {|PAT002:s|}.ReadByte();

            var t = File.OpenRead(p);
            using var reader = new StreamReader(t);

            var u = File.OpenRead(p);
            using var closing = new StreamReader(u, Encoding.UTF8, true, 1024, leaveOpen: false);
            return reader.ReadToEnd();
        }
        """));

    [Fact]
    public Task Explicit_Gives_Do_Not_Report() => VerifyAnalyzerAsync(Code.Members("""
        [Owns] Stream? _owned;

        public void Dispose() => _owned?.Dispose();

        Stream M(string p, bool c)
        {
            var s = File.OpenRead(p);
            Sink(Own.Give(s));

            var t = File.OpenRead(p);
            var u = Own.Give(t);
            _owned = u;

            var leaveOpen = File.OpenRead(p);
            using (var reader = new StreamReader(leaveOpen, Encoding.UTF8, true, 1024, leaveOpen: true))
            {
                reader.ReadToEnd();
            }

            leaveOpen.Dispose();
            var r = File.OpenRead(p);
            return r;
        }
        """));

    [Fact]
    public Task Copying_A_Borrow_Does_Not_Report() => VerifyAnalyzerAsync(Code.Members("""
        void M(Stream borrowed, string p)
        {
            var copy = borrowed;
            copy.ReadByte();

            var s = File.OpenRead(p);
            Own.Forget(s);
            var alias = s;
        }
        """));
}

public class PAT012_GiveInLoopTests
{
    [Fact]
    public Task Give_Repeated_By_Loop_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            do
            {
                Sink(Own.Give({|PAT012:s|}));
            }
            while (Flag());
        }
        """));

    [Fact]
    public Task Implicit_Give_In_Foreach_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, int[] items)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            foreach (var item in items)
            {
                Sink({|PAT012:s|});
            }
        }
        """));

    [Fact]
    public Task Loops_That_Do_Not_Repeat_The_Give_Are_Clean() => VerifyAnalyzerAsync(Code.Members("""
        void AssignedInside(string p)
        {
            while (Flag())
            {
                var s = File.OpenRead(p);
                Sink(Own.Give(s));
            }
        }

        void ReassignedAfterGive(string p)
        {
            var s = File.OpenRead(p);
            while (Flag())
            {
                Sink(Own.Give(s));
                s = File.OpenRead(p);
            }

            s.Dispose();
        }

        void BreakAfterGive(string p)
        {
            var s = File.OpenRead(p);
            while (true)
            {
                if (Flag())
                {
                    Sink(Own.Give(s));
                    break;
                }
            }
        }
        """));
}
