using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>Readers that hold nothing of their own (manifest wrapper=true) borrow a stream they do not get to own.</summary>
public class WrapperTests
{
    [Fact]
    public Task A_Reader_Over_A_Stream_Someone_Else_Owns_Is_A_Borrow() => VerifyAnalyzerAsync(Code.Members("""
        string OverAUsing(string p)
        {
            using var s = File.OpenRead(p);
            return new StreamReader(s).ReadToEnd();
        }

        string KeptOverAUsing(string p)
        {
            using var s = File.OpenRead(p);
            var reader = new StreamReader(s);
            return reader.ReadToEnd();
        }

        string OverABorrowedParameter(Stream borrowed) => new StreamReader(borrowed).ReadToEnd();

        int Binary(Stream borrowed) => new BinaryReader(borrowed).ReadInt32();

        string LeftOpen(string p)
        {
            var s = File.OpenRead(p);
            var text = new StreamReader(s, Encoding.UTF8, false, 1024, leaveOpen: true).ReadToEnd();
            s.Dispose();
            return text;
        }
        """));

    [Fact]
    public Task A_Reader_That_Owns_Its_Stream_Is_Still_Tracked() => VerifyAnalyzerAsync(Code.Members("""
        string Fresh(string p) => {|PAT008:new StreamReader(File.OpenRead(p))|}.ReadToEnd();

        string OverALocal(string p)
        {
            var s = File.OpenRead(p);
            var {|PAT001:reader|} = new StreamReader(s);
            return reader.ReadToEnd();
        }

        void WritersStillCount(Stream borrowed) => {|PAT008:new StreamWriter(borrowed)|}.Write("x"); // buffered data is lost
        """));
}
