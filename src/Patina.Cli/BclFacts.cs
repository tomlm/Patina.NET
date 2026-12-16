using System;
using System.Collections.Generic;
using System.IO;

namespace Patina;

/// <summary>
/// A parsed ownership manifest: ID → key → value. Used for the built-in BCL manifest (what framework calls return
/// and take, which framework types are tracked) and for comparing a generated manifest with a reference.
/// </summary>
internal sealed class ManifestFacts
{
    private readonly Dictionary<string, Dictionary<string, string>> _entries = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, Dictionary<string, string>> Entries => _entries;

    public static ManifestFacts BuiltIn()
    {
        using var stream = typeof(ManifestFacts).Assembly.GetManifestResourceStream("Patina.Cli.bcl.patina.txt")
                           ?? throw new InvalidOperationException("The built-in manifest is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    public static ManifestFacts Parse(string text)
    {
        var facts = new ManifestFacts();
        foreach (var raw in text.Split('\n'))
        {
            var line = StripComment(raw).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (!facts._entries.TryGetValue(parts[0], out var entry))
            {
                facts._entries[parts[0]] = entry = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            for (var i = 1; i < parts.Length; i++)
            {
                var equals = parts[i].IndexOf('=');
                if (equals > 0)
                {
                    entry[parts[i].Substring(0, equals)] = parts[i].Substring(equals + 1);
                }
            }
        }

        return facts;
    }

    /// <summary>
    /// A fact about a method: exact ID first (a parameterless one written 'M:T.Close()', or as Roslyn writes it, without
    /// a list), then a name-only entry (no parameter list) for every overload.
    /// </summary>
    public string? Method(string methodId, string key)
    {
        if (_entries.TryGetValue(methodId, out var entry) && entry.TryGetValue(key, out var value))
        {
            return value;
        }

        if (methodId.EndsWith("()", System.StringComparison.Ordinal)
            && _entries.TryGetValue(methodId.Substring(0, methodId.Length - 2), out var bare) && bare.TryGetValue(key, out var bareValue))
        {
            return bareValue;
        }

        var parenthesis = methodId.IndexOf('(');
        return parenthesis > 0 && _entries.TryGetValue(methodId.Substring(0, parenthesis), out var any) && any.TryGetValue(key, out var anyValue)
            ? anyValue
            : null;
    }

    public string? Type(string typeId, string key)
        => _entries.TryGetValue(typeId, out var entry) && entry.TryGetValue(key, out var value) ? value : null;

    /// <summary>A '#' starts a comment only at the start of a line or after whitespace ('#ctor' is part of an ID).</summary>
    private static string StripComment(string line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1])))
            {
                return line.Substring(0, i);
            }
        }

        return line;
    }
}
