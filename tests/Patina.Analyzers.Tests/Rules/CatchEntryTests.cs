using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// The state a catch block starts from (#42): any point in its try block where an operation may throw, not only the
/// try's start. An exception that leaves a nested try/finally (a 'using' in the try) runs the finally on its way.
/// </summary>
public class CatchEntryTests
{
    [Fact]
    public Task A_Value_Opened_In_The_Try_Leaks_Through_A_Catch_That_Returns() => VerifyAnalyzerAsync(Code.Members("""
        bool M(string p)
        {
            try
            {
                var {|PAT001:s|} = File.OpenRead(p);
                s.ReadByte();
                s.Dispose();
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
        """));

    [Fact]
    public Task Releasing_It_In_The_Catch_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        bool M(string p)
        {
            Stream? s = null;
            try
            {
                s = File.OpenRead(p);
                s.ReadByte();
                s.Dispose();
                return true;
            }
            catch (IOException)
            {
                s?.Dispose();
                return false;
            }
        }
        """));

    [Fact]
    public Task A_Using_In_The_Try_Is_Released_Before_The_Catch() => VerifyAnalyzerAsync(Code.Members("""
        bool M(string p)
        {
            try
            {
                using var s = File.OpenRead(p);
                s.ReadByte();
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
        """));

    [Fact]
    public Task A_Value_Assigned_By_A_Throwing_Call_Is_Not_Yet_Owned_In_The_Catch() => VerifyAnalyzerAsync(Code.Members("""
        Stream? M(string p)
        {
            Stream s;
            try
            {
                s = File.OpenRead(p);
            }
            catch (IOException)
            {
                return null;
            }

            return s;
        }
        """));
}
