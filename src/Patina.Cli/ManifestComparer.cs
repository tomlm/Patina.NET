using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Patina.Cli;

/// <summary>
/// Measures a drafted manifest against a reference one (such as the hand-written BCL manifest), over the types the
/// draft analyzed: which reference facts it reproduced, got wrong, or missed, and what it says beyond the reference.
/// </summary>
internal static class ManifestComparer
{
    public static string Compare(ManifestFacts draft, ManifestFacts reference, HashSet<string> analyzedTypes)
    {
        var matched = new List<string>();
        var wrong = new List<string>();
        var missed = new List<string>();
        var covered = new HashSet<(string Id, string Key)>();

        foreach (var (id, facts) in reference.Entries)
        {
            var type = id.StartsWith("T:", StringComparison.Ordinal) ? id.Substring(2) : DocIds.DeclaringTypeOf(id);
            if (!analyzedTypes.Contains(type))
            {
                continue;
            }

            // A name-only M: entry covers every overload.
            var candidates = draft.Entries.Keys
                .Where(d => d == id || (id.StartsWith("M:", StringComparison.Ordinal) && !id.Contains('(') && d.StartsWith(id + "(", StringComparison.Ordinal)))
                .ToList();
            foreach (var (key, value) in facts)
            {
                var found = candidates.Select(c => (Id: c, Value: draft.Entries[c].TryGetValue(key, out var v) ? v : null)).Where(c => c.Value is not null).ToList();
                foreach (var c in found)
                {
                    covered.Add((c.Id, key));
                }

                var line = $"{id} {key}={value}";
                if (found.Any(c => c.Value == value))
                {
                    matched.Add(line);
                }
                else if (found.Count > 0)
                {
                    wrong.Add($"{line}  (draft: {found[0].Value})");
                }
                else
                {
                    missed.Add(line);
                }
            }
        }

        var extra = draft.Entries
            .SelectMany(e => e.Value.Select(f => (e.Key, f.Key, f.Value)))
            .Where(f => !covered.Contains((f.Item1, f.Item2)))
            .Select(f => $"{f.Item1} {f.Item2}={f.Item3}")
            .ToList();

        var total = matched.Count + wrong.Count + missed.Count;
        var report = new StringBuilder();
        report.AppendLine($"Reference facts for the analyzed types: {total}");
        report.AppendLine($"  matched: {matched.Count} ({Percent(matched.Count, total)})");
        report.AppendLine($"  wrong:   {wrong.Count}");
        report.AppendLine($"  missed:  {missed.Count}");
        report.AppendLine($"Draft facts beyond the reference: {extra.Count}");
        Section(report, "Wrong", wrong);
        Section(report, "Missed", missed);
        Section(report, "Beyond the reference (sample)", extra.Take(40).ToList());
        return report.ToString();
    }

    private static string Percent(int part, int total) => total == 0 ? "n/a" : $"{100.0 * part / total:0}%";

    private static void Section(StringBuilder report, string title, List<string> lines)
    {
        if (lines.Count == 0)
        {
            return;
        }

        report.AppendLine().AppendLine(title + ":");
        foreach (var line in lines)
        {
            report.AppendLine("  " + line);
        }
    }
}
