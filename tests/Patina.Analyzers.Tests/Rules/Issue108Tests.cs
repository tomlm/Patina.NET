using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Issue #108: a lambda stored in a hook (a static, a property, an event) and put back in a <c>finally</c> before what
/// it captured is released. The restore ends the escape, but only when it runs on every path, exceptions included, and
/// writes the same place. Each fix is pinned next to the code it must still report.
/// </summary>
public class Issue108Tests
{
    private const string Types = """

        public static class Hooks
        {
            public static Action? Current { get; set; }
            public static Action? Field;
            public static event Action? Changed;
        }

        public sealed class Reaper
        {
            public static Reaper Instance { get; } = new();
            public Func<int, int>? Watch { get; set; }
        }

        """;

    // ---- Restored on every path: quiet ----

    [Fact]
    public Task A_Static_Hook_Restored_In_Finally_Before_The_Using_Releases() => VerifyAnalyzerAsync(Code.Members("""
        public static void RestoredHook()
        {
            var previous = Hooks.Current;
            using var cts = new System.Threading.CancellationTokenSource();
            Hooks.Current = () => cts.Cancel();
            try
            {
                Hooks.Current?.Invoke();
            }
            finally
            {
                Hooks.Current = previous;   // the lambda can't be reached after this
            }
        }
        """) + Types);

    [Fact]
    public Task An_Explicit_Release_After_The_Restore_Is_Fine() => VerifyAnalyzerAsync(Code.Members("""
        public static void RestoredThenReleased()
        {
            var previous = Hooks.Field;
            var cts = new System.Threading.CancellationTokenSource();
            Hooks.Field = () => cts.Cancel();
            try
            {
                Hooks.Field?.Invoke();
            }
            finally
            {
                Hooks.Field = previous;
                cts.Dispose();
            }
        }
        """) + Types);

    [Fact]
    public Task A_Hook_On_A_Local_Receiver_Stored_Inside_The_Try_Is_Fine() => VerifyAnalyzerAsync(Code.Members("""
        public static async Task Gated()
        {
            var reaper = Reaper.Instance;
            var watch = reaper.Watch;
            using var cts = new System.Threading.CancellationTokenSource();
            try
            {
                reaper.Watch = pid => { cts.Cancel(); return watch!(pid); };
                await Task.Yield();
            }
            finally
            {
                reaper.Watch = watch;
            }
        }
        """) + Types);

    [Fact]
    public Task An_Event_Handler_Unsubscribed_In_Finally_Is_Fine() => VerifyAnalyzerAsync(Code.Members("""
        public static void Unsubscribed()
        {
            using var cts = new System.Threading.CancellationTokenSource();
            Action handler = () => cts.Cancel();
            Hooks.Changed += handler;
            try
            {
                Borrow(null!);
            }
            finally
            {
                Hooks.Changed -= handler;
            }
        }
        """) + Types);

    // ---- Not restored on every path, or not the same place: still reported ----

    [Fact]
    public Task A_Restore_That_An_Exception_Skips_Is_Still_Reported() => VerifyAnalyzerAsync(Code.Members("""
        public static void NoFinally()
        {
            var previous = Hooks.Current;
            using var {|PAT021:cts|} = new System.Threading.CancellationTokenSource();
            Hooks.Current = () => cts.Cancel();
            Borrow(null!);                 // may throw: the hook stays installed, and cts is disposed
            Hooks.Current = previous;
        }

        public static void WorkBeforeTheTry()
        {
            var previous = Hooks.Current;
            using var {|PAT021:cts|} = new System.Threading.CancellationTokenSource();
            Hooks.Current = () => cts.Cancel();
            Borrow(null!);                 // may throw before the try is entered
            try
            {
            }
            finally
            {
                Hooks.Current = previous;
            }
        }
        """) + Types);

    [Fact]
    public Task A_Restore_On_Some_Paths_Is_Still_Reported() => VerifyAnalyzerAsync(Code.Members("""
        public static void Sometimes(bool restore)
        {
            var previous = Hooks.Current;
            using var {|PAT021:cts|} = new System.Threading.CancellationTokenSource();
            Hooks.Current = () => cts.Cancel();
            try
            {
            }
            finally
            {
                if (restore)
                {
                    Hooks.Current = previous;
                }
            }
        }
        """) + Types);

    [Fact]
    public Task Restoring_A_Different_Place_Is_Still_Reported() => VerifyAnalyzerAsync(Code.Members("""
        public static void OtherSlot()
        {
            var previous = Hooks.Current;
            using var {|PAT021:cts|} = new System.Threading.CancellationTokenSource();
            Hooks.Current = () => cts.Cancel();
            try
            {
            }
            finally
            {
                Hooks.Field = previous;
            }
        }

        public static void ReassignedReceiver(Reaper other)
        {
            var reaper = Reaper.Instance;
            using var {|PAT021:cts|} = new System.Threading.CancellationTokenSource();
            reaper.Watch = pid => { cts.Cancel(); return pid; };
            try
            {
                reaper = other;            // the finally writes another object's hook
            }
            finally
            {
                reaper.Watch = null;
            }
        }

        public static void AlsoRunLater()
        {
            var previous = Hooks.Current;
            using var {|PAT021:cts|} = new System.Threading.CancellationTokenSource();
            Hooks.Current = () => cts.Cancel();
            _ = Task.Run(() => cts.Cancel());   // this escape isn't undone by the restore
            try
            {
            }
            finally
            {
                Hooks.Current = previous;
            }
        }

        public static void UnsubscribingANewLambda()
        {
            using var {|PAT021:cts|} = new System.Threading.CancellationTokenSource();
            Hooks.Changed += () => cts.Cancel();
            try
            {
            }
            finally
            {
                Hooks.Changed -= () => cts.Cancel();   // a different delegate: removes nothing
            }
        }
        """) + Types);

    [Fact]
    public Task Releasing_Before_The_Restore_Is_Still_Reported() => VerifyAnalyzerAsync(Code.Members("""
        public static void ReleasedFirst()
        {
            var previous = Hooks.Field;
            var cts = new System.Threading.CancellationTokenSource();
            Hooks.Field = () => cts.Cancel();
            try
            {
            }
            finally
            {
                {|PAT021:cts|}.Dispose();
                Hooks.Field = previous;
            }
        }
        """) + Types);
}
