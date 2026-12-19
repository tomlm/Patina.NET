using System.Threading.Tasks;
using Patina.CodeFixes.Infrastructure;

namespace Patina.CodeFixes.Tests;

public class LeakFixerTests
{
    private const string Header = """
        using System;
        using System.IO;
        using System.Runtime.InteropServices;
        using Patina;

        class C
        {
            static void Sink([Owns] Stream s) => s.Dispose();

        """;

    private const string Footer = """

        }
        """;

    [Fact]
    public Task Add_Using() => VerifyFix<LeakFixer>.RunAsync(
        Header + """
            void M(string path)
            {
                var {|PAT001:s|} = File.OpenRead(path);
                if (s.Length == 0) return;
                s.Dispose();
            }
        """ + Footer,
        Header + """
            void M(string path)
            {
                using var s = File.OpenRead(path);
                if (s.Length == 0) return;
                s.Dispose();
            }
        """ + Footer,
        EquivalenceKeys.AddUsing);

    [Fact]
    public Task Add_Using_Fix_All() => VerifyFix<LeakFixer>.RunAsync(
        Header + """
            void M(string a, string b)
            {
                var {|PAT001:s|} = File.OpenRead(a);
                var {|PAT001:t|} = File.OpenRead(b);
                s.CopyTo(t);
            }
        """ + Footer,
        Header + """
            void M(string a, string b)
            {
                using var s = File.OpenRead(a);
                using var t = File.OpenRead(b);
                s.CopyTo(t);
            }
        """ + Footer,
        EquivalenceKeys.AddUsing);

    [Fact]
    public Task Add_Using_Is_Not_Offered_When_The_Value_Is_Handed_Off() => VerifyFix<LeakFixer>.NotOfferedAsync(
        Header + """
            void M(string path, bool c)
            {
                var {|PAT001:s|} = File.OpenRead(path);
                if (c) Sink(s);
            }
        """ + Footer,
        EquivalenceKeys.AddUsing);

    [Fact]
    public Task Add_Using_Is_Offered_When_The_Value_Is_Given_With_Own_Give() => VerifyFix<LeakFixer>.RunAsync(
        Header + """
            void M(string path, bool c)
            {
                var {|PAT001:s|} = File.OpenRead(path);
                if (c) Sink(Own.Give(s));
            }
        """ + Footer,
        Header + """
            void M(string path, bool c)
            {
                using var s = File.OpenRead(path);
                if (c) Sink(Own.Give(s));
            }
        """ + Footer,
        EquivalenceKeys.AddUsing);

    [Fact]
    public Task Wrap_In_Try_Finally_Keeps_Own_Give() => VerifyFix<LeakFixer>.RunAsync(
        Header + """
            int M(string path, bool c)
            {
                var {|PAT001:s|} = File.OpenRead(path);
                if (c)
                {
                    Sink(Own.Give(s));
                    return 0;
                }

                return s.ReadByte();
            }
        """ + Footer,
        Header + """
            int M(string path, bool c)
            {
                var s = File.OpenRead(path);
                try
                {
                    if (c)
                    {
                        Sink(Own.Give(s));
                        return 0;
                    }

                    return s.ReadByte();
                }
                finally
                {
                    s?.Dispose();
                }
            }
        """ + Footer,
        EquivalenceKeys.TryFinally);

    [Fact]
    public Task Wrap_In_Try_Finally_Gives_Hand_Offs_Releases_And_Returns() => VerifyFix<LeakFixer>.RunAsync(
        Header + """
            Stream M(string path, int k)
            {
                Stream {|PAT001:s|} = File.OpenRead(path);
                if (k == 0)
                {
                    Sink(s);
                    return Stream.Null;
                }

                if (k == 1)
                {
                    s.Dispose();
                    return Stream.Null;
                }

                if (k == 2)
                {
                    return s;
                }

                s.ReadByte();
                return Stream.Null;
            }
        """ + Footer,
        Header + """
            Stream M(string path, int k)
            {
                Stream s = File.OpenRead(path);
                try
                {
                    if (k == 0)
                    {
                        Sink(Own.Give(s));
                        return Stream.Null;
                    }

                    if (k == 1)
                    {
                        Own.Give(s).Dispose();
                        return Stream.Null;
                    }

                    if (k == 2)
                    {
                        return Own.Give(s);
                    }

                    s.ReadByte();
                    return Stream.Null;
                }
                finally
                {
                    s?.Dispose();
                }
            }
        """ + Footer,
        EquivalenceKeys.TryFinally);

    // A value that leaves through an expression ('c ? s : other', 'other ?? s', '(s, 1)') is not borrowed: disposing it
    // in a finally, or declaring it 'using', would hand the caller a disposed value.
    [Theory]
    [InlineData("flag ? s : other", EquivalenceKeys.TryFinally)]
    [InlineData("flag ? s : other", EquivalenceKeys.AddUsing)]
    [InlineData("other ?? s", EquivalenceKeys.TryFinally)]
    [InlineData("other ?? s", EquivalenceKeys.AddUsing)]
    [InlineData("(s, 1)", EquivalenceKeys.TryFinally)]
    [InlineData("(s, 1)", EquivalenceKeys.AddUsing)]
    public Task Not_Offered_When_The_Value_Is_Returned_Through_An_Expression(string returned, string equivalenceKey)
        => VerifyFix<LeakFixer>.NotOfferedAsync(
            Header + $$"""
                object? M(string path, Stream? other, bool flag)
                {
                    var {|PAT001:s|} = File.OpenRead(path);
                    if (path.Length == 0) return null;
                    return {{returned}};
                }
            """ + Footer,
            equivalenceKey);

    private const string TopLevelFooter = """

        static class K
        {
            public static void Sink([Owns] Stream s) => s.Dispose();
        }
        """;

    [Fact]
    public Task Add_Using_To_A_Top_Level_Local() => VerifyFix<LeakFixer>.RunAsync(
        """
        using System.IO;
        using Patina;

        var {|PAT001:s|} = File.OpenRead("a");
        if (args.Length > 1) return;
        s.ReadByte();
        s.Dispose();
        """ + TopLevelFooter,
        """
        using System.IO;
        using Patina;

        using var s = File.OpenRead("a");
        if (args.Length > 1) return;
        s.ReadByte();
        s.Dispose();
        """ + TopLevelFooter,
        EquivalenceKeys.AddUsing,
        test => test.TestState.OutputKind = Microsoft.CodeAnalysis.OutputKind.ConsoleApplication);

    [Fact]
    public Task Add_Using_Is_Not_Offered_For_A_Top_Level_Local_Written_Later() => VerifyFix<LeakFixer>.NotOfferedAsync(
        """
        using System.IO;
        using Patina;

        var {|PAT001:s|} = File.OpenRead("a");
        if (args.Length > 1) return;
        s.Dispose();
        s = File.OpenRead("b");
        s.Dispose();
        """ + TopLevelFooter,
        EquivalenceKeys.AddUsing,
        test => test.TestState.OutputKind = Microsoft.CodeAnalysis.OutputKind.ConsoleApplication);

    [Fact]
    public Task Add_Using_Is_Not_Offered_For_A_Top_Level_Local_Handed_Off_Later() => VerifyFix<LeakFixer>.NotOfferedAsync(
        """
        using System.IO;
        using Patina;

        var {|PAT001:s|} = File.OpenRead("a");
        if (args.Length > 0) K.Sink(s);
        """ + TopLevelFooter,
        EquivalenceKeys.AddUsing,
        test => test.TestState.OutputKind = Microsoft.CodeAnalysis.OutputKind.ConsoleApplication);

    [Fact]
    public Task Forget_Marks_A_Deliberate_Leak() => VerifyFix<LeakFixer>.RunAsync(
        Header + """
            void M()
            {
                var {|PAT001:handle|} = Marshal.AllocHGlobal(16);
                Console.WriteLine(handle);
            }
        """ + Footer,
        Header + """
            void M()
            {
                var handle = Marshal.AllocHGlobal(16);
                Own.Forget(handle);
                Console.WriteLine(handle);
            }
        """ + Footer,
        EquivalenceKeys.Forget);

    [Fact]
    public Task Forget_Adds_The_Patina_Using() => VerifyFix<LeakFixer>.RunAsync(
        """
        using System.Runtime.InteropServices;

        class C
        {
            void M()
            {
                var {|PAT001:handle|} = Marshal.AllocHGlobal(16);
            }
        }
        """,
        """
        using System.Runtime.InteropServices;
        using Patina;

        class C
        {
            void M()
            {
                var handle = Marshal.AllocHGlobal(16);
                Own.Forget(handle);
            }
        }
        """,
        EquivalenceKeys.Forget);
}

public class DoubleReleaseFixerTests
{
    [Fact]
    public Task Removes_A_Definite_Second_Release() => VerifyFix<RemoveReleaseFixer>.RunAsync(
        """
        using System.Buffers;

        class C
        {
            void M()
            {
                var arr = ArrayPool<int>.Shared.Rent(16);
                ArrayPool<int>.Shared.Return(arr);
                // returned twice
                ArrayPool<int>.Shared.Return({|PAT004:arr|});
            }
        }
        """,
        """
        using System.Buffers;

        class C
        {
            void M()
            {
                var arr = ArrayPool<int>.Shared.Rent(16);
                ArrayPool<int>.Shared.Return(arr);
            }
        }
        """,
        EquivalenceKeys.RemoveRelease);

    [Fact]
    public Task Not_Offered_When_Only_Some_Paths_Released() => VerifyFix<RemoveReleaseFixer>.NotOfferedAsync(
        """
        using System.Buffers;

        class C
        {
            void M(bool flag)
            {
                var arr = ArrayPool<int>.Shared.Rent(16);
                if (flag) ArrayPool<int>.Shared.Return(arr);
                ArrayPool<int>.Shared.Return({|PAT004:arr|});
            }
        }
        """,
        EquivalenceKeys.RemoveRelease);
}

public class EscapeFixerTests
{
    [Fact]
    public Task Marks_The_Destination_Field_Owns() => VerifyFix<EscapeFixer>.RunAsync(
        """
        using System;
        using System.IO;
        using Patina;

        sealed class Holder : IDisposable
        {
            [Owns] private Stream? _owned;
            private Stream? _cache;

            public void Load(string path)
            {
                var s = File.OpenRead(path);
                _cache = {|PAT005:s|};
            }

            public void Dispose()
            {
                _owned?.Dispose();
                {|PAT007:_cache|}?.Dispose();
            }
        }
        """,
        """
        using System;
        using System.IO;
        using Patina;

        sealed class Holder : IDisposable
        {
            [Owns] private Stream? _owned;
            [Owns] private Stream? _cache;

            public void Load(string path)
            {
                var s = File.OpenRead(path);
                _cache = s;
            }

            public void Dispose()
            {
                _owned?.Dispose();
                _cache?.Dispose();
            }
        }
        """,
        EquivalenceKeys.MarkOwns);

    [Fact]
    public Task Marks_A_Collection_Of_Disposables_Owns() => VerifyFix<EscapeFixer>.RunAsync(
        """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using Patina;

        sealed class Registry : IDisposable
        {
            private readonly Dictionary<string, Stream> _byName = new();
            private readonly List<Stream> _all = new();

            public Stream Open(string path)
            {
                var s = File.OpenRead(path);
                _byName[path] = {|PAT005:s|};
                s.ReadByte();
                return s;
            }

            public void Add(string path) => _all.Add({|PAT005:File.OpenRead(path)|});

            public void Dispose()
            {
                foreach (var s in _byName.Values) s.Dispose();
                _all.ForEach(s => s.Dispose());
            }
        }
        """,
        """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using Patina;

        sealed class Registry : IDisposable
        {
            [Owns] private readonly Dictionary<string, Stream> _byName = new();
            [Owns] private readonly List<Stream> _all = new();

            public Stream Open(string path)
            {
                var s = File.OpenRead(path);
                _byName[path] = s;
                s.ReadByte();
                return s;
            }

            public void Add(string path) => _all.Add(File.OpenRead(path));

            public void Dispose()
            {
                foreach (var s in _byName.Values) s.Dispose();
                _all.ForEach(s => s.Dispose());
            }
        }
        """,
        EquivalenceKeys.MarkOwns);

    [Fact]
    public Task Escapes_A_Local_Before_A_Collection_Add_Or_Lambda() => VerifyFix<EscapeFixer>.RunAsync(
        """
        using System.Collections.Generic;
        using System.IO;
        using System.Threading.Tasks;

        class C
        {
            void M(string path, List<Stream> list)
            {
                var s = File.OpenRead(path);
                list.Add({|PAT005:s|});

                var t = File.OpenRead(path);
                Task.Run(() => {|PAT005:t|}.ReadByte());
            }
        }
        """,
        """
        using System.Collections.Generic;
        using System.IO;
        using System.Threading.Tasks;
        using Patina;

        class C
        {
            void M(string path, List<Stream> list)
            {
                var s = File.OpenRead(path);
                list.Add(Own.Escape(s));

                var t = File.OpenRead(path);
                Own.Escape(t);
                Task.Run(() => t.ReadByte());
            }
        }
        """,
        EquivalenceKeys.Escape);
}

public class DisposeFixerTests
{
    [Fact]
    public Task Adds_Missing_Releases_To_Dispose() => VerifyFix<DisposeFixer>.RunAsync(
        """
        using System;
        using System.IO;
        using Patina;

        sealed class Holder : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? {|PAT006:_b|};
            [Owns] private Stream? {|PAT006:_c|};

            public void Dispose()
            {
                _a?.Dispose();
            }
        }
        """,
        """
        using System;
        using System.IO;
        using Patina;

        sealed class Holder : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? _b;
            [Owns] private Stream? _c;

            public void Dispose()
            {
                _a?.Dispose();
                _b?.Dispose();
                _c?.Dispose();
            }
        }
        """,
        EquivalenceKeys.AddRelease);

    [Fact]
    public Task Adds_Release_Inside_Dispose_Bool_And_Expression_Bodies() => VerifyFix<DisposeFixer>.RunAsync(
        """
        using System;
        using System.IO;
        using Patina;

        class Pattern : IDisposable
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

        sealed class Short : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? {|PAT006:_b|};

            public void Dispose() => _a?.Dispose();
        }
        """,
        """
        using System;
        using System.IO;
        using Patina;

        class Pattern : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? _b;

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
                    _b?.Dispose();
                }
            }
        }

        sealed class Short : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? _b;

            public void Dispose()
            {
                _a?.Dispose();
                _b?.Dispose();
            }
        }
        """,
        EquivalenceKeys.AddRelease);

    [Fact]
    public Task Adds_Awaited_Release_To_DisposeAsync() => VerifyFix<DisposeFixer>.RunAsync(
        """
        using System;
        using System.IO;
        using System.Threading.Tasks;
        using Patina;

        sealed class Holder : IAsyncDisposable
        {
            [Owns] private readonly Stream _a = Stream.Null;
            [Owns] private readonly Stream {|PAT006:_b|} = Stream.Null;

            public async ValueTask DisposeAsync()
            {
                await _a.DisposeAsync();
            }
        }
        """,
        """
        using System;
        using System.IO;
        using System.Threading.Tasks;
        using Patina;

        sealed class Holder : IAsyncDisposable
        {
            [Owns] private readonly Stream _a = Stream.Null;
            [Owns] private readonly Stream _b = Stream.Null;

            public async ValueTask DisposeAsync()
            {
                await _a.DisposeAsync();
                await _b.DisposeAsync();
            }
        }
        """,
        EquivalenceKeys.AddRelease);

    [Fact]
    public Task Implements_IDisposable_In_Reverse_Declaration_Order() => VerifyFix<DisposeFixer>.RunAsync(
        """
        using System.IO;
        using Patina;

        sealed class Holder
        {
            [Owns] private Stream? {|PAT006:_a|};
            [Owns] private Stream? {|PAT006:_b|};
        }
        """,
        """
        using System;
        using System.IO;
        using Patina;

        sealed class Holder : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? _b;

            public void Dispose()
            {
                _b?.Dispose();
                _a?.Dispose();
            }
        }
        """,
        EquivalenceKeys.ImplementDisposable);

    [Fact]
    public Task Declares_IDisposable_So_Patina_Generates_Dispose() => VerifyFix<DisposeFixer>.RunAsync(
        """
        using System.Threading;
        using Patina;

        public class Holder
        {
            [Owns] private SemaphoreSlim? {|PAT006:_a|};
        }
        """,
        """
        using System;
        using System.Threading;
        using Patina;

        public partial class Holder : IDisposable
        {
            [Owns] private SemaphoreSlim? _a;
        }
        """,
        EquivalenceKeys.DeclareDisposable);

    [Fact]
    public Task Makes_A_Type_With_A_Disposable_Base_Partial() => VerifyFix<DisposeFixer>.RunAsync(
        """
        using System;
        using System.Threading;
        using Patina;

        public class Base : IDisposable
        {
            public void Dispose() { Dispose(true); GC.SuppressFinalize(this); }
            protected virtual void Dispose(bool disposing) { }
        }

        public sealed class Derived : Base
        {
            [Owns] private SemaphoreSlim? {|PAT006:_gate|};
        }
        """,
        """
        using System;
        using System.Threading;
        using Patina;

        public class Base : IDisposable
        {
            public void Dispose() { Dispose(true); GC.SuppressFinalize(this); }
            protected virtual void Dispose(bool disposing) { }
        }

        public sealed partial class Derived : Base
        {
            [Owns] private SemaphoreSlim? _gate;
        }
        """,
        EquivalenceKeys.DeclareDisposable);

    [Fact]
    public Task Declares_IDisposable_On_A_Nested_Type_And_Makes_Its_Containers_Partial() => VerifyFix<DisposeFixer>.RunAsync(
        """
        using System.Threading;
        using Patina;

        public class Outer
        {
            public struct Holder
            {
                [Owns] private SemaphoreSlim? {|PAT006:_a|};
            }
        }
        """,
        """
        using System;
        using System.Threading;
        using Patina;

        public partial class Outer
        {
            public partial struct Holder : IDisposable
            {
                [Owns] private SemaphoreSlim? _a;
            }
        }
        """,
        EquivalenceKeys.DeclareDisposable);
}

public class BorrowFixerTests
{
    [Fact]
    public Task Marks_The_Parameter_Owns() => VerifyFix<BorrowFixer>.RunAsync(
        """
        using System.IO;

        public class C
        {
            public virtual void Close(Stream s) => {|PAT007:s|}.Dispose();   // virtual: nothing is inferred
        }
        """,
        """
        using System.IO;
        using Patina;

        public class C
        {
            public virtual void Close([Owns] Stream s) => s.Dispose();   // virtual: nothing is inferred
        }
        """,
        EquivalenceKeys.MarkOwns);
}

public class DiscardFixerTests
{
    [Fact]
    public Task Keeps_Discarded_Values_In_Using_Variables() => VerifyFix<DiscardFixer>.RunAsync(
        """
        using System.IO;

        class C
        {
            void M(string path)
            {
                {|PAT008:File.OpenRead(path)|};
                _ = {|PAT008:File.OpenRead(path)|};
            }
        }
        """,
        """
        using System.IO;

        class C
        {
            void M(string path)
            {
                using var fileStream = File.OpenRead(path);
                using var fileStream2 = File.OpenRead(path);
            }
        }
        """,
        EquivalenceKeys.UsingDiscard);
}

public class AliasFixerTests
{
    [Fact]
    public Task Inserts_Own_Give() => VerifyFix<AliasFixer>.RunAsync(
        """
        using System.IO;

        class C
        {
            void M(string path)
            {
                var a = File.OpenRead(path);
                using var b = {|PAT010:a|};
            }
        }
        """,
        """
        using System.IO;
        using Patina;

        class C
        {
            void M(string path)
            {
                var a = File.OpenRead(path);
                using var b = Own.Give(a);
            }
        }
        """,
        EquivalenceKeys.InsertGive);

    [Fact]
    public Task Not_offered_where_Own_Give_is_unavailable() => VerifyFix<AliasFixer>.NotOfferedAsync(
        """
        using System.IO;

        class C
        {
            void M(string path)
            {
                var a = File.OpenRead(path);
                using var b = {|PAT010:a|};
            }
        }
        """,
        EquivalenceKeys.InsertGive,
        test =>
        {
            // As Patina.NET generates Own on netstandard2.0 without System.Runtime.CompilerServices.Unsafe: Give is an error.
            var annotations = typeof(Patina.Own).Assembly.Location;
            var reference = System.Linq.Enumerable.Single(test.TestState.AdditionalReferences, r => r.Display == annotations);
            test.TestState.AdditionalReferences.Remove(reference);
            const string own = """
                namespace Patina
                {
                    internal static class Own
                    {
                        [System.Obsolete("Own.Give needs System.Runtime.CompilerServices.Unsafe.", true)]
                        public static T Give<T>(in T value) => throw new System.PlatformNotSupportedException();
                    }
                }
                """;
            test.TestState.Sources.Add(("Own.cs", own));
            test.FixedState.Sources.Add(("Own.cs", own));
        });
}
