using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>Ownership-flow cases from #24: flags, borrows that are "given", type patterns, conditional returns.</summary>
public class FlowGapTests
{
    // ---------------------------------------------------------------------------------------------
    // A bool flag set before 'return x' decides whether the finally releases x
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Success_Flag_Finally_Does_Not_Release_A_Returned_Value() => VerifyAnalyzerAsync(Code.Members("""
        Stream Open(string p)
        {
            var s = File.OpenRead(p);
            var ok = false;
            try
            {
                s.ReadByte();
                ok = true;
                return s;
            }
            finally
            {
                if (!ok) s.Dispose();
            }
        }
        """));

    [Fact]
    public Task Success_Flag_Compared_With_False_Does_Not_Release_A_Returned_Value() => VerifyAnalyzerAsync(Code.Members("""
        Stream Open(string p)
        {
            var s = File.OpenRead(p);
            bool ok = false;
            try
            {
                s.ReadByte();
                ok = true;
                return s;
            }
            finally
            {
                if (ok == false) s.Dispose();
            }
        }
        """));

    [Fact]
    public Task Releasing_A_Returned_Value_In_A_Finally_Is_Still_Reported() => VerifyAnalyzerAsync(Code.Members("""
        Stream Open(string p)
        {
            var s = File.OpenRead(p);
            try
            {
                return s;
            }
            finally
            {
                {|PAT002:s|}.Dispose();
            }
        }
        """));

    [Fact]
    public Task A_Flag_That_Is_Always_False_Still_Leaves_A_Leak() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            var done = false;
            s.ReadByte();
            if (done) s.Dispose();
        }
        """));

    [Fact]
    public Task A_Flag_Set_In_A_Loop_Is_Not_Trusted() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, int n)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            var first = true;
            for (var i = 0; i < n; i++)
            {
                if (first) s.ReadByte();
                first = false;
            }

            if (first) s.Dispose();
        }
        """));

    // ---------------------------------------------------------------------------------------------
    // Handing on a variable that only holds a borrow gives nothing away
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Copying_A_Borrow_Does_Not_Kill_The_Variable() => VerifyAnalyzerAsync(Code.Members("""
        void M(Stream other)
        {
            Stream s = other;
            var t = s;
            s.Flush();
            t.Flush();
            s = File.OpenRead("p");
            s.Dispose();
        }
        """));

    // ---------------------------------------------------------------------------------------------
    // 'x is T { }' with T narrower than x's type is a type test, not a null test
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Type_Pattern_Is_Not_A_Null_Test() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            Stream {|PAT001:s|} = File.OpenRead(p);
            if (s is FileStream { }) s.Dispose();
        }
        """));

    [Fact]
    public Task An_Empty_Property_Pattern_Is_Still_A_Null_Test() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, bool flag)
        {
            Stream? s = flag ? File.OpenRead(p) : null;
            if (s is { }) s.Dispose();
        }
        """));

    // ---------------------------------------------------------------------------------------------
    // Returning through '?:' or '??' gives the chosen value away
    // ---------------------------------------------------------------------------------------------

    // When the other arm is taken, s is never released: a real leak (the review behind #24 took it for a false one).
    [Fact]
    public Task Returning_Through_A_Conditional_Leaks_On_The_Other_Arm() => VerifyAnalyzerAsync(Code.Members("""
        Stream? M(string p, Stream? other, bool flag)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            return flag ? s : other;
        }
        """));

    [Fact]
    public Task Returning_Through_A_Coalesce_Leaks_When_The_Other_Value_Is_Used() => VerifyAnalyzerAsync(Code.Members("""
        Stream M(string p, Stream? other)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            return other ?? s;
        }
        """));

    [Fact]
    public Task Returning_Through_A_Conditional_Of_Two_Owned_Values_Is_Not_A_Leak() => VerifyAnalyzerAsync(Code.Members("""
        Stream M(string p, bool flag)
        {
            var s = File.OpenRead(p);
            if (flag) return s;
            s.Dispose();
            var t = File.OpenRead(p);
            return t;
        }
        """));

    [Fact]
    public Task Returning_A_Using_Variable_Through_A_Conditional_Is_Reported() => VerifyAnalyzerAsync(Code.Members("""
        Stream? M(string p, Stream? other, bool flag)
        {
            using var s = File.OpenRead(p);
            return flag ? {|PAT009:s|} : other;
        }
        """));

    [Fact]
    public Task Returning_A_Using_Variable_Through_A_Coalesce_Is_Reported() => VerifyAnalyzerAsync(Code.Members("""
        Stream M(string p, Stream? other)
        {
            using var s = File.OpenRead(p);
            return other ?? {|PAT009:s|};
        }
        """));

    [Fact]
    public Task A_Conditional_Assigned_To_A_Local_Is_Still_Not_Followed() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, Stream other, bool flag)
        {
            using var s = File.OpenRead(p);
            var chosen = flag ? s : other;
            chosen.Flush();
        }
        """));

    // ---------------------------------------------------------------------------------------------
    // 'yield return x' gives x to whoever enumerates, like 'return x' (decided in #24)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Lending_Iterator_Releases_What_It_Gave() => VerifyAnalyzerAsync(Code.Members("""
        IEnumerable<Stream> Lend(string p)
        {
            var s = File.OpenRead(p);
            try
            {
                yield return s;
            }
            finally
            {
                {|PAT002:s|}.Dispose();
            }
        }
        """));
}
