using System.Threading.Tasks;
using Patina.CodeFixes.Infrastructure;

namespace Patina.CodeFixes.Tests;

/// <summary>
/// Fixes for declarations (#42): make a [Recyclable] or [NativeObject] type partial (PAT036, PAT043), mark an async
/// method or iterator [NoGC(false)] (PAT053), and own a receiver before consuming it (PAT028).
/// </summary>
public class DeclarationFixTests
{
    [Fact]
    public Task A_Recyclable_Class_Is_Made_Partial() => VerifyFix<GenerationFixer>.RunAsync(
        """
        using Patina.Runtime;

        [Recyclable]
        public sealed class {|PAT036:Node|}
        {
            public int Key;
        }
        """,
        """
        using Patina.Runtime;

        [Recyclable]
        public sealed partial class Node
        {
            public int Key;
        }
        """,
        EquivalenceKeys.MakePartial);

    [Fact]
    public Task A_Static_Recyclable_Class_Is_Not_Made_Partial() => VerifyFix<GenerationFixer>.NotOfferedAsync(
        """
        using Patina.Runtime;

        [Recyclable]
        public static class {|PAT036:Node|}
        {
        }
        """,
        EquivalenceKeys.MakePartial);

    [Fact]
    public Task A_Native_Object_Is_Made_Partial() => VerifyFix<GenerationFixer>.RunAsync(
        """
        using Patina.Runtime.Native;

        [NativeObject]
        public struct {|PAT043:Point|}
        {
            public int X;
        }
        """,
        """
        using Patina.Runtime.Native;

        [NativeObject]
        public partial struct Point
        {
            public int X;
        }
        """,
        EquivalenceKeys.MakePartial,
        test => test.TestState.AdditionalReferences.Add(Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(Patina.Runtime.Native.NativeArena).Assembly.Location)));

    [Fact]
    public Task An_Async_NoGC_Method_Becomes_NoGC_False() => VerifyFix<NoGCFalseFixer>.RunAsync(
        """
        using System.Threading.Tasks;
        using Patina;

        [NoGC]
        public static class C
        {
            public static async Task {|PAT053:Run|}() => await Task.Yield();

            [NoGC]
            public static async Task {|PAT053:Marked|}() => await Task.Yield();
        }
        """,
        """
        using System.Threading.Tasks;
        using Patina;

        [NoGC]
        public static class C
        {
            [NoGC(false)] public static async Task Run() => await Task.Yield();

            [NoGC(false)]
            public static async Task Marked() => await Task.Yield();
        }
        """,
        EquivalenceKeys.NoGCFalse);

    [Fact]
    public Task A_Chain_Off_A_Local_Starts_From_Own_Give() => VerifyFix<ConsumedBorrowFixer>.RunAsync(
        Builder + """

        static class Use
        {
            static Request Make()
            {
                var {|PAT001:b|} = new RequestBuilder();
                return {|PAT028:b.Url("x")|}.Build();
            }
        }
        """,
        Builder + """

        static class Use
        {
            static Request Make()
            {
                var b = new RequestBuilder();
                return Own.Give(b).Url("x").Build();
            }
        }
        """,
        EquivalenceKeys.InsertGive);

    [Fact]
    public Task A_Borrowed_Parameter_Is_Marked_Owns() => VerifyFix<ConsumedBorrowFixer>.RunAsync(
        Builder + """

        static class Use
        {
            static Request Make(RequestBuilder b) => {|PAT028:b|}.Build();
        }
        """,
        Builder + """

        static class Use
        {
            static Request Make([Owns] RequestBuilder b) => b.Build();
        }
        """,
        EquivalenceKeys.MarkOwns);

    private const string Builder = """
        using System;
        using Patina;

        public sealed class Request { }

        [Owned]
        public sealed class RequestBuilder : IDisposable
        {
            [return: This] public RequestBuilder Url(string url) => this;

            [Consuming]
            public Request Build()
            {
                Dispose();
                return new Request();
            }

            public void Dispose() { }
        }
        """;
}
