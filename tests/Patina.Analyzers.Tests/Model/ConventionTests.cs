using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Patina.Analyzers.Model;
using Patina.Analyzers.Tests.Infrastructure;

namespace Patina.Analyzers.Tests.Model;

/// <summary>Default conventions and annotations on user code.</summary>
public class ConventionTests
{
    private const string Source = """
        using System;
        using System.IO;
        using System.Threading.Tasks;
        using Patina;

        [Owned] public sealed class Res : IDisposable { public void Dispose() { } }
        [Owned] public interface IResource : IDisposable { }
        public sealed class ResImpl : IResource { public void Dispose() { } }
        public class Plain : IDisposable { public void Dispose() { } }
        public class DerivedRes : Base { }
        [Owned] public class Base : IDisposable { public void Dispose() { } }
        public sealed class Generic<T> where T : IResource { public T Make() => default!; }

        public class Factory
        {
            public Res CreateRes() => new Res();
            public Res OpenRes() => new Res();
            public Res RentRes() => new Res();
            public Res BuildRes() => new Res();
            public Res CloneRes() => new Res();
            public Res Created() => new Res();
            public Res Builder() => new Res();
            public Res GetRes() => new Res();
            public static Res Make() => new Res();
            public Res Current => new Res();
            [return: Borrowed] public Res CreateBorrowed() => new Res();
            [return: Owned] public Res Fetch() => new Res();
            [return: Owned] public Task<Res> FetchAsync() => Task.FromResult(new Res());
            public Task<Res> CreateAsync() => Task.FromResult(new Res());
            public string CreateName() => "";
            public Plain CreatePlain() => new Plain();
            public void Sink([Owns] Res r, [Borrowed] Res b, Res c) { }
            [Releases] public void Shutdown() { }
            [Releases(nameof(r))] public void Give(Res r) { }
            public bool TryAdd([OwnsWhen(true)] Res r) => true;
            public bool TryReject([OwnsWhen(false)] Res r, [Owns] Res always) => false;
        }

        public class Holder : IDisposable
        {
            [Owns] private Res _owned = new Res();
            private Res _borrowed = new Res();
            [Owns] public Res Auto { get; } = new Res();
            public void Dispose() { }
        }

        public interface IPool { [Releases(nameof(r))] void Return(Res r); }
        """;

    private static async Task<(OwnershipModel Model, Compilation Compilation)> CreateAsync()
    {
        var compilation = await TestCompilation.CreateAsync(Source);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return (OwnershipModel.Create(compilation, default, default), compilation);
    }

    private static IMethodSymbol Method(Compilation compilation, string type, string name)
        => (IMethodSymbol)compilation.GetTypeByMetadataName(type)!.GetMembers(name).Single();

    [Theory]
    [InlineData("CreateRes", "Owned")]
    [InlineData("OpenRes", "Owned")]
    [InlineData("RentRes", "Owned")]
    [InlineData("BuildRes", "Owned")]
    [InlineData("CloneRes", "Owned")]
    [InlineData("Created", "Borrowed")]
    [InlineData("Builder", "Borrowed")]
    [InlineData("GetRes", "Borrowed")]
    [InlineData("Make", "Owned")]
    [InlineData("get_Current", "Borrowed")]
    [InlineData("CreateBorrowed", "Borrowed")]
    [InlineData("Fetch", "Owned")]
    [InlineData("FetchAsync", "Owned")]
    [InlineData("CreateAsync", "Owned")]
    [InlineData("CreateName", "Borrowed")]
    [InlineData("CreatePlain", "Borrowed")]
    public async Task Return_Conventions(string method, string expected)
    {
        var (model, compilation) = await CreateAsync();
        Assert.Equal(expected, model.GetMethodOwnership(Method(compilation, "Factory", method)).Returns.ToString());
    }

    [Fact]
    public async Task TrackAll_Makes_Plain_Disposable_Factories_Owned()
    {
        var (model, compilation) = await CreateAsync();
        Assert.Equal(ReturnOwnership.Owned, model.GetMethodOwnership(Method(compilation, "Factory", "CreatePlain"), DisposableTracking.All).Returns);
    }

    [Theory]
    [InlineData("Plain", "OptIn", false)]
    [InlineData("Plain", "Source", true)]
    [InlineData("Plain", "All", true)]
    [InlineData("System.IO.MemoryStream", "Source", false)]
    [InlineData("System.Diagnostics.Activity", "Source", false)]
    public async Task Source_Disposables_Are_Tracked_By_Default(string type, string tracking, bool expected)
    {
        var (model, compilation) = await CreateAsync();
        var level = (DisposableTracking)System.Enum.Parse(typeof(DisposableTracking), tracking);
        Assert.Equal(expected, model.IsTracked(compilation.GetTypeByMetadataName(type), level));
    }

    [Fact]
    public async Task Async_Factories_Own_The_Awaited_Result()
    {
        var (model, compilation) = await CreateAsync();
        Assert.True(model.GetMethodOwnership(Method(compilation, "Factory", "CreateAsync")).ReturnIsAwaited);
        Assert.False(model.GetMethodOwnership(Method(compilation, "Factory", "CreateRes")).ReturnIsAwaited);
    }

    [Theory]
    [InlineData("Res", true)]
    [InlineData("IResource", true)]
    [InlineData("ResImpl", true)]
    [InlineData("Base", true)]
    [InlineData("DerivedRes", true)]
    [InlineData("Plain", false)]
    public async Task Owned_Attribute_Tracks_Types_Subtypes_And_Implementations(string type, bool expected)
    {
        var (model, compilation) = await CreateAsync();
        Assert.Equal(expected, model.IsTracked(compilation.GetTypeByMetadataName(type)));
    }

    [Fact]
    public async Task Type_Parameter_Constrained_To_Tracked_Interface_Is_Tracked()
    {
        var (model, compilation) = await CreateAsync();
        var generic = compilation.GetTypeByMetadataName("Generic`1")!;
        Assert.True(model.IsTracked(generic.TypeParameters[0]));
    }

    [Fact]
    public async Task Parameter_Annotations()
    {
        var (model, compilation) = await CreateAsync();
        var sink = model.GetMethodOwnership(Method(compilation, "Factory", "Sink"));
        Assert.Equal(ParameterOwnershipKind.Owns, sink.GetParameter(0).Kind);
        Assert.Equal(ParameterOwnershipKind.Borrows, sink.GetParameter(1).Kind);
        Assert.Equal(ParameterOwnershipKind.Borrows, sink.GetParameter(2).Kind);
    }

    [Fact]
    public async Task Releases_Attributes()
    {
        var (model, compilation) = await CreateAsync();
        Assert.True(model.GetMethodOwnership(Method(compilation, "Factory", "Shutdown")).ReleasesReceiver);
        Assert.Equal(ParameterOwnershipKind.Releases, model.GetMethodOwnership(Method(compilation, "Factory", "Give")).GetParameter(0).Kind);
        Assert.Equal(ParameterOwnershipKind.Releases, model.GetMethodOwnership(Method(compilation, "IPool", "Return")).GetParameter(0).Kind);
        Assert.True(model.GetMethodOwnership(Method(compilation, "Res", "Dispose")).ReleasesReceiver);
    }

    [Fact]
    public async Task OwnsWhen()
    {
        var (model, compilation) = await CreateAsync();
        var tryAdd = model.GetMethodOwnership(Method(compilation, "Factory", "TryAdd")).GetParameter(0);
        Assert.Equal(ParameterOwnershipKind.OwnsWhen, tryAdd.Kind);
        Assert.True(tryAdd.WhenReturns);

        var tryReject = model.GetMethodOwnership(Method(compilation, "Factory", "TryReject"));
        Assert.Equal(ParameterOwnershipKind.OwnsWhen, tryReject.GetParameter(0).Kind);
        Assert.False(tryReject.GetParameter(0).WhenReturns);
        Assert.Equal(ParameterOwnershipKind.Owns, tryReject.GetParameter(1).Kind);
    }

    [Fact]
    public async Task Owns_Fields_And_Properties()
    {
        var (_, compilation) = await CreateAsync();
        var holder = compilation.GetTypeByMetadataName("Holder")!;
        Assert.True(OwnershipModel.IsOwnsMember(holder.GetMembers("_owned").Single()));
        Assert.False(OwnershipModel.IsOwnsMember(holder.GetMembers("_borrowed").Single()));
        Assert.True(OwnershipModel.IsOwnsMember(holder.GetMembers("Auto").Single()));
    }

    [Fact]
    public async Task Own_Helpers_Are_Recognized()
    {
        var (_, compilation) = await CreateAsync();
        var own = compilation.GetTypeByMetadataName("Patina.Own")!;
        var give = (IMethodSymbol)own.GetMembers("Give").Single(); // one Own.Give, which clears its source
        Assert.Equal(RefKind.In, give.Parameters[0].RefKind);
        Assert.Equal(OwnHelper.Give, OwnershipModel.GetOwnHelper(give));
        Assert.Equal(OwnHelper.Take, OwnershipModel.GetOwnHelper((IMethodSymbol)own.GetMembers("Take").Single()));
        Assert.Equal(OwnHelper.Escape, OwnershipModel.GetOwnHelper((IMethodSymbol)own.GetMembers("Escape").Single()));
        Assert.Equal(OwnHelper.Forget, OwnershipModel.GetOwnHelper((IMethodSymbol)own.GetMembers("Forget").Single()));
    }

    [Theory]
    [InlineData("Create", true)]
    [InlineData("CreateAsync", true)]
    [InlineData("Open", true)]
    [InlineData("OpenRead", true)]
    [InlineData("Rent", true)]
    [InlineData("Clone", true)]
    [InlineData("Build", true)]
    [InlineData("Created", false)]
    [InlineData("Opener", false)]
    [InlineData("Builder", false)]
    [InlineData("Get", false)]
    public void Factory_Name_Convention(string name, bool expected)
        => Assert.Equal(expected, OwnershipModel.HasOwnedFactoryName(name));
}
