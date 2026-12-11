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

    [Fact]
    public Task A_Lambda_That_Escapes_Outlives_What_It_Borrows() => VerifyAnalyzerAsync(Code.Members("""
        static Action? s_last;
        event Action? Changed;

        Func<int> Returned(string p)
        {
            var s = File.OpenRead(p);
            Func<int> read = () => s.ReadByte();
            s.Dispose();
            return {|PAT021:read|};
        }

        Func<int> ReturnedFromUsing(string p)
        {
            using var {|PAT021:s|} = File.OpenRead(p);
            return () => s.ReadByte();
        }

        void FireAndForget(string p)
        {
            var s = File.OpenRead(p);
            _ = Task.Run(() => s.ReadByte());
            {|PAT021:s|}.Dispose();
        }

        void FireAndForgetStatement(string p)
        {
            var s = File.OpenRead(p);
            Task.Run(() => s.ReadByte());
            {|PAT021:s|}.Dispose();
        }

        void QueuedStatement(string p)
        {
            var s = File.OpenRead(p);
            System.Threading.ThreadPool.QueueUserWorkItem(_ => s.ReadByte());
            {|PAT021:s|}.Dispose();
        }

        async Task Awaited(string p)
        {
            var s = File.OpenRead(p);
            await Task.Run(() => s.ReadByte());
            s.Dispose();
        }

        void Waited(string p)
        {
            var s = File.OpenRead(p);
            Task.Run(() => s.ReadByte()).Wait();
            s.Dispose();
        }

        void Stored(string p)
        {
            var s = File.OpenRead(p);
            s_last = () => s.ReadByte();
            {|PAT021:s|}.Dispose();
        }

        void Subscribed(string p)
        {
            var s = File.OpenRead(p);
            Changed += () => s.Flush();
            {|PAT021:s|}.Dispose();
        }

        void ThroughALocal(string p, List<Action> pending)
        {
            var s = File.OpenRead(p);
            Action flush = () => s.Flush();
            var again = flush;
            pending.Add(again);
            {|PAT021:s|}.Dispose();
        }
        """));

    [Fact]
    public Task Lambdas_That_Finish_First_Are_Fine() => VerifyAnalyzerAsync(Code.Members("""
        async Task<int> Awaited(string p)
        {
            using var s = File.OpenRead(p);
            return await Task.Run(() => s.ReadByte()).ConfigureAwait(false);
        }

        async Task KeptAndAwaited(string p)
        {
            var s = File.OpenRead(p);
            var work = Task.Run(() => s.ReadByte());
            await work;
            s.Dispose();
        }

        int Synchronous(string p, List<int> xs)
        {
            using var s = File.OpenRead(p);
            var total = 0;
            xs.ForEach(x => total += s.ReadByte());
            Func<int> read = () => s.ReadByte();
            return total + read();
        }
        """));
}
