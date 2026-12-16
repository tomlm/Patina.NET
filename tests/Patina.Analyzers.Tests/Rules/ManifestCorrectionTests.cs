using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>Built-in manifest corrections from #28: nogc entries that allocate, and missing releases.</summary>
public class ManifestCorrectionTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Text.Json;
        using Patina;

        """;

    // ---------------------------------------------------------------------------------------------
    // Stream.ReadByte/WriteByte: the base implementation allocates a byte[1] per call
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task ReadByte_Through_A_Stream_Is_Not_Known_To_Be_Allocation_Free() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            [NoGC] public static int Read(Stream s) => {|PAT052:s.ReadByte()|};
            [NoGC] public static void Write(Stream s) => {|PAT052:s.WriteByte(1)|};
        }
        """);

    [Fact]
    public Task ReadByte_On_A_MemoryStream_Is_Allocation_Free() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            [NoGC] public static int Read(MemoryStream s) => s.ReadByte();
            [NoGC] public static void Write(UnmanagedMemoryStream s) => s.WriteByte(1);
        }
        """);

    // ---------------------------------------------------------------------------------------------
    // Dictionary and HashSet lookups box a struct key that doesn't implement IEquatable<T>
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Lookup_With_A_Struct_Key_Without_IEquatable_Is_Reported() => VerifyAnalyzerAsync(Usings + """
        public struct Key { public int Id; }
        public static class C
        {
            [NoGC] public static bool Has(Dictionary<Key, int> map, Key k) => {|PAT052:map.ContainsKey(k)|};
            [NoGC] public static bool Get(Dictionary<Key, int> map, Key k) => {|PAT052:map.TryGetValue(k, out _)|};
            [NoGC] public static bool In(HashSet<Key> set, Key k) => {|PAT052:set.Contains(k)|};
        }
        """);

    [Fact]
    public Task A_Lookup_With_An_Equatable_Primitive_Or_Enum_Key_Is_Allocation_Free() => VerifyAnalyzerAsync(Usings + """
        public struct Key : IEquatable<Key> { public int Id; public bool Equals(Key other) => Id == other.Id; }
        public enum Color { Red }
        public static class C
        {
            [NoGC] public static bool A(Dictionary<Key, int> map, Key k) => map.ContainsKey(k);
            [NoGC] public static bool B(Dictionary<int, int> map) => map.TryGetValue(1, out _);
            [NoGC] public static bool D(HashSet<Color> set) => set.Contains(Color.Red);
            [NoGC] public static bool E(Dictionary<string, int> map) => map.ContainsKey("x");
        }
        """);

    // ---------------------------------------------------------------------------------------------
    // Members of allocation-free types that return new objects
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Members_That_Build_Strings_Or_Arrays_Are_Opted_Out() => VerifyAnalyzerAsync(Usings + """
        public static class C
        {
            [NoGC] public static int A(DateOnly d) => {|PAT052:d.ToLongDateString()|}.Length;
            [NoGC] public static int B(DateOnly d) => {|PAT052:d.ToShortDateString()|}.Length;
            [NoGC] public static int D(TimeOnly t) => {|PAT052:t.ToLongTimeString()|}.Length;
            [NoGC] public static int E(TimeOnly t) => {|PAT052:t.ToShortTimeString()|}.Length;
            [NoGC] public static bool F(ref Utf8JsonReader r) => {|PAT052:r.TryGetBytesFromBase64(out _)|};
            [NoGC] public static void G(Utf8JsonWriter w) => {|PAT052:w.FlushAsync()|};
        }
        """);

    // ---------------------------------------------------------------------------------------------
    // Releases the manifest didn't list
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Final_Close_Methods_Release_Their_Receivers() => VerifyAnalyzerAsync(Code.Members("""
        void Timer()
        {
            var timer = new System.Timers.Timer(1000);
            timer.Close();
        }

        void Reader([Owns] System.Data.Common.DbDataReader reader) => reader.Close();
        """));

    // Not releases: a closed connection and a stopped listener can be opened and started again, and 'listener.Stop();
    // listener.Dispose();' is the usual shutdown (DbConnection.Close is pinned in BclClassificationTests too).
    [Fact]
    public Task Closing_A_Connection_Or_Stopping_A_Listener_Does_Not_Release_It() => VerifyAnalyzerAsync(Code.Members("""
        void Connection([Owns] System.Data.Common.DbConnection {|PAT001:connection|}) => connection.Close();

        void Listener()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            listener.Stop();
            listener.Dispose();
        }
        """));

    [Fact]
    public Task SslStream_Leaves_Its_Inner_Stream_Open_When_Asked() => VerifyAnalyzerAsync(Code.Members("""
        void Three(string p)
        {
            var inner = File.OpenRead(p);
            using (var ssl = new System.Net.Security.SslStream(inner, true, null))
            {
                ssl.Flush();
            }

            inner.ReadByte();
            inner.Dispose();
        }

        void Five(string p)
        {
            var inner = File.OpenRead(p);
            using (var ssl = new System.Net.Security.SslStream(inner, false, null, null, System.Net.Security.EncryptionPolicy.RequireEncryption))
            {
                ssl.Flush();
            }

            {|PAT002:inner|}.ReadByte();
        }
        """));
}
