using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>Inference and contract cases from #25: '?.Dispose()', pooled arrays, interface contracts.</summary>
public class InferenceGapTests
{
    // ---------------------------------------------------------------------------------------------
    // p?.Dispose() in a helper takes ownership, as p.Dispose() does
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Owns_Is_Inferred_From_A_Conditional_Release() => VerifyAnalyzerAsync(Code.Members("""
        void Caller(string p)
        {
            var s = File.OpenRead(p);
            Close(s);
        }

        private static void Close(Stream? s) { s?.Dispose(); }
        """));

    // ---------------------------------------------------------------------------------------------
    // Pooled arrays through private helpers
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Owns_Is_Inferred_For_An_Array_Returned_To_Its_Pool() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            var b = ArrayPool<byte>.Shared.Rent(16);
            b[0] = 1;
            GiveBack(b);
        }

        private static void GiveBack(byte[] buffer) => ArrayPool<byte>.Shared.Return(buffer);
        """));

    [Fact]
    public Task An_Owned_Array_Return_Is_Inferred_So_Its_Leak_Is_Reported() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            var {|PAT001:b|} = RentIt();
            b[0] = 1;
        }

        private static byte[] RentIt() => ArrayPool<byte>.Shared.Rent(16);
        """));

    [Fact]
    public Task An_Array_Helper_That_Only_Reads_Stays_A_Borrow() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            var b = ArrayPool<byte>.Shared.Rent(16);
            Fill(b);
            ArrayPool<byte>.Shared.Return(b);
        }

        private static void Fill(byte[] buffer) => buffer.AsSpan().Clear();

        private static int[] Plain() => new int[3];

        void UsesPlain() => Plain()[0] = 1;
        """));

    // ---------------------------------------------------------------------------------------------
    // Contracts written on an interface method apply to its implementations
    // ---------------------------------------------------------------------------------------------

    private const string Sink = """

        interface ISink
        {
            void Take([Owns] Stream s);

            [return: Owned]
            Stream Open(string p);

            [Releases]
            void Close();
        }

        """;

    [Fact]
    public Task An_Interface_Owns_Parameter_Applies_To_A_Call_Through_The_Implementation() => VerifyAnalyzerAsync(Code.Members("""
        void M(Impl sink, string p)
        {
            var s = File.OpenRead(p);
            sink.Take(s);
        }
        """) + Sink + """
        sealed class Impl : ISink
        {
            public void Take(Stream s) { s.Dispose(); }

            public Stream Open(string p) => File.OpenRead(p);

            public void Close() { }
        }
        """);

    [Fact]
    public Task An_Interface_Owned_Return_Applies_To_A_Call_Through_The_Implementation() => VerifyAnalyzerAsync(Code.Members("""
        void M(Impl sink, string p)
        {
            var {|PAT001:s|} = sink.Open(p);
            s.ReadByte();
        }
        """) + Sink + """
        sealed class Impl : ISink
        {
            public void Take(Stream s) { s.Dispose(); }

            public Stream Open(string p) => Stream.Null;

            public void Close() { }
        }
        """);

    [Fact]
    public Task An_Interface_Releases_Applies_To_A_Call_Through_The_Implementation() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            var sink = new Impl();
            sink.Close();
            {|PAT004:sink|}.Close();
        }
        """) + Sink + """
        [Owned]
        sealed class Impl : ISink
        {
            public void Take(Stream s) { s.Dispose(); }

            public Stream Open(string p) => File.OpenRead(p);

            public void Close() { }
        }
        """);

    [Fact]
    public Task An_Implementation_Must_Release_What_The_Interface_Says_It_Owns() => VerifyAnalyzerAsync(Code.Members("") + Sink + """
        sealed class Impl : ISink
        {
            public void Take(Stream {|PAT001:s|}) { s.ReadByte(); }

            public Stream Open(string p) => File.OpenRead(p);

            public void Close() { }
        }
        """);

    [Fact]
    public Task A_Borrowed_Override_Of_An_Interface_Owns_Parameter_Stays_Borrowed() => VerifyAnalyzerAsync(Code.Members("") + Sink + """
        sealed class Impl : ISink
        {
            public void Take([Borrowed] Stream s) { s.ReadByte(); }

            public Stream Open(string p) => File.OpenRead(p);

            public void Close() { }
        }
        """);
}
