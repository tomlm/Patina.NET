using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Patina.Analyzers.Model;
using Patina.Analyzers.Tests.Infrastructure;

namespace Patina.Analyzers.Tests.Model;

public class ManifestTests
{
    /// <summary>Packages the built-in manifest has entries for, outside the .NET 8 reference assemblies.</summary>
    private static readonly string[] OptionalPackages =
    {
        "System.Threading.Lock", "System.IO.Pipelines.", "System.IO.Hashing.", "Microsoft.Extensions.ObjectPool.", "CommunityToolkit.", "Patina.Runtime.Native.",
        "Microsoft.Extensions.DependencyInjection.", "Microsoft.Extensions.Logging.", "Microsoft.EntityFrameworkCore.",
    };

    [Fact]
    public void BuiltIn_Manifest_Loads()
        => Assert.True(OwnershipManifest.BuiltIn.Count > 100);

    [Fact]
    public async Task Every_BuiltIn_Entry_Resolves_Against_Net80()
    {
        var compilation = (await TestCompilation.CreateAsync()).AddReferences(TestCompilation.RuntimeReference);
        var unresolved = new List<string>();
        foreach (var entry in OwnershipManifest.BuiltIn.Entries)
        {
            if (DocumentationCommentId.GetFirstSymbolForDeclarationId(entry.Id, compilation) is not null
                || OptionalPackages.Any(prefix => entry.Id.Substring(2).StartsWith(prefix, StringComparison.Ordinal)))
            {
                continue; // resolved, or a package a project may not reference (its entries apply when it does)
            }

            // Overload-agnostic method entry: M:Type.Name with no parameter list.
            var lastDot = entry.Id.LastIndexOf('.');
            var type = lastDot > 2
                ? DocumentationCommentId.GetFirstSymbolForDeclarationId("T:" + entry.Id.Substring(2, lastDot - 2), compilation) as INamedTypeSymbol
                : null;
            // A generic method's name ends with its arity (``1).
            var name = lastDot > 2 ? entry.Id.Substring(lastDot + 1) : "";
            var arity = name.IndexOf("``", StringComparison.Ordinal);
            if (arity > 0)
            {
                name = name.Substring(0, arity);
            }

            if (entry.Id.StartsWith("M:") && type is not null && type.GetMembers(name).OfType<IMethodSymbol>().Any())
            {
                continue;
            }

            unresolved.Add(entry.Id);
        }

        Assert.Empty(unresolved);
    }

    [Fact]
    public async Task Conditional_Ownership_Parameters_Exist()
    {
        var compilation = await TestCompilation.CreateAsync();
        foreach (var entry in OwnershipManifest.BuiltIn.Entries)
        {
            foreach (var argument in entry.Arguments)
            {
                if (argument.Value.ConditionParameter is not { } name)
                {
                    continue;
                }

                var method = (IMethodSymbol)DocumentationCommentId.GetFirstSymbolForDeclarationId(entry.Id, compilation)!;
                Assert.True(method.Parameters.Any(p => p.Name == name), $"{entry.Id} has no parameter '{name}'");
            }
        }
    }

    [Fact]
    public void Parse_Reads_All_Keys()
    {
        var text = SourceText.From("""
            # comment
            T:My.Handle tracked=true   # trailing comment
            M:My.Pool.Get(System.Int32) returns=rental
            M:My.Pool.Put(System.Byte[]) arg0=releases-rental
            M:My.Wrapper.#ctor(System.IO.Stream,System.Boolean) arg0=owns-unless:leaveOpen
            M:My.Wrapper.#ctor(System.IO.Stream,System.Int32,System.Boolean) arg0=owns-if:owns arg1=borrows
            M:My.Conn.Shutdown this=releases
            M:My.Factory.Make returns=owned
            M:My.Queue.TryEnqueue(System.IO.Stream) arg0=owns-when:true
            M:My.Work.Each borrowed=body,init
            """);
        var errors = new List<ManifestError>();
        var entries = OwnershipManifest.Parse(text, "test.patina.txt", errors).ToDictionary(e => e.Id);

        Assert.Empty(errors);
        Assert.Equal(9, entries.Count);
        var ownsWhen = entries["M:My.Queue.TryEnqueue(System.IO.Stream)"].Arguments[0];
        Assert.Equal(ParameterOwnershipKind.OwnsWhen, ownsWhen.Kind);
        Assert.True(ownsWhen.WhenReturns);
        Assert.True(entries["T:My.Handle"].Tracked);
        Assert.Equal(ReturnOwnership.Owned, entries["M:My.Pool.Get(System.Int32)"].Returns);
        Assert.Equal(ParameterOwnershipKind.Releases, entries["M:My.Pool.Put(System.Byte[])"].Arguments[0].Kind);
        var ownsUnless = entries["M:My.Wrapper.#ctor(System.IO.Stream,System.Boolean)"].Arguments[0];
        Assert.Equal(ParameterOwnershipKind.OwnsUnless, ownsUnless.Kind);
        Assert.Equal("leaveOpen", ownsUnless.ConditionParameter);
        var ownsIf = entries["M:My.Wrapper.#ctor(System.IO.Stream,System.Int32,System.Boolean)"];
        Assert.Equal(ParameterOwnershipKind.OwnsIf, ownsIf.Arguments[0].Kind);
        Assert.Equal(ParameterOwnershipKind.Borrows, ownsIf.Arguments[1].Kind);
        Assert.True(entries["M:My.Conn.Shutdown"].ReleasesReceiver);
        Assert.Equal(ReturnOwnership.Owned, entries["M:My.Factory.Make"].Returns);
        Assert.Equal(new[] { "body", "init" }, entries["M:My.Work.Each"].BorrowedNames.OrderBy(n => n));
        Assert.Equal(new[] { 1 }, ownsIf.BorrowedOrdinals);
    }

    [Theory]
    [InlineData("X:My.Type tracked=true", "not a type (T:), method (M:) or property (P:)")]
    [InlineData("T:My.Type", "has no ownership facts")]
    [InlineData("T:My.Type tracked=maybe", "Unknown value 'maybe'")]
    [InlineData("T:My.Type returns=owned", "Unknown type key 'returns'")]
    [InlineData("M:My.Type.M returns=yes", "Unknown value 'yes' for 'returns'")]
    [InlineData("M:My.Type.M argX=owns", "Unknown method key 'argX'")]
    [InlineData("M:My.Type.M arg0=steals", "Unknown value 'steals' for 'arg0'")]
    [InlineData("M:My.Type.M this=frees", "Unknown value 'frees' for 'this'")]
    [InlineData("M:My.Type.M owned", "is not a key=value pair")]
    [InlineData("M:My.Type.M arg0=owns-unless:", "Unknown value 'owns-unless:'")]
    [InlineData("M:My.Type.M borrowed=body,", "Empty parameter name in 'borrowed=body,'")]
    public void Parse_Reports_Invalid_Lines(string line, string message)
    {
        var errors = new List<ManifestError>();
        var entries = OwnershipManifest.Parse(SourceText.From(line), "bad.patina.txt", errors);
        Assert.Empty(entries);
        var error = Assert.Single(errors);
        Assert.Contains(message, error.Message);
        Assert.Equal("bad.patina.txt", error.Path);
    }

    [Fact]
    public async Task User_Manifest_Overrides_BuiltIn_And_Adds_Entries()
    {
        var compilation = await TestCompilation.CreateAsync("""
            namespace My
            {
                public sealed class Handle : System.IDisposable { public void Dispose() { } }
                public static class Native { public static System.IntPtr Open() => default; public static void Close(System.IntPtr p) { } }
            }
            """);
        var files = ImmutableArray.Create<AdditionalText>(
            new InMemoryAdditionalText("my.patina.txt", """
                T:System.IO.MemoryStream tracked=true
                T:My.Handle tracked=true
                M:My.Native.Open returns=owned
                M:My.Native.Close(System.IntPtr) arg0=releases
                """),
            new InMemoryAdditionalText("notes.txt", "T:System.IO.Stream tracked=false"));

        var model = OwnershipModel.Create(compilation, files, CancellationToken.None);

        Assert.Empty(model.ManifestErrors);
        Assert.True(model.IsTracked(compilation.GetTypeByMetadataName("System.IO.MemoryStream")));
        Assert.True(model.IsTracked(compilation.GetTypeByMetadataName("My.Handle")));
        Assert.True(model.IsTracked(compilation.GetTypeByMetadataName("System.IO.FileStream")), "non-manifest AdditionalFiles are ignored");
        var native = compilation.GetTypeByMetadataName("My.Native")!;
        Assert.Equal(ReturnOwnership.Owned, model.GetMethodOwnership((IMethodSymbol)native.GetMembers("Open").Single()).Returns);
        Assert.Equal(ParameterOwnershipKind.Releases, model.GetMethodOwnership((IMethodSymbol)native.GetMembers("Close").Single()).GetParameter(0).Kind);
        Assert.False(OwnershipManifest.BuiltIn.TryGet("T:My.Handle", out _), "the built-in manifest is never mutated");
    }

    [Fact]
    public Task Invalid_User_Manifest_Line_Reports_PAT900()
        => Verify.VerifyAnalyzerAsync(
            "class C { }",
            test =>
            {
                test.TestState.AdditionalFiles.Add(("custom.patina.txt", """
                    T:System.IO.Stream tracked=true
                    M:System.IO.File.OpenRead(System.String) returns=yes
                    """));
                test.ExpectedDiagnostics.Add(Verify.Diagnostic("PAT900")
                    .WithSpan("custom.patina.txt", 2, 42, 2, 53)
                    .WithArguments("Unknown value 'yes' for 'returns'; expected 'owned', 'borrowed', or 'rental'"));
            });

    private sealed class InMemoryAdditionalText : AdditionalText
    {
        private readonly SourceText _text;

        public InMemoryAdditionalText(string path, string text)
        {
            Path = path;
            _text = SourceText.From(text);
        }

        public override string Path { get; }

        public override SourceText GetText(CancellationToken cancellationToken = default) => _text;
    }
}
