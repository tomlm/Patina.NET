using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>Lambdas and local functions: creating or calling one uses what it captures; one that takes a capture owns it.</summary>
public class CaptureTests
{
    [Fact]
    public Task Capturing_A_Released_Value_Is_A_Use_After_Release() => VerifyAnalyzerAsync(Code.Members("""
        void Definitely(string p)
        {
            var s = File.OpenRead(p);
            s.Dispose();
            Action a = () => {|PAT002:s|}.ReadByte();
            a();
        }

        void Maybe(string p, bool done)
        {
            var s = File.OpenRead(p);
            if (done) s.Dispose();
            Action a = () => {|PAT003:{|PAT005:s|}|}.ReadByte(); // and on the other path, the lambda keeps it
            a();
        }

        void Moved(string p)
        {
            var s = File.OpenRead(p);
            Sink(s);
            Task.Run(() => {|PAT002:s|}.ReadByte());
        }
        """));

    [Fact]
    public Task A_Lambda_That_Takes_A_Capture_Owns_It() => VerifyAnalyzerAsync(Code.Members("""
        void Disposes(string p)
        {
            var s = File.OpenRead(p);
            Task.Run(() => s.Dispose());
        }

        void HandsOff(string p)
        {
            var s = File.OpenRead(p);
            Task.Run(() => Sink(s));
        }

        void Stores(string p, List<Stream> all)
        {
            var s = File.OpenRead(p);
            Task.Run(() => all.Add(s));
        }

        void UsesThenDisposes(string p)
        {
            var s = File.OpenRead(p);
            Task.Run(() =>
            {
                s.ReadByte();
                s.Dispose();
            });
        }

        int Synchronous(string p, List<int> xs)
        {
            using var s = File.OpenRead(p);
            var total = 0;
            xs.ForEach(x => total += x + s.ReadByte());
            return total;
        }
        """));

    [Fact]
    public Task Local_Function_Captures_Are_Tracked() => VerifyAnalyzerAsync(Code.Members("""
        void NeverCalled(string p)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            s.ReadByte();
            void Close() => s.Dispose();
        }

        void CalledAndReleases(string p)
        {
            var s = File.OpenRead(p);
            s.ReadByte();
            Close();
            void Close() => s.Dispose();
        }

        void OnlyBorrows(string p)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            Read();
            int Read() => s.ReadByte();
        }

        void CalledAfterRelease(string p)
        {
            var s = File.OpenRead(p);
            s.Dispose();
            Read();
            int Read() => {|PAT002:s|}.ReadByte();
        }

        void ThroughAnotherLocalFunction(string p)
        {
            var s = File.OpenRead(p);
            Finish();
            void Finish() => Close();
            void Close() => s.Dispose();
        }

        void LambdaCallingALocalFunction(string p)
        {
            var s = File.OpenRead(p);
            Task.Run(() => Close());
            void Close() => s.Dispose();
        }

        void PassedAsADelegate(string p)
        {
            var s = File.OpenRead(p);
            Task.Run(Close);
            void Close() => s.Dispose();
        }
        """));

    [Fact]
    public Task An_Escaped_Value_Captured_By_Its_Lambda_Is_Fine() => VerifyAnalyzerAsync(Code.Members("""
        async Task Handle(Stream s) { await Task.Yield(); s.ReadByte(); } // unannotated: Patina cannot see it take s

        void M(string p)
        {
            var s = File.OpenRead(p);
            Own.Escape(s);
            Task.Run(() => Handle(s));
        }
        """));
}
