using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

public class PAT006_OwnedFieldTests
{
    private const string Usings = """
        using System;
        using System.IO;
        using System.Threading.Tasks;
        using Patina;

        """;

    [Fact]
    public Task Zero_Owned_Fields_Are_Not_Judged() => VerifyAnalyzerAsync(Usings + """
        sealed class Plain : IDisposable
        {
            private readonly Stream _a = Stream.Null;
            private readonly Stream _b = Stream.Null;
            public void Dispose() => _a.Dispose();
        }
        """);

    [Fact]
    public Task One_Owned_Field() => VerifyAnalyzerAsync(Usings + """
        sealed class Released : IDisposable
        {
            [Owns] private readonly Stream _s;
            public Released([Owns] Stream s) { _s = s; }
            public void Dispose() => _s.Dispose();
        }

        sealed class Forgotten : IDisposable
        {
            [Owns] private readonly Stream {|PAT006:_s|};
            public Forgotten([Owns] Stream s) { _s = s; }
            public void Dispose() { }
        }
        """);

    [Fact]
    public Task Many_Owned_Fields() => VerifyAnalyzerAsync(Usings + """
        sealed class AllReleased : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? _b;
            [Owns] private StreamReader? _c;
            [Owns] public Stream? D { get; set; }

            public void Dispose()
            {
                _a?.Dispose();
                if (_b != null) _b.Close();
                _c?.Dispose();
                D?.Dispose();
            }
        }

        sealed class SomeForgotten : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? {|PAT006:_b|};
            [Owns] public Stream? {|PAT006:C|} { get; set; }

            public void Dispose() => _a?.Dispose();
        }
        """);

    [Fact]
    public Task No_Dispose_Method() => VerifyAnalyzerAsync(Usings + """
        sealed class Holder
        {
            [Owns] private Stream? {|PAT006:_s|};
        }
        """);

    [Fact]
    public Task Conditional_Disposal() => VerifyAnalyzerAsync(Usings + """
        sealed class Flagged : IDisposable
        {
            [Owns] private Stream? {|PAT006:_s|};
            private bool _flag;
            public void Dispose()
            {
                if (_flag) _s?.Dispose();
            }
        }

        sealed class EarlyReturn : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? {|PAT006:_b|};
            private bool _disposed;
            private bool _flag;
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _a?.Dispose();
                if (_flag) return;
                _b?.Dispose();
            }
        }

        sealed class Nulled : IDisposable
        {
            [Owns] private Stream? {|PAT006:_s|};
            public void Dispose() => _s = null;
        }

        sealed class Taken : IDisposable
        {
            [Owns] private Stream? _s;
            public void Dispose() => Own.Take(ref _s)?.Dispose();
        }
        """);

    [Fact]
    public Task Dispose_Bool_Pattern() => VerifyAnalyzerAsync(Usings + """
        class Resource : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? {|PAT006:_b|};

            public void Dispose()
            {
                Dispose(true);
                GC.SuppressFinalize(this);
            }

            protected virtual void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _a?.Dispose();
                }
            }
        }
        """);

    [Fact]
    public Task Inheritance_From_Disposable_Base() => VerifyAnalyzerAsync(Usings + """
        class Base : IDisposable
        {
            public void Dispose()
            {
                Dispose(true);
                GC.SuppressFinalize(this);
            }

            protected virtual void Dispose(bool disposing) { }
        }

        sealed class Derived : Base
        {
            [Owns] private Stream? _s;

            protected override void Dispose(bool disposing)
            {
                if (!disposing)
                {
                    base.Dispose(disposing);
                    return;
                }

                _s?.Dispose();
                base.Dispose(disposing);
            }
        }

        sealed class DerivedWithoutOverride : Base
        {
            [Owns] private Stream? {|PAT006:_s|};
        }
        """);

    [Fact]
    public Task Helpers_DisposeAsync_And_Explicit_Implementations() => VerifyAnalyzerAsync(Usings + """
        sealed class ViaHelper : IDisposable
        {
            [Owns] private Stream? _s;
            public void Dispose() => Cleanup();
            private void Cleanup() => _s?.Dispose();
        }

        sealed class Async : IAsyncDisposable
        {
            [Owns] private Stream? _s;
            public async ValueTask DisposeAsync()
            {
                if (_s is not null)
                {
                    await _s.DisposeAsync();
                }
            }
        }

        sealed class Both : IDisposable, IAsyncDisposable
        {
            [Owns] private Stream? {|PAT006:_s|};
            public void Dispose() => _s?.Dispose();
            public ValueTask DisposeAsync() => default;
        }

        sealed class Explicit : IDisposable
        {
            [Owns] private Stream? _s;
            void IDisposable.Dispose() => _s?.Dispose();
        }

        sealed class Closable
        {
            [Owns] private Stream? _s;
            [Releases] public void Close() => _s?.Dispose();
        }
        """);

    [Fact]
    public Task Double_Release_In_Dispose_Reports_PAT004() => VerifyAnalyzerAsync(Usings + """
        sealed class Twice : IDisposable
        {
            [Owns] private Stream _s = Stream.Null;
            public void Dispose()
            {
                _s.Dispose();
                {|PAT004:_s|}.Dispose();
            }
        }
        """);
}

public class PAT007_BorrowedReleaseTests
{
    [Fact]
    public Task Releasing_A_Borrowed_Parameter_Reports() => VerifyAnalyzerAsync(Code.Members("""
        // Virtual: callers outside this compilation may pass a borrow, so nothing is inferred.
        public virtual void Close(Stream s) => {|PAT007:s|}.Dispose();

        public virtual void MaybeClose(Stream? s) => {|PAT007:s|}?.Dispose();

        // Declared borrowed: the declaration wins over what the body implies, and the body contradicts it.
        void Declared([Borrowed] Stream s) => {|PAT007:s|}.Dispose();

        void Owned([Owns] Stream s) => s.Dispose();

        [Releases(nameof(s))]
        void Releases(Stream s) => s.Dispose();
        """));

    [Fact]
    public Task Lambdas_Untracked_Types_And_Using_Are_Not_Reported() => VerifyAnalyzerAsync(Code.Members("""
        void M(List<Stream> streams, IDisposable disposable, Stream borrowed, byte[] buffer)
        {
            streams.ForEach(s => s.Dispose());
            disposable.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
            using (borrowed)
            {
            }
        }
        """));

    [Fact]
    public Task Releasing_A_Borrowed_Field_Reports() => VerifyAnalyzerAsync("""
        using System;
        using System.IO;
        using Patina;

        [Owned]
        sealed class Aware : IDisposable
        {
            [Owns] private readonly Stream _owned = Stream.Null;
            private readonly Stream _log = Stream.Null;
            public void Dispose()
            {
                _owned.Dispose();
                {|PAT007:_log|}.Dispose();
            }
        }

        sealed class Unaware : IDisposable
        {
            [Borrowed] private readonly Stream _shared = Stream.Null;
            private readonly Stream _mine = Stream.Null;
            public void Dispose()
            {
                _mine.Dispose();
                {|PAT007:_shared|}.Dispose();
            }
        }
        """);
}

public class PAT008_OwnershipDiscardedTests
{
    [Fact]
    public Task Ignored_Results_Report() => VerifyAnalyzerAsync(Code.Members("""
        async Task M(string p, HttpClient client)
        {
            {|PAT008:File.OpenRead(p)|};
            _ = {|PAT008:File.OpenRead(p)|};
            {|PAT008:await client.GetAsync(p)|};
            {|PAT008:new System.Threading.Timer(_ => { }, null, 0, 1000)|};
            Action a = () => {|PAT008:File.OpenRead(p)|};
        }
        """));

    [Fact]
    public Task Temporaries_And_Borrowed_Arguments_Report() => VerifyAnalyzerAsync(Code.Members("""
        string M(string p)
        {
            {|PAT008:File.OpenRead(p)|}.ReadByte();
            var length = {|PAT008:File.OpenRead(p)|}.Length;
            Borrow({|PAT008:File.OpenRead(p)|});
            return {|PAT008:new StreamReader(File.OpenRead(p))|}.ReadToEnd();
        }
        """));

    [Fact]
    public Task Kept_Or_Transferred_Results_Are_Clean() => VerifyAnalyzerAsync(Code.Members("""
        Stream M(string p)
        {
            using var a = File.OpenRead(p);
            using (File.OpenRead(p))
            {
            }

            File.OpenRead(p).Dispose();
            Sink(File.OpenRead(p));
            Own.Forget(File.OpenRead(p));
            _ = Task.FromResult(File.OpenRead(p));
            Func<Stream> factory = () => File.OpenRead(p);
            using var reader = new StreamReader(File.OpenRead(p));
            return File.OpenRead(p);
        }
        """));
}

public class OwnsWhenTests
{
    private const string Registry = """
        sealed class Registry
        {
            public bool TryAdd([OwnsWhen(true)] Stream s) => true;
            public bool TryReject([OwnsWhen(false)] Stream s) => false;
            public bool TryOwnBoth([OwnsWhen(true)] Stream a, [OwnsWhen(true)] Stream b) => true;
        }

        """;

    [Fact]
    public Task Failure_Branch_Keeps_Ownership() => VerifyAnalyzerAsync(Code.Members(Registry + """
        void Released(Registry r, string p)
        {
            var s = File.OpenRead(p);
            if (!r.TryAdd(s))
            {
                s.Dispose();
            }
        }

        void Leaky(Registry r, string p)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            if (!r.TryAdd(s))
            {
                return;
            }
        }

        void UseAfterTransfer(Registry r, string p)
        {
            var s = File.OpenRead(p);
            if (r.TryAdd(s))
            {
                {|PAT002:s|}.ReadByte();
            }
            else
            {
                s.Dispose();
            }
        }

        void Indirect(Registry r, string p)
        {
            var s = File.OpenRead(p);
            var added = r.TryAdd(s);
        }

        void FalseMeansOwned(Registry r, string p)
        {
            var s = File.OpenRead(p);
            if (r.TryReject(s))
            {
                s.Dispose(); // returned true: still ours
            }
        }

        void EveryOwnsWhenArgumentIsGiven(Registry r, string p)
        {
            var a = File.OpenRead(p);
            var b = File.OpenRead(p);
            if (!r.TryOwnBoth(a, b))
            {
                a.Dispose();
                b.Dispose();
            }
        }

        void Releasing_An_OwnsWhen_Parameter_Is_Not_A_Borrow_Violation([OwnsWhen(true)] Stream s)
        {
            s.Dispose();
        }
        """));
}

public class TopLevelStatementTests
{
    [Fact]
    public Task Top_Level_Statements_Are_Analyzed()
        => VerifyAnalyzerAsync(
            """
            var {|PAT001:s|} = System.IO.File.OpenRead("data.bin");
            s.ReadByte();
            """,
            test => test.TestState.OutputKind = OutputKind.ConsoleApplication);
}
