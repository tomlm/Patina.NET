using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// False positives found running Patina over a real codebase (Consolonia), each reduced to its pattern. Correct code:
/// it must stay quiet.
/// </summary>
public class RealCodeFalsePositiveTests
{
    [Fact]
    public Task IntPtr_Zero_Means_Nothing_Is_Held() => VerifyAnalyzerAsync(Code.Members("""
        static string Uname()
        {
            var buffer = Marshal.AllocHGlobal(8192);
            try
            {
                return "unix";
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        """));

    [Fact]
    public Task Console_SetOut_Takes_The_Writer() => VerifyAnalyzerAsync(Code.Members("""
        static void Install(Stream stream) => Console.SetOut(new StreamWriter(stream, Encoding.UTF8, 1024, leaveOpen: true));

        static void InstallError(Stream stream) => Console.SetError(new StreamWriter(stream, Encoding.UTF8, 1024, leaveOpen: true));
        """));

    [Fact]
    public Task A_Safe_Handle_That_Does_Not_Own_Its_Handle_Owns_Nothing() => VerifyAnalyzerAsync(Code.Members("""
        static long Borrowed(IntPtr raw)
        {
            var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(raw, ownsHandle: false);
            return handle.DangerousGetHandle().ToInt64();
        }

        static long Owned(IntPtr raw)
        {
            var {|PAT001:handle|} = new Microsoft.Win32.SafeHandles.SafeFileHandle(raw, ownsHandle: true);
            return handle.DangerousGetHandle().ToInt64();
        }
        """));

    [Fact]
    public Task A_Value_Cached_And_Returned_Is_Lent_Not_Owned() => VerifyAnalyzerAsync(Code.Members("") + """

        public sealed class Typeface : IDisposable
        {
            public void Dispose() { }
        }

        public sealed class Fonts : IDisposable
        {
            [Owns] private readonly Dictionary<string, Typeface> _byName = new();

            public int Count(string name)
            {
                var typeface = Load(name);   // the cache keeps it: a borrow here
                return typeface.GetHashCode();
            }

            private Typeface Load(string name)
            {
                var typeface = new Typeface();
                _byName[name] = typeface;
                return typeface;
            }

            public void Dispose()
            {
                foreach (var typeface in _byName.Values)
                {
                    typeface.Dispose();
                }
            }
        }
        """);
}
