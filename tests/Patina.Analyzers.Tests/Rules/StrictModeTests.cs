using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// PatinaStrict=true adds the shipped Patina.Strict.globalconfig, which raises every Warning rule to Error.
/// These tests check the file itself stays in step with the rule catalog.
/// </summary>
/// <remarks>
/// The analyzer test harness doesn't apply configured severities to diagnostics reported from the per-type flow
/// analysis (PAT001, PAT003, PAT005 and others), although a real build does. The end-to-end behavior, including an
/// .editorconfig relaxing a single rule, is checked by building a project; see docs/Building.md.
/// </remarks>
public class StrictModeTests
{
    private static readonly string StrictConfig =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Patina.Strict.globalconfig"));

    [Fact]
    public void Is_A_Global_Config()
        => Assert.Contains("is_global = true", StrictConfig);

    [Fact]
    public void Tracks_All_Disposables()
        => Assert.Contains("patina.track_all_disposables = true", StrictConfig);

    [Fact]
    public void Every_Warning_Rule_Is_Raised_To_Error()
    {
        var raised = ParseSeverities(StrictConfig);
        var warnings = new OwnershipAnalyzer().SupportedDiagnostics
            .Where(d => d.DefaultSeverity == DiagnosticSeverity.Warning)
            .Select(d => d.Id)
            .Distinct()
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(warnings);
        var missing = warnings.Where(id => !raised.TryGetValue(id, out var s) || s != "error").ToList();
        Assert.True(missing.Count == 0, "Strict config does not raise: " + string.Join(", ", missing));
    }

    [Fact]
    public void Error_And_Info_Rules_Keep_Their_Default()
    {
        var raised = ParseSeverities(StrictConfig);
        var others = new OwnershipAnalyzer().SupportedDiagnostics
            .Where(d => d.DefaultSeverity != DiagnosticSeverity.Warning)
            .Select(d => d.Id);

        Assert.DoesNotContain(others, raised.ContainsKey);
    }

    [Fact]
    public void Only_Names_Known_Rules()
    {
        var known = new OwnershipAnalyzer().SupportedDiagnostics.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var unknown = ParseSeverities(StrictConfig).Keys.Where(id => !known.Contains(id)).ToList();
        Assert.True(unknown.Count == 0, "Strict config names unknown rules: " + string.Join(", ", unknown));
    }

    private static Dictionary<string, string> ParseSeverities(string config)
    {
        const string prefix = "dotnet_diagnostic.";
        const string suffix = ".severity";
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in config.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var eq = line.IndexOf('=');
            var key = line.Substring(0, eq).Trim();
            if (!key.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            var id = key.Substring(prefix.Length, key.Length - prefix.Length - suffix.Length);
            result[id] = line.Substring(eq + 1).Trim();
        }

        return result;
    }
}
