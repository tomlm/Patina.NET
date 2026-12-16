using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Arguments to a delegate call (#42): the delegate borrows them for the call, whether its type is generic
/// (<c>Action&lt;Stream&gt;</c>) or not. A generic delegate's parameter is a type parameter only in its definition; it
/// isn't generic storage like <c>Task.FromResult</c>.
/// </summary>
public class DelegateArgumentTests
{
    [Fact]
    public Task A_Generic_Delegate_Borrows_Its_Argument() => VerifyAnalyzerAsync(Code.Members("""
        void Leaked(string p, Action<Stream> callback)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            callback(s);
        }

        void Released(string p, Action<Stream> callback)
        {
            using var s = File.OpenRead(p);
            callback(s);
        }

        int Returned(string p, Func<Stream, int> read)
        {
            using var s = File.OpenRead(p);
            return read.Invoke(s);
        }

        void UsedAfterRelease(string p, Action<Stream> callback)
        {
            var s = File.OpenRead(p);
            s.Dispose();
            callback({|PAT002:s|});
        }
        """));

    [Fact]
    public Task A_Non_Generic_Delegate_Borrows_Its_Argument_Too() => VerifyAnalyzerAsync(Code.Members("""
        delegate void StreamCallback(Stream s);

        void Leaked(string p, StreamCallback callback)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            callback(s);
        }
        """));

    [Fact]
    public Task A_Generic_Method_Still_Escapes_Its_Argument() => VerifyAnalyzerAsync(Code.Members("""
        void Kept(string p)
        {
            var s = File.OpenRead(p);
            _ = Task.FromResult(s);
        }
        """));
}
