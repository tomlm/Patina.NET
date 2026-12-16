using System.Threading.Tasks;
using Patina.CodeFixes.Infrastructure;

namespace Patina.CodeFixes.Tests;

/// <summary>PAT052: vouch for a library member in the project's manifest.</summary>
public class NoGCFixTests
{
    private const string Source = """
        using System;
        using Patina;

        public static class C
        {
            [NoGC]
            public static int Run() => {|PAT052:Environment.ProcessorCount|};
        }
        """;

    private const string Fixed = """
        using System;
        using Patina;

        public static class C
        {
            [NoGC]
            public static int Run() => Environment.ProcessorCount;
        }
        """;

    [Fact]
    public Task Appends_To_The_Projects_Manifest() => VerifyFix<NoGCManifestFixer>.RunAsync(
        Source,
        Fixed,
        EquivalenceKeys.AddToManifest,
        test =>
        {
            test.TestState.AdditionalFiles.Add(("/0/app.patina.txt", "# Our facts\n"));
            test.FixedState.AdditionalFiles.Add(("/0/app.patina.txt", "# Our facts\nM:System.Environment.get_ProcessorCount nogc=true\n"));
        });

    [Fact]
    public Task Starts_A_Manifest_When_The_Project_Has_None() => VerifyFix<NoGCManifestFixer>.RunAsync(
        Source,
        Fixed,
        EquivalenceKeys.AddToManifest,
        test => test.FixedState.AdditionalFiles.Add((
            "NoGC.patina.txt",
            "# Members this project's [NoGC] code may call: they make no GC allocations (see Patina's docs/NoGC.md).\nM:System.Environment.get_ProcessorCount nogc=true\n")));

    [Fact]
    public Task Appends_To_The_Projects_Own_Manifest_Not_A_Dependencys() => VerifyFix<NoGCManifestFixer>.RunAsync(
        Source,
        Fixed,
        EquivalenceKeys.AddToManifest,
        test =>
        {
            // A package's manifest comes first among the additional files; the project's own is under its directory.
            test.SolutionTransforms.Add((solution, projectId) => solution.WithProjectFilePath(projectId, "/0/Test.csproj"));
            test.TestState.AdditionalFiles.Add(("/packages/lib/1.0.0/patina/Lib.patina.txt", "# Lib's facts\n"));
            test.TestState.AdditionalFiles.Add(("/0/app.patina.txt", "# Our facts\n"));
            test.FixedState.AdditionalFiles.Add(("/packages/lib/1.0.0/patina/Lib.patina.txt", "# Lib's facts\n"));
            test.FixedState.AdditionalFiles.Add(("/0/app.patina.txt", "# Our facts\nM:System.Environment.get_ProcessorCount nogc=true\n"));
        });
}
