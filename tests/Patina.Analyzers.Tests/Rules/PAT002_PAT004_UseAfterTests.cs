using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

public class PAT002_UseAfterMoveOrReleaseTests
{
    [Fact]
    public Task UseAfterMove_Reports() => VerifyAnalyzerAsync("""
        using System.IO; using Patina;
        class C {
            void M(string p) {
                var s = File.OpenRead(p);
                Sink(Own.Move(s));
                {|PAT002:s|}.ReadByte();
            }
            void Sink([Owns] Stream s) => s.Dispose();
        }
        """);

    [Fact]
    public Task UseAfterMove_Into_Owning_Wrapper_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string path)
        {
            var s = File.OpenRead(path);
            using var r = new StreamReader(Own.Move(s));
            {|PAT002:s|}.ReadByte();
        }
        """));

    [Fact]
    public Task UseAfterDispose_Reports() => VerifyAnalyzerAsync(Code.Members("""
        long M(string p)
        {
            var s = File.OpenRead(p);
            s.Dispose();
            return {|PAT002:s|}.Length;
        }
        """));

    [Fact]
    public Task UseAfterReturn_To_Pool_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            byte[] buf = ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                buf[1] = 2;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }

            {|PAT002:buf|}[0] = 0;
        }
        """));

    [Fact]
    public Task UseAfterFree_Reports() => VerifyAnalyzerAsync(Code.Members("""
        unsafe void M()
        {
            byte* p = (byte*)NativeMemory.Alloc(16);
            NativeMemory.Free(p);
            {|PAT002:p|}[0] = 1;
        }
        """));

    [Fact]
    public Task Use_After_Finally_Release_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            try
            {
                s.ReadByte();
            }
            finally
            {
                s.Dispose();
            }

            {|PAT002:s|}.ReadByte();
        }
        """));

    [Fact]
    public Task NullConditional_Use_After_Release_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            s.Dispose();
            {|PAT002:s|}?.ReadByte();
        }
        """));

    [Fact]
    public Task Passing_Released_Value_As_Argument_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            s.Dispose();
            Borrow({|PAT002:s|});
        }
        """));

    [Fact]
    public Task Moving_Twice_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            Sink(Own.Move(s));
            Sink(Own.Move({|PAT002:s|}));
        }
        """));

    [Fact]
    public Task Reassignment_Revives_Variable() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            s.Dispose();
            s = File.OpenRead(p);
            s.ReadByte();
            s.Dispose();
        }
        """));

    [Fact]
    public Task Null_Checks_Are_Not_Uses() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            Stream? s = File.OpenRead(p);
            Sink(Own.Move(s));
            if (s != null && s is not null)
            {
                s = null;
            }
        }
        """));

    [Fact]
    public Task Take_Clears_And_Transfers() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            Stream? s = File.OpenRead(p);
            var t = Own.Take(ref s);
            t.Dispose();
            s?.Dispose();
        }
        """));
}

public class PAT003_PossibleUseAfterTests
{
    [Fact]
    public Task Conditional_Move_Then_Use_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, bool c)
        {
            var {|PAT001:s|} = File.OpenRead(p);
            if (c) Sink(Own.Move(s));
            {|PAT003:s|}.ReadByte();
        }
        """));

    [Fact]
    public Task Release_In_Previous_Loop_Iteration_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, int n)
        {
            var s = File.OpenRead(p);
            for (var i = 0; i < n; i++)
            {
                {|PAT003:s|}.ReadByte();
                {|PAT004:s|}.Dispose();
            }
        }
        """).Replace("var s = File.OpenRead(p);", "var {|PAT001:s|} = File.OpenRead(p);"));

    [Fact]
    public Task Return_Path_Through_Finally_Does_Not_Pollute_Fallthrough() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, bool c)
        {
            var s = File.OpenRead(p);
            try
            {
                if (c)
                {
                    s.Dispose();
                    return;
                }
            }
            finally
            {
                Console.WriteLine();
            }

            s.ReadByte();
            s.Dispose();
        }
        """));

    [Fact]
    public Task Switch_Case_Release_Then_Shared_Use_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, int k)
        {
            var s = File.OpenRead(p);
            switch (k)
            {
                case 0:
                    s.Dispose();
                    break;
                default:
                    break;
            }

            {|PAT003:s|}.ReadByte();
            {|PAT004:s|}.Dispose();
        }
        """));
}

public class PAT004_DoubleReleaseTests
{
    [Fact]
    public Task Conditional_Double_Return_To_Pool_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(bool flag)
        {
            var arr = ArrayPool<int>.Shared.Rent(16);
            if (flag) ArrayPool<int>.Shared.Return(arr);
            ArrayPool<int>.Shared.Return({|PAT004:arr|});
        }
        """));

    [Fact]
    public Task Double_Dispose_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            s.Dispose();
            {|PAT004:s|}.Dispose();
        }
        """));

    [Fact]
    public Task NullConditional_Second_Release_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            s.Close();
            {|PAT004:s|}?.Dispose();
        }
        """));

    [Fact]
    public Task Double_Free_Reports() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            IntPtr h = Marshal.AllocHGlobal(16);
            Marshal.FreeHGlobal(h);
            Marshal.FreeHGlobal({|PAT004:h|});
        }
        """));

    [Fact]
    public Task Explicit_Dispose_Of_Using_Variable_Is_Not_Reported() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            using var s = File.OpenRead(p);
            s.Dispose();
        }
        """));

    [Fact]
    public Task Release_After_Moved_Reports_Use_After_Move() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var s = File.OpenRead(p);
            Sink(Own.Move(s));
            {|PAT002:s|}.Dispose();
        }
        """));

    [Fact]
    public Task Custom_Pool_With_Releases_Attribute() => VerifyAnalyzerAsync(Code.Members("""
        sealed class BufferPool
        {
            [return: Owned] public byte[] Get() => new byte[16];
            [Releases(nameof(buffer))] public void Put(byte[] buffer) { }
        }

        void M(BufferPool pool)
        {
            var a = pool.Get();
            pool.Put(a);
            pool.Put({|PAT004:a|});

            var {|PAT001:b|} = pool.Get();
            b[0] = 1;
        }
        """));

    [Fact]
    public Task Releases_Receiver_Attribute() => VerifyAnalyzerAsync(Code.Members("""
        [Owned] sealed class Conn : IDisposable
        {
            public static Conn Open() => new Conn();
            [Releases] public void Shutdown() { }
            public void Dispose() { }
        }

        void M()
        {
            var c = Conn.Open();
            c.Shutdown();
            {|PAT004:c|}.Dispose();
        }
        """));
}
