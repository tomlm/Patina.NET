using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Issue #112: a helper that forgets the value it returns (<c>var s = new X(); Own.Forget(s); return s;</c>) doesn't
/// hand ownership to its caller, so storing its result in a field of an ownership-aware type isn't PAT005. A helper
/// that returns a fresh value without forgetting it, or forgets it on only some paths, still returns an owned value.
/// </summary>
public class Issue112Tests
{
    [Fact]
    public Task A_Field_Initialized_From_A_Helper_That_Forgets_Its_Result_Is_Fine() => VerifyAnalyzerAsync("""
        using System;
        using System.Collections.Concurrent;
        using System.IO;
        using System.Threading;
        using Patina;

        public class Catalog : IDisposable
        {
            [Owns] private readonly ConcurrentDictionary<string, Stream> _databases = new();

            // Never disposed, so a second Dispose can still cancel it.
            private readonly CancellationTokenSource _closing = NewSource();

            private static CancellationTokenSource NewSource()
            {
                var s = new CancellationTokenSource();
                Own.Forget(s);                       // nobody releases it, on purpose: the caller doesn't own it
                return s;
            }

            public void Dispose()
            {
                _closing.Cancel();
                foreach (var db in _databases.Values) db.Dispose();
                _databases.Clear();
            }
        }
        """);

    [Fact]
    public Task A_Forgotten_Result_Stored_In_A_Static_Is_Fine() => VerifyAnalyzerAsync(Code.Members("""
        static Stream? s_kept;

        static Stream OpenForgotten(string path)
        {
            var s = File.OpenRead(path);
            Own.Forget(s);
            return s;
        }

        static void Keep(string path) => s_kept = OpenForgotten(path);
        """));

    [Fact]
    public Task A_Public_Helper_Declares_The_Borrow() => VerifyAnalyzerAsync(Code.Members("""
        static Stream? s_kept;

        [return: Borrowed]
        public static Stream OpenForgotten(string path)
        {
            var s = File.OpenRead(path);
            Own.Forget(s);
            return s;
        }

        static void Keep(string path) => s_kept = OpenForgotten(path);
        """));

    [Fact]
    public Task A_Helper_That_Returns_A_Fresh_Value_Still_Hands_Over_Ownership() => VerifyAnalyzerAsync("""
        using System;
        using System.Collections.Concurrent;
        using System.IO;
        using System.Threading;
        using Patina;

        public class Catalog : IDisposable
        {
            [Owns] private readonly ConcurrentDictionary<string, Stream> _databases = new();

            private readonly CancellationTokenSource _closing = {|PAT005:NewSource()|};

            private static CancellationTokenSource NewSource()
            {
                var s = new CancellationTokenSource();
                return s;
            }

            public void Dispose()
            {
                _closing.Cancel();
                foreach (var db in _databases.Values) db.Dispose();
                _databases.Clear();
            }
        }
        """);

    [Fact]
    public Task Discarding_A_Forgotten_Result_Is_Fine() => VerifyAnalyzerAsync(Code.Members("""
        static Stream OpenForgotten(string path)
        {
            var s = File.OpenRead(path);
            Own.Forget(s);
            return s;
        }

        static void Discard(string path) => OpenForgotten(path);
        """));

    [Fact]
    public Task A_Helper_That_Forgets_On_Some_Paths_Still_Hands_Over_Ownership() => VerifyAnalyzerAsync(Code.Members("""
        static Stream? s_kept;

        static Stream OpenMaybeForgotten(string path)
        {
            var s = File.OpenRead(path);
            if (Flag()) Own.Forget(s);           // on the other path the caller owns it
            return s;
        }

        static Stream OpenForgottenLate(string path)
        {
            var s = File.OpenRead(path);
            if (Flag()) return s;                // returned before the forget
            Own.Forget(s);
            return s;
        }

        static Stream ForgetThenReplace(string path)
        {
            var s = File.OpenRead(path);
            Own.Forget(s);
            s = File.OpenRead(path);             // a new value, not forgotten
            return s;
        }

        static void Keep(string path) => s_kept = {|PAT005:OpenMaybeForgotten(path)|};
        static void KeepLate(string path) => s_kept = {|PAT005:OpenForgottenLate(path)|};
        static void KeepReplaced(string path) => s_kept = {|PAT005:ForgetThenReplace(path)|};
        """));
}
