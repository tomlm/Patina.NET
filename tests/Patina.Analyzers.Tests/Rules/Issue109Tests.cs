using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Issue #109: a lambda stored in the value it captures (<c>w.Hook = _ =&gt; w.Poke()</c>), or in an object only that
/// value holds, lives and dies with it: releasing the value isn't PAT021. A member in between that may hold a shared
/// object still reports, and so does any other value the lambda captures.
/// </summary>
public class Issue109Tests
{
    private const string Types = """

        public sealed class WaitRecord
        {
            public Action<int>? AfterCollect { get; set; }
        }

        public sealed class Widget : IDisposable
        {
            private readonly WaitRecord _shared;

            public Widget() : this(new WaitRecord()) { }

            public Widget(WaitRecord shared) => _shared = shared;

            public Action<int>? Hook { get; set; }
            public WaitRecord Waits { get; } = new WaitRecord();
            public WaitRecord Shared => _shared;
            public void Poke() { }
            public void Dispose() { }
        }

        """;

    [Fact]
    public Task A_Lambda_Stored_In_The_Value_It_Captures_Is_Fine() => VerifyAnalyzerAsync(Code.Members("""
        public static void SelfStored()
        {
            using var w = new Widget();
            w.Hook = _ => w.Poke();       // the delegate lives and dies with w
            w.Hook?.Invoke(0);
        }

        public static void SelfStoredReleased()
        {
            var w = new Widget();
            w.Hook = _ => w.Poke();
            w.Dispose();
        }
        """) + Types);

    [Fact]
    public Task A_Lambda_Stored_In_An_Object_The_Value_Creates_Is_Fine() => VerifyAnalyzerAsync(Code.Members("""
        public static void OneLevelDown()
        {
            using var w = new Widget();
            w.Waits.AfterCollect = _ => w.Poke();   // Waits is created by w's own declaration
        }
        """) + Types);

    [Fact]
    public Task A_Lambda_Stored_Where_A_Shared_Object_May_Be_Is_Still_Reported() => VerifyAnalyzerAsync(Code.Members("""
        public static void SharedRecord(WaitRecord record)
        {
            using var {|PAT021:w|} = new Widget(record);
            w.Shared.AfterCollect = _ => w.Poke();  // 'record' outlives w, and keeps the lambda
        }
        """) + Types);

    [Fact]
    public Task Another_Capture_Stored_In_The_Value_Is_Still_Reported() => VerifyAnalyzerAsync(Code.Members("""
        public static void OtherCapture()
        {
            using var w = new Widget();
            var cts = new System.Threading.CancellationTokenSource();
            w.Hook = _ => { cts.Cancel(); w.Poke(); };
            {|PAT021:cts|}.Dispose();     // w, and its hook, outlive cts
        }
        """) + Types);
}
