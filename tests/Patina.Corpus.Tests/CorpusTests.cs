using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;

namespace Patina.Corpus.Tests;

public class CorpusTests
{
    private static string CorpusDirectory => Path.Combine(AppContext.BaseDirectory, "Corpus");

    public static IEnumerable<object[]> Files()
        => Directory.EnumerateFiles(CorpusDirectory, "*.cs")
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .Select(name => new object[] { name! });

    [Fact]
    public void Corpus_Is_Not_Empty() => Assert.NotEmpty(Files());

    [Theory]
    [MemberData(nameof(Files))]
    public Task Corpus_File_Has_No_Diagnostics(string file)
        => Verify.VerifyAnalyzerAsync(
            File.ReadAllText(Path.Combine(CorpusDirectory, file)),
            test =>
            {
                // Corpus types may declare ': IDisposable' and leave Dispose to Patina's generator.
                test.Generators.Add(typeof(Patina.Generators.DisposeGenerator));
                test.TestBehaviors |= Microsoft.CodeAnalysis.Testing.TestBehaviors.SkipGeneratedSourcesCheck;

                // PAT019 lists unverified assertions; it is an audit inventory, not a false positive.
                test.TestState.AnalyzerConfigFiles.Add(("/.editorconfig", """
                    root = true

                    [*.cs]
                    dotnet_diagnostic.PAT019.severity = none
                    """));
            });
}
