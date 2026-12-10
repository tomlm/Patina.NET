using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// The Own helper at the edges of what Patina can see: Claim brings ownership in from an unannotated API,
/// Move/Escape send it out, Forget keeps it without ever releasing it.
/// </summary>
public class OwnHelperTests
{
    private const string Repo = """
        sealed class Repo
        {
            public Stream GetStream() => Stream.Null; // unannotated instance method: a borrow by default
        }

        """;

    [Fact]
    public Task Claim_Takes_Ownership_From_An_Unannotated_Api() => VerifyAnalyzerAsync(Code.Members(Repo + """
        void Leak(Repo r)
        {
            var {|PAT001:s|} = Own.Claim(r.GetStream());
            s.ReadByte();
        }

        void Clean(Repo r)
        {
            using var s = Own.Claim(r.GetStream());
            s.ReadByte();
        }

        void UseAfterDispose(Repo r)
        {
            var s = Own.Claim(r.GetStream());
            s.Dispose();
            {|PAT002:s|}.ReadByte();
        }

        void Discarded(Repo r)
        {
            {|PAT008:Own.Claim(r.GetStream())|};
        }

        void Unclaimed(Repo r)
        {
            var s = r.GetStream(); // still a borrow: not tracked
            s.ReadByte();
        }
        """));

    [Fact]
    public Task Claiming_A_Value_You_Own_Is_A_Move() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var a = File.OpenRead(p);
            var b = Own.Claim(a);
            {|PAT002:a|}.ReadByte();
            b.Dispose();
        }
        """));

    [Fact]
    public Task Move_Hands_Off_To_A_Parameter_That_Does_Not_Declare_Ownership() => VerifyAnalyzerAsync(Code.Members("""
        void HandOff(string p)
        {
            Borrow(Own.Move(File.OpenRead(p)));
        }

        void WithoutMove(string p)
        {
            Borrow({|PAT008:File.OpenRead(p)|});
        }

        void HandOffLocal(string p)
        {
            var s = File.OpenRead(p);
            Borrow(Own.Move(s));
            {|PAT002:s|}.ReadByte();
        }
        """));

    [Fact]
    public Task Escape_Is_A_Move_To_An_Invisible_Owner() => VerifyAnalyzerAsync(Code.Members("""
        void UseAfterEscape(string p, List<Stream> list)
        {
            var s = File.OpenRead(p);
            list.Add(Own.Escape(s));
            {|PAT002:s|}.ReadByte();
        }

        void TheResultIsNotOwnedHere(string p)
        {
            var s = File.OpenRead(p);
            var t = Own.Escape(s);
            t.ReadByte();
        }

        void CapturedAfterEscape(string p)
        {
            var s = File.OpenRead(p);
            Own.Escape(s);
            Task.Run(() => s.Dispose());
        }

        void EscapingAUsingLocal(string p)
        {
            using var s = File.OpenRead(p);
            Own.Escape({|PAT009:s|});
        }
        """));

    [Fact]
    public Task Forget_Keeps_The_Value_Usable_But_Never_Released() => VerifyAnalyzerAsync(Code.Members("""
        void Singleton(string p)
        {
            var s = File.OpenRead(p);
            Own.Forget(s);
            s.ReadByte();
        }

        void ForgetThenDispose(string p)
        {
            var s = File.OpenRead(p);
            Own.Forget(s);
            {|PAT017:s|}.Dispose();
        }

        void MaybeForgotten(string p, bool c)
        {
            var s = File.OpenRead(p);
            if (c) Own.Forget(s);
            {|PAT017:s|}.Dispose();
        }
        """));
}
