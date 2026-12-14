using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;
using static Patina.Analyzers.Tests.Rules.Builders;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Receiver contracts: a fluent builder whose <c>[ReturnsThis]</c> setters return the receiver and whose
/// <c>[ConsumesThis]</c> <c>Build()</c> takes it, plus an owned struct with a consuming <c>Complete()</c>.
/// </summary>
internal static class Builders
{
    public static DiagnosticResult Error(string id) => new(id, DiagnosticSeverity.Error);

    public static string Members(string members) => Code.Members(members) + """

        public sealed class Request
        {
            public Request(string url, int body) { }
        }

        [Owned]
        public sealed class RequestBuilder : IDisposable
        {
            private string _url = "";
            private int _body;

            [ReturnsThis]
            public RequestBuilder Url(string url) { _url = url; return this; }

            [ReturnsThis]
            public RequestBuilder Body(int body)
            {
                _body = body;
                return this;
            }

            [ConsumesThis]
            public Request Build()
            {
                var request = new Request(_url, _body);
                Dispose();
                return request;
            }

            public void Dispose() { }
        }

        [Owned]
        public struct Ticket : IDisposable
        {
            public readonly void Touch() { }

            [ConsumesThis]
            public void Complete() => Dispose();

            public void Dispose() { }
        }
        """;
}

public class ConsumesThisCallSiteTests
{
    [Fact]
    public Task Fluent_Chain_On_A_Temporary_Is_Clean() => VerifyAnalyzerAsync(Builders.Members("""
        Request Chain() => new RequestBuilder().Url("x").Body(10).Build();

        Request ThroughALocal()
        {
            var b = new RequestBuilder();
            b.Url("x").Body(10);
            return b.Build();
        }

        Request ResultOfATemporaryIsTheOwner()
        {
            var b = new RequestBuilder().Url("x");
            return b.Build();
        }

        Request MovedIntoTheChain()
        {
            var b = new RequestBuilder();
            return Own.Move(b).Url("x").Build();
        }

        Request OwnsParameter([Owns] RequestBuilder b) => b.Build();
        """));

    [Fact]
    public Task Use_After_Consume_Is_Reported() => VerifyAnalyzerAsync(
        Builders.Members("""
            void M()
            {
                var b = new RequestBuilder();
                b.Url("x");
                b.Build();
                {|#0:b|}.Url("y");
            }
            """),
        Error("PAT002").WithLocation(0).WithArguments("b", "consumed by 'Build()'"));

    [Fact]
    public Task Consumed_Twice_Or_On_Some_Path() => VerifyAnalyzerAsync(Builders.Members("""
        void Twice()
        {
            var b = new RequestBuilder();
            b.Build();
            {|PAT002:b|}.Build();
        }

        void SomePath(bool flag)
        {
            var b = new RequestBuilder();
            if (flag) b.Build();
            {|PAT003:b|}.Url("y");
            {|PAT003:b|}.Dispose();
        }

        void NeverConsumed()
        {
            var {|PAT001:b|} = new RequestBuilder();
            b.Url("x");
        }
        """));

    [Fact]
    public Task Owned_Struct_Receiver_Is_Moved() => VerifyAnalyzerAsync(Builders.Members("""
        void M()
        {
            var ticket = new Ticket();
            ticket.Touch();
            ticket.Complete();
            {|PAT002:ticket|}.Touch();
        }

        void Clean()
        {
            var ticket = new Ticket();
            ticket.Complete();
        }
        """));

    [Fact]
    public Task Borrowed_Receivers_Are_Reported() => VerifyAnalyzerAsync(Builders.Members("""
        RequestBuilder? _builder;

        RequestBuilder Property { get; } = null!;

        Request InParameter(in RequestBuilder b) => {|PAT028:b|}.Build();

        Request RefParameter(ref Ticket t) { {|PAT028:t|}.Complete(); return null!; }

        Request BorrowedParameter(RequestBuilder b) => {|PAT028:b|}.Build();

        Request Field() => {|PAT028:_builder|}!.Build();

        Request FieldProperty() => {|PAT028:Property|}.Build();

        Request ChainOnALocal()
        {
            var b = new RequestBuilder();
            var request = {|PAT028:b.Url("x")|}.Build();
            b.Dispose();
            return request;
        }

        Request FieldTakenOut() => Own.Take(ref _builder)!.Build();
        """));

    [Fact]
    public Task Borrowed_Message() => VerifyAnalyzerAsync(
        Builders.Members("""
            Request M(in RequestBuilder b) => {|#0:b|}.Build();
            """),
        Diagnostic("PAT028").WithLocation(0).WithArguments("Build", "'b' is a 'in' parameter, a borrow of the caller's value"));

    [Fact]
    public Task Chain_Message() => VerifyAnalyzerAsync(
        Builders.Members("""
            Request M([Owns] RequestBuilder {|#1:b|}) => {|#0:b.Url("x")|}.Build();
            """),
        Diagnostic("PAT028").WithLocation(0).WithArguments(
            "Build",
            "'Url' returns its receiver ([ReturnsThis]), so its result is a borrow of 'b'; consume 'b' itself, or start the chain from Own.Move(b)"),
        Diagnostic("PAT001").WithLocation(1).WithArguments("b"));

    [Fact]
    public Task This_In_A_Borrowing_Method() => VerifyAnalyzerAsync(Code.Members("""
        [Owned]
        sealed class Job : IDisposable
        {
            [ConsumesThis]
            public void Finish() => Dispose();

            [ConsumesThis]
            public void Retire() => Finish();

            public void Cancel() => {|PAT028:Finish|}();

            public void Dispose() { }
        }
        """));
}

public class ConsumesThisBodyTests
{
    [Fact]
    public Task This_Must_Be_Released_Moved_Or_Emptied() => VerifyAnalyzerAsync(Code.Members("""
        [Owned]
        sealed class Connection : IDisposable
        {
            private int _id;

            [ConsumesThis]
            public void Close() => Dispose();

            [ConsumesThis]
            public Connection Handover() => this;

            [ConsumesThis]
            public void HandOff() => Keep(this);

            [ConsumesThis]
            public int {|PAT001:Leak|}() => _id;

            [ConsumesThis]
            public int UseAfterRelease()
            {
                Dispose();
                return {|PAT002:_id|};
            }

            public void Dispose() { }

            static void Keep([Owns] Connection c) => c.Dispose();
        }
        """));

    [Fact]
    public Task Leak_Message_Names_This() => VerifyAnalyzerAsync(
        Code.Members("""
            [Owned]
            sealed class Connection : IDisposable
            {
                [ConsumesThis]
                public void {|#0:Leak|}() { }

                public void Dispose() { }
            }
            """),
        Diagnostic("PAT001").WithLocation(0).WithArguments("this"));

    [Fact]
    public Task Moving_Every_Owned_Field_Out_Discharges_This() => VerifyAnalyzerAsync(Code.Members("""
        [Owned]
        sealed class Holder : IDisposable
        {
            [Owns] private Stream? _stream;

            [ConsumesThis]
            public Stream? TakeStream() => Own.Take(ref _stream);

            [ConsumesThis]
            public void ReleaseStream() => _stream?.Dispose();

            [ConsumesThis]
            public int {|PAT001:Peek|}() => _stream!.ReadByte();

            public void Dispose() => _stream?.Dispose();
        }
        """));

    [Fact]
    public Task Struct_This() => VerifyAnalyzerAsync(Code.Members("""
        [Owned]
        struct Slot : IDisposable
        {
            [ConsumesThis]
            public void Complete() => Dispose();

            [ConsumesThis]
            public void {|PAT001:Forget|}() { }

            public void Dispose() { }
        }
        """));
}

public class PAT027_InvalidConsumesThisTests
{
    [Fact]
    public Task Static_And_Untracked_Types() => VerifyAnalyzerAsync(Code.Members("""
        [Owned]
        sealed class Tracked : IDisposable
        {
            [{|PAT027:ConsumesThis|}]
            public static void Make() { }

            public void Dispose() { }
        }

        sealed class Plain
        {
            [{|#0:ConsumesThis|}]
            public void Build() { }
        }
        """),
        Error("PAT027").WithLocation(0).WithArguments("Build", "'Plain' is not tracked by Patina, so its values have no owner to move; mark it [Owned] or make it disposable"));
}

public class PAT029_ReturnsThisTests
{
    [Fact]
    public Task Body_Must_Return_This() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Fluent
        {
            [ReturnsThis]
            public Fluent Good() => this;

            [ReturnsThis]
            public Fluent Branches(bool flag)
            {
                if (flag) return this;
                return (this);
            }

            [ReturnsThis]
            public object AsBase() => this;

            [ReturnsThis]
            public Fluent Other() => {|#0:new Fluent()|};

            [ReturnsThis]
            public Fluent SomePath(bool flag)
            {
                if (flag) return {|PAT029:new Fluent()|};
                return this;
            }

            [ReturnsThis]
            public Fluent Throws() => throw new InvalidOperationException();

            [ReturnsThis]
            public Fluent LambdaReturnsAreNotChecked()
            {
                Func<Fluent> make = () => new Fluent();
                return this;
            }
        }
        """),
        Error("PAT029").WithLocation(0).WithArguments("Other", "must return 'this' on every path, but returns 'new Fluent()'"));

    [Fact]
    public Task Signature_Must_Return_The_Receiver() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Fluent
        {
            [ReturnsThis]
            public void {|PAT029:Void|}() { }

            [ReturnsThis]
            public static Fluent {|PAT029:Static|}() => new Fluent();

            [ReturnsThis]
            public string {|#0:Text|}() => {|PAT029:""|};
        }

        abstract class Builder<TSelf> where TSelf : Builder<TSelf>
        {
            [ReturnsThis]
            public TSelf Step() => (TSelf)this;
        }
        """),
        Error("PAT029").WithLocation(0).WithArguments("Text", "returns 'string', which is not 'Fluent' or a base type or interface of it"));
}

public class PAT030_ReturnsThisOverrideTests
{
    [Fact]
    public Task Overrides_And_Implementations_Must_Satisfy_It() => VerifyAnalyzerAsync(Code.Members("""
        interface IFluent
        {
            [ReturnsThis]
            IFluent Step();
        }

        sealed class Satisfies : IFluent
        {
            public IFluent Step() => this;
        }

        sealed class Marked : IFluent
        {
            [ReturnsThis]
            public IFluent Step() => {|PAT029:new Marked()|};
        }

        sealed class Breaks : IFluent
        {
            public IFluent Step() => {|#0:new Breaks()|};
        }

        sealed class Explicit : IFluent
        {
            IFluent IFluent.Step() => {|PAT030:new Explicit()|};
        }

        abstract class Base
        {
            [ReturnsThis]
            public abstract Base Step();
        }

        sealed class Derived : Base
        {
            public override Base Step() => {|#1:new Derived()|};
        }

        sealed class DerivedSatisfies : Base
        {
            public override Base Step() => this;
        }
        """),
        Error("PAT030").WithLocation(0).WithArguments("Step", "implements", "IFluent.Step", "new Breaks()"),
        Error("PAT030").WithLocation(1).WithArguments("Step", "overrides", "Base.Step", "new Derived()"));

    [Fact]
    public Task Inherited_Contract_Applies_At_Call_Sites() => VerifyAnalyzerAsync(Code.Members("""
        [Owned]
        interface IStep : IDisposable
        {
            [ReturnsThis]
            IStep Next();
        }

        sealed class Step : IStep
        {
            public IStep Next() => this;

            public void Dispose() { }
        }

        void M()
        {
            using var step = new Step();
            step.Next();
            {|PAT008:new Step().Next()|};
        }
        """));
}

public class PAT031_ConsumesThisAndReturnsThisTests
{
    [Fact]
    public Task Both_Attributes_Are_Reported() => VerifyAnalyzerAsync(Code.Members("""
        [Owned]
        sealed class Fluent : IDisposable
        {
            [{|#0:ConsumesThis|}, ReturnsThis]
            public Fluent Both() => this;

            [{|PAT031:ConsumesThis|}]
            [ReturnsThis]
            public Fluent Separate() => this;

            public void Dispose() { }
        }
        """),
        Error("PAT031").WithLocation(0).WithArguments("Both"));
}

public class ReturnsThisCallSiteTests
{
    [Fact]
    public Task Result_On_A_Variable_Is_A_Borrow() => VerifyAnalyzerAsync(Builders.Members("""
        void Discarded()
        {
            using var b = new RequestBuilder();
            b.Url("x");
            var alias = b.Body(1);
            alias.Url("y");
        }

        void TemporaryDiscarded()
        {
            {|PAT008:new RequestBuilder().Url("x")|};
        }

        void TemporaryOwnerLeaks()
        {
            var {|PAT001:b|} = new RequestBuilder().Url("x");
        }
        """));
}
