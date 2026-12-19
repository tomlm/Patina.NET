using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Patina.Generators.Tests;

/// <summary>
/// Patina.NET.Annotations.targets: the PATINA_* symbols it defines for real projects, after restore and reference
/// resolution. <see cref="AnnotationsGeneratorTests"/> checks what the generated code does with each set.
/// </summary>
public class AnnotationsTargetsTests
{
    private const string Net8Defaults = "PATINA_CAN_GIVE PATINA_NULLABLE PATINA_NULLABLE_ATTRIBUTES";

    /// <summary>A design-time build's compiler command line, as Visual Studio and C# Dev Kit read it.</summary>
    private const string DesignTimeCommandLine = "-t:CoreCompile -p:DesignTimeBuild=true -p:SkipCompilerExecution=true -p:ProvideCommandLineArgs=true -getItem:CscCommandLineArgs";

    [Theory]
    [InlineData("net8.0", "", "", Net8Defaults)]
    [InlineData("net8.0", "<LangVersion>latest</LangVersion>", "", Net8Defaults)]
    [InlineData("net8.0", "<LangVersion>11</LangVersion>", "", "PATINA_GIVE_NEEDS_CSHARP12 PATINA_NULLABLE PATINA_NULLABLE_ATTRIBUTES")]
    [InlineData("net8.0", "<LangVersion>8.0</LangVersion>", "", "PATINA_GIVE_NEEDS_CSHARP12 PATINA_NULLABLE_ATTRIBUTES")]
    [InlineData("net6.0", "", "", Net8Defaults)]
    [InlineData("netstandard2.1", "", "", "PATINA_NO_UNSAFE PATINA_NULLABLE_ATTRIBUTES")]
    [InlineData("netstandard2.0", "", "", "PATINA_NO_UNSAFE")]
    [InlineData("netstandard2.0", "<LangVersion>latest</LangVersion>", "", "PATINA_NO_UNSAFE PATINA_NULLABLE")]
    [InlineData("netstandard2.0", "", "<PackageReference Include=\"System.Memory\" Version=\"4.5.5\" />", "PATINA_CAN_GIVE")]
    [InlineData("net48", "", "", "PATINA_NO_UNSAFE")]
    [InlineData("net8.0", "<PatinaGenerateAnnotations>false</PatinaGenerateAnnotations>", "", "PATINA_NO_GENERATED_ANNOTATIONS " + Net8Defaults)]
    [InlineData("net8.0", "", "ANNOTATIONS", "PATINA_NO_GENERATED_ANNOTATIONS " + Net8Defaults)]
    public void The_targets_define_the_symbols_for_the_project(string targetFramework, string properties, string items, string expected)
    {
        // A referenced Patina.Annotations, by file name: a compiled copy of the attributes, as an old package would bring.
        items = items.Replace("ANNOTATIONS", $"<Reference Include=\"{typeof(Patina.Own).Assembly.Location}\" />");

        var output = MSBuild(targetFramework, properties, items, "-t:PatinaPrintSymbols");

        var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("PATINA_SYMBOLS=", StringComparison.Ordinal));
        Assert.True(line is not null, output);
        var symbols = Regex.Matches(line!, "PATINA_[A-Z0-9_]+").Select(m => m.Value).Where(s => s != "PATINA_SYMBOLS").OrderBy(s => s, StringComparer.Ordinal);
        Assert.Equal(expected.Split(' ').OrderBy(s => s, StringComparer.Ordinal), symbols);
    }

    [Fact]
    public void A_design_time_build_passes_the_symbols_to_the_compiler()
    {
        // Visual Studio and C# Dev Kit take a project's symbols from the compiler command line of a design-time build,
        // so the symbols the target adds must be on it.
        var output = MSBuild("net8.0", "", "", DesignTimeCommandLine);

        var define = Regex.Match(output, "/define:[^\"\\s]*");
        Assert.True(define.Success, output);
        foreach (var symbol in Net8Defaults.Split(' '))
        {
            Assert.Contains(symbol, define.Value);
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("<PatinaAnalyze>false</PatinaAnalyze>", false)]
    public void PatinaAnalyze_false_takes_the_analyzer_out_and_keeps_the_generators(string properties, bool analyzed)
    {
        // As the package adds them: the analyzer, its code fixes and the generators, as Analyzer items.
        var items = string.Concat(new[]
        {
            typeof(Patina.Analyzers.OwnershipAnalyzer).Assembly.Location,
            typeof(AnnotationsGenerator).Assembly.Location,
        }.Select(path => $"<Analyzer Include=\"{path}\" />"));

        var output = MSBuild("net8.0", properties, items, DesignTimeCommandLine, PackageTargetsPath());

        Assert.Equal(analyzed, output.Contains("Patina.Analyzers.dll", StringComparison.Ordinal));
        Assert.Contains("Patina.Generators.dll", output);
    }

    [Fact]
    public void A_direct_reference_to_Patina_Annotations_is_told_to_remove_it()
    {
        var output = MSBuild("net8.0", "", "<PackageReference Include=\"Patina.Annotations\" Version=\"3.0.2\" />", "-t:PatinaAnnotationsReferenced");

        var warning = Assert.Single(Warnings(output));
        Assert.Contains("Patina.Annotations is retired: remove the reference", warning);
    }

    [Fact]
    public void A_Patina_Annotations_assembly_that_isnt_a_package_reference_is_not_warned_about()
    {
        // As when it comes through a library: the project can't remove it.
        var output = MSBuild("net8.0", "", $"<Reference Include=\"{typeof(Patina.Own).Assembly.Location}\" />", "-t:PatinaAnnotationsReferenced");

        Assert.Empty(Warnings(output));
    }

    [Fact]
    public void With_the_final_Patina_Annotations_the_warning_is_given_once()
    {
        // Patina.Annotations 4.0 warns from its own build targets; Patina.NET's then stays quiet.
        var packageTargets = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(TargetsPath())!, "..", "..", "Patina.Annotations", "build", "Patina.Annotations.targets"));
        var items = "<PackageReference Include=\"Patina.Annotations\" Version=\"3.0.2\" />";

        var output = MSBuild("net8.0", "", items, "-t:PatinaAnnotationsRetired;PatinaAnnotationsReferenced", extraImport: packageTargets);

        var warning = Assert.Single(Warnings(output));
        Assert.Contains("add it as a development dependency", warning);
    }

    /// <summary>The distinct PATINA001 warnings (the console logger can repeat a warning in its summary).</summary>
    private static string[] Warnings(string output)
        => output.Split('\n').Select(l => l.Trim()).Where(l => l.Contains("warning PATINA001", StringComparison.Ordinal)).Distinct().ToArray();

    private static string MSBuild(string targetFramework, string properties, string items, string arguments, string? targets = null, string? extraImport = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "patina-targets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            // Stop MSBuild looking further up for Directory.Build.* files.
            File.WriteAllText(Path.Combine(directory, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(directory, "Directory.Build.targets"), "<Project />");
            File.WriteAllText(Path.Combine(directory, "Directory.Packages.props"), "<Project><PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(directory, "Probe.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>{targetFramework}</TargetFramework>
                    {properties}
                  </PropertyGroup>
                  <ItemGroup>
                    {items}
                  </ItemGroup>
                  <Import Project="{targets ?? TargetsPath()}" />
                  {(extraImport is null ? "" : $"<Import Project=\"{extraImport}\" />")}
                  <Target Name="PatinaPrintSymbols" DependsOnTargets="PatinaAnnotationSymbols">
                    <Message Importance="high" Text="PATINA_SYMBOLS=$(DefineConstants)" />
                  </Target>
                </Project>
                """);
            File.WriteAllText(Path.Combine(directory, "Code.cs"), "class C { }");

            var start = new ProcessStartInfo("dotnet", $"msbuild Probe.csproj -restore -nologo -v:m {arguments}")
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, output);
            return output;
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // A build server can still hold a file; the temp folder is cleaned up eventually.
            }
        }
    }

    /// <summary>The package's targets file, which imports the annotations targets.</summary>
    private static string PackageTargetsPath() => Path.Combine(Path.GetDirectoryName(TargetsPath())!, "Patina.NET.targets");

    private static string TargetsPath([System.Runtime.CompilerServices.CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "src", "Patina.Package", "build", "Patina.NET.Annotations.targets"));
}
