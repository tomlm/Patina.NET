using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Issue #101: a value handed to a constructor that only stores its arguments (so can't throw), inside a try with a catch; and a helper that releases its
/// argument only on the way to a throw. Each fix is pinned next to the code it must still report.
/// </summary>
public class Issue101Tests
{
    private const string Types = """

        public abstract record Option<T>
        {
            public sealed record Some(T Value) : Option<T>;
            public sealed record None : Option<T>;
        }

        public sealed class Resource : IDisposable
        {
            public void Dispose() { }
        }

        internal sealed record Pair([Owns] Resource First, [Owns] Resource Second) : IDisposable
        {
            public void Dispose()
            {
                Second.Dispose();
                First.Dispose();
            }
        }

        """;

    // ---- A constructor that only stores its arguments is no path into a catch ----

    [Fact]
    public Task A_Record_Constructor_In_A_Try_Cannot_Throw_To_The_Catch() => VerifyAnalyzerAsync(Code.Members("""
        static Option<System.Diagnostics.Process> Open(int id)
        {
            try
            {
                var process = System.Diagnostics.Process.GetProcessById(id);
                return new Option<System.Diagnostics.Process>.Some(process);
            }
            catch (ArgumentException)
            {
                return new Option<System.Diagnostics.Process>.None();
            }
        }
        """) + Types);

    [Fact]
    public Task A_Hand_Written_Union_Constructor_That_Stores_Its_Argument_Cannot_Throw_To_The_Catch() => VerifyAnalyzerAsync(Code.Members("""
        static Maybe<Resource> Open()
        {
            try
            {
                var resource = new Resource();
                return new Just<Resource>(resource);
            }
            catch (ArgumentException)
            {
                return new Nothing<Resource>();
            }
        }

        static Choice<Resource> OpenRecord()
        {
            try
            {
                var resource = new Resource();
                return new Choice<Resource>.First(resource);
            }
            catch (ArgumentException)
            {
                return new Choice<Resource>.Second();
            }
        }
        """) + Types + """

        public abstract class Maybe<T>
        {
            private protected Maybe() { }
        }

        public sealed class Just<T> : Maybe<T>
        {
            private readonly T _value;
            public Just(T value) { _value = value; Value = value; }
            public T Value { get; }
        }

        public sealed class Nothing<T> : Maybe<T> { }

        public abstract partial record Choice<T>
        {
            private Choice() { }
            public sealed partial record First(T Value) : Choice<T>;
            public sealed partial record Second : Choice<T>;
        }
        """);

    [Fact]
    public Task A_Constructor_That_Runs_Code_May_Still_Throw_To_The_Catch() => VerifyAnalyzerAsync(Code.Members("""
        static Checked<Resource>? Open()
        {
            try
            {
                var {|PAT001:resource|} = new Resource();
                return new Checked<Resource>(resource);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        static Initialized<Resource>? OpenInitialized()
        {
            try
            {
                var {|PAT001:resource|} = new Resource();
                return new Initialized<Resource>(resource);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        static Validated<Resource>? OpenValidated()
        {
            try
            {
                var {|PAT001:resource|} = new Resource();
                return new Validated<Resource>(resource);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        static Derived<Resource>? OpenDerived()
        {
            try
            {
                var {|PAT001:resource|} = new Resource();
                return new Derived<Resource>(resource);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
        """) + Types + """

        public sealed class Checked<T>
        {
            public Checked(T value) => Value = value ?? throw new ArgumentNullException(nameof(value));
            public T Value { get; }
        }

        public sealed record Initialized<T>(T Value)
        {
            public string Name { get; } = Environment.MachineName;
        }

        public sealed class Validated<T>
        {
            private T _value = default!;
            public Validated(T value) { Value = value; }
            public T Value { get => _value; set => _value = value ?? throw new ArgumentNullException(nameof(value)); }
        }

        public record Base<T>(T Value)
        {
            static Base() => Console.WriteLine();
        }

        public sealed record Derived<T>(T Value) : Base<T>(Value);
        """);

    // ---- Releasing an argument on the way to a throw doesn't take it ----

    [Fact]
    public Task A_Helper_That_Releases_In_A_Catch_That_Rethrows_Borrows_The_Argument() => VerifyAnalyzerAsync(Code.Members("""
        static async Task<Pair> OpenPairAsync()
        {
            var first = new Resource();
            var second = await OpenSecondOrCloseAsync(first);
            return new Pair(first, second);
        }

        static async Task<Resource> OpenSecondOrCloseAsync(Resource first)
        {
            try
            {
                return await OpenSecondAsync();
            }
            catch
            {
                first.Dispose();
                throw;
            }
        }

        static Task<Resource> OpenSecondAsync() => Task.FromResult(new Resource());
        """) + Types);

    [Fact]
    public Task A_Helper_That_Releases_Before_A_Throw_Borrows_The_Argument() => VerifyAnalyzerAsync(Code.Members("""
        static async Task<Pair> OpenPairAsync()
        {
            var first = new Resource();
            var second = await OpenSecondOrCloseAsync(first);
            return new Pair(first, second);
        }

        static async Task<Resource> OpenSecondOrCloseAsync(Resource first)
        {
            var opening = OpenSecondAsync();
            await ((Task)opening).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!opening.IsCompletedSuccessfully)
            {
                if (first != null)
                {
                    first.Dispose();
                }

                throw new OperationCanceledException();
            }

            return await opening;
        }

        static Task<Resource> OpenSecondAsync() => Task.FromResult(new Resource());
        """) + Types);

    [Fact]
    public Task A_Release_Before_A_Throw_That_Is_Caught_Skipped_Or_In_A_Finally_Still_Takes_The_Argument() => VerifyAnalyzerAsync(Code.Members("""
        static void Caught()
        {
            var first = new Resource();
            ReleaseAndSwallow(first);
            {|PAT002:first|}.Dispose();
        }

        static void ReleaseAndSwallow(Resource first)
        {
            try
            {
                first.Dispose();
                throw new InvalidOperationException();
            }
            catch (InvalidOperationException)
            {
            }
        }

        static void Returned()
        {
            var first = new Resource();
            ReleaseThenMaybeReturn(first);
            {|PAT002:first|}.Dispose();
        }

        static void ReleaseThenMaybeReturn(Resource first)
        {
            if (Release(first))
            {
                return;
            }

            throw new InvalidOperationException();
        }

        static void Finally()
        {
            var first = new Resource();
            ReleaseInFinally(first, 1);
            {|PAT002:first|}.Dispose();
        }

        static int ReleaseInFinally(Resource first, int x)
        {
            try
            {
                if (x > 0)
                {
                    return x;
                }
            }
            finally
            {
                first.Dispose();
            }

            throw new InvalidOperationException();
        }

        static bool Release([Owns] Resource resource)
        {
            resource.Dispose();
            return true;
        }
        """) + Types);

    [Fact]
    public Task A_Public_Method_That_Releases_A_Borrow_Before_A_Throw_Is_Still_Reported() => VerifyAnalyzerAsync(Code.Members("") + Types + """

        public sealed class Api
        {
            public void Fail(Resource resource)
            {
                {|PAT007:resource|}.Dispose();
                throw new InvalidOperationException();
            }

            internal void FailExplicit([Borrowed] Resource resource)
            {
                {|PAT007:resource|}.Dispose();
                throw new InvalidOperationException();
            }
        }
        """);

    // ---- The SuppressThrowing pattern, written with try/catch ----

    [Fact]
    public Task Releasing_In_A_Catch_That_Rethrows_Keeps_The_Value_On_Success() => VerifyAnalyzerAsync(Code.Members("""
        static async Task<Pair> OpenPairInlineAsync()
        {
            var first = new Resource();
            Resource second;
            try
            {
                second = await OpenSecondAsync();
            }
            catch
            {
                first.Dispose();
                throw;
            }

            return new Pair(first, second);
        }

        static Task<Resource> OpenSecondAsync() => Task.FromResult(new Resource());
        """) + Types);
}
