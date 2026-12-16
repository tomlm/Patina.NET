using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Patina.Analyzers.Model;

/// <summary>One manifest line's facts about a type or method, keyed by documentation comment ID.</summary>
internal sealed class ManifestEntry
{
    public ManifestEntry(string id)
    {
        Id = id;
    }

    public string Id { get; }

    public bool? Tracked { get; set; }

    /// <summary>
    /// <c>wrapper=true</c>: the type holds nothing of its own beyond the values its constructor takes ownership of
    /// (a <c>StreamReader</c> over a stream). Built over a value it does not get to own, it is a borrow.
    /// </summary>
    public bool? Wrapper { get; set; }

    public ReturnOwnership? Returns { get; set; }

    /// <summary><c>this=releases</c> (true) or <c>this=borrows</c> (false, which takes back an entry below it); null when unsaid.</summary>
    public bool? ReleasesReceiver { get; set; }

    /// <summary>Where a user manifest's line is, for PAT900 on what it names; null for the built-in manifest.</summary>
    public string? Path { get; set; }

    public TextSpan Span { get; set; }

    public int Line { get; set; }

    /// <summary>
    /// Whether the method only borrows this parameter: an explicit <c>argN=</c> says so either way, otherwise
    /// <c>borrowed=name</c>. So a user's <c>arg0=owns</c> takes back a built-in <c>borrowed=stream</c>.
    /// </summary>
    public bool IsBorrowed(int ordinal, string name)
        => Arguments.TryGetValue(ordinal, out var stated)
            ? stated.Kind == ParameterOwnershipKind.Borrows
            : BorrowedNames.Contains(name) || BorrowedOrdinals.Contains(ordinal);

    /// <summary>
    /// <c>nocopy=true</c> on a generic type or method: it never duplicates a value of any of its type parameters,
    /// as if each were declared <c>[NoCopy]</c> (PAT026).
    /// </summary>
    public bool? NoCopy { get; set; }

    /// <summary>
    /// <c>nogc=true</c>: the method makes no GC heap allocations, so <c>[NoGC]</c> code may call it (PAT052). On a type,
    /// every member; <c>nogc=false</c> on one member excludes it from its type's entry.
    /// </summary>
    public bool? NoGC { get; set; }

    public Dictionary<int, ParameterOwnership> Arguments { get; } = new();

    /// <summary>
    /// Parameters the method only uses during the call, as if each were declared <c>[Borrowed]</c>: named by
    /// <c>borrowed=name,name</c>, or numbered by <c>argN=borrows</c>. An arena object (PAT032) may be passed to them, and
    /// a lambda that captures one may be passed to a delegate parameter among them (<c>Parallel.For</c>'s <c>body</c>).
    /// </summary>
    public HashSet<string> BorrowedNames { get; } = new(StringComparer.Ordinal);

    /// <inheritdoc cref="BorrowedNames"/>
    public HashSet<int> BorrowedOrdinals { get; } = new();

    public void MergeFrom(ManifestEntry other)
    {
        if (other.Tracked is { } tracked)
        {
            Tracked = tracked;
        }

        if (other.Wrapper is { } wrapper)
        {
            Wrapper = wrapper;
        }

        if (other.Returns is { } returns)
        {
            Returns = returns;
        }

        if (other.NoCopy is { } noCopy)
        {
            NoCopy = noCopy;
        }

        if (other.NoGC is { } noGC)
        {
            NoGC = noGC;
        }

        // What the overriding line states replaces what was there, including a 'no' (this=borrows, argN=owns).
        if (other.ReleasesReceiver is { } releases)
        {
            ReleasesReceiver = releases;
        }

        BorrowedNames.UnionWith(other.BorrowedNames);
        foreach (var pair in other.Arguments)
        {
            Arguments[pair.Key] = pair.Value;
            if (pair.Value.Kind == ParameterOwnershipKind.Borrows)
            {
                BorrowedOrdinals.Add(pair.Key);
            }
            else
            {
                BorrowedOrdinals.Remove(pair.Key);
            }
        }

        if (other.Path is not null)
        {
            Path = other.Path;
            Span = other.Span;
            Line = other.Line;
        }
    }
}

/// <summary>A problem found while parsing a manifest file.</summary>
internal readonly struct ManifestError
{
    public ManifestError(string path, int line, TextSpan span, string message)
    {
        Path = path;
        Line = line;
        Span = span;
        Message = message;
    }

    public string Path { get; }

    /// <summary>Zero-based line number.</summary>
    public int Line { get; }

    /// <summary>Span within the whole file text.</summary>
    public TextSpan Span { get; }

    public string Message { get; }
}

/// <summary>
/// Ownership facts about library APIs Patina cannot see into. Line-oriented text keyed by documentation
/// comment IDs; the built-in BCL manifest is embedded, and users extend it with <c>*.patina.txt</c> AdditionalFiles.
/// </summary>
internal sealed class OwnershipManifest
{
    public const string FileSuffix = ".patina.txt";

    private const string BuiltInResourceName = "Patina.Analyzers.Manifest.bcl.patina.txt";

    private static readonly Lazy<OwnershipManifest> s_builtIn = new(LoadBuiltIn);

    private readonly Dictionary<string, ManifestEntry> _entries;

    private OwnershipManifest(Dictionary<string, ManifestEntry> entries)
    {
        _entries = entries;
    }

    /// <summary>The embedded BCL manifest. Parsed once and never mutated.</summary>
    public static OwnershipManifest BuiltIn => s_builtIn.Value;

    public int Count => _entries.Count;

    public IEnumerable<ManifestEntry> Entries => _entries.Values;

    public static bool IsManifestPath(string path)
        => path.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns a new manifest with <paramref name="overrides"/> layered on top of this one.</summary>
    public OwnershipManifest With(IEnumerable<ManifestEntry> overrides)
    {
        var merged = new Dictionary<string, ManifestEntry>(_entries.Count, StringComparer.Ordinal);
        foreach (var pair in _entries)
        {
            var copy = new ManifestEntry(pair.Key);
            copy.MergeFrom(pair.Value);
            merged.Add(pair.Key, copy);
        }

        foreach (var entry in overrides)
        {
            if (merged.TryGetValue(entry.Id, out var existing))
            {
                existing.MergeFrom(entry);
            }
            else
            {
                var copy = new ManifestEntry(entry.Id);
                copy.MergeFrom(entry);
                merged.Add(entry.Id, copy);
            }
        }

        return new OwnershipManifest(merged);
    }

    public bool TryGet(string id, out ManifestEntry entry)
        => _entries.TryGetValue(id, out entry!);

    /// <summary>
    /// Finds the entry for a method: an exact ID match first, then an overload-agnostic (name-only) entry. A parameterless
    /// method's documentation ID has no parameter list, so it reads like the name-only form; <c>M:T.Close()</c> names that
    /// one overload alone, and is tried first.
    /// </summary>
    public bool TryGetMethod(string id, out ManifestEntry entry)
    {
        if (id.IndexOf('(') < 0 && _entries.TryGetValue(id + "()", out entry!))
        {
            return true;
        }

        if (_entries.TryGetValue(id, out entry!))
        {
            return true;
        }

        var paren = id.IndexOf('(');
        return paren > 0 && _entries.TryGetValue(id.Substring(0, paren), out entry!);
    }

    /// <summary>Parses manifest text. Invalid lines are skipped and reported through <paramref name="errors"/>.</summary>
    public static List<ManifestEntry> Parse(SourceText text, string path, List<ManifestError>? errors)
    {
        var entries = new List<ManifestEntry>();
        foreach (var line in text.Lines)
        {
            var lineText = line.ToString();
            var content = StripComment(lineText);

            var tokens = Tokenize(content);
            if (tokens.Count == 0)
            {
                continue;
            }

            void Error(int tokenIndex, string message)
            {
                var (start, length) = tokenIndex < 0 ? (0, lineText.TrimEnd().Length) : (tokens[tokenIndex].Start, tokens[tokenIndex].Text.Length);
                errors?.Add(new ManifestError(path, line.LineNumber, new TextSpan(line.Start + start, length), message));
            }

            var id = tokens[0].Text;
            var isType = id.StartsWith("T:", StringComparison.Ordinal);
            var isMethod = id.StartsWith("M:", StringComparison.Ordinal);
            var isProperty = id.StartsWith("P:", StringComparison.Ordinal);
            if ((!isType && !isMethod && !isProperty) || id.Length <= 2)
            {
                Error(0, $"'{id}' is not a type (T:), method (M:) or property (P:) documentation comment ID");
                continue;
            }

            if (tokens.Count == 1)
            {
                Error(0, $"'{id}' has no ownership facts");
                continue;
            }

            var entry = new ManifestEntry(id) { Path = path, Span = new TextSpan(line.Start + tokens[0].Start, id.Length), Line = line.LineNumber };
            var valid = true;
            for (var i = 1; i < tokens.Count && valid; i++)
            {
                var token = tokens[i].Text;
                var eq = token.IndexOf('=');
                if (eq <= 0 || eq == token.Length - 1)
                {
                    Error(i, $"'{token}' is not a key=value pair");
                    valid = false;
                    break;
                }

                var key = token.Substring(0, eq);
                var value = token.Substring(eq + 1);
                string? problem = isType ? ApplyTypeFact(entry, key, value)
                    : isProperty ? ApplyPropertyFact(entry, key, value)
                    : ApplyMethodFact(entry, key, value);
                if (problem is not null)
                {
                    Error(i, problem);
                    valid = false;
                }
            }

            if (valid)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    private static string? ApplyTypeFact(ManifestEntry entry, string key, string value)
    {
        if (key is not ("tracked" or "wrapper" or "nocopy" or "nogc"))
        {
            return $"Unknown type key '{key}'; expected 'tracked', 'wrapper', 'nocopy', or 'nogc'";
        }

        if (ParseFlag(key, value, out var flag) is { } problem)
        {
            return problem;
        }

        switch (key)
        {
            case "tracked":
                entry.Tracked = flag;
                break;
            case "wrapper":
                entry.Wrapper = flag;
                break;
            case "nogc":
                entry.NoGC = flag;
                break;
            default:
                entry.NoCopy = flag;
                break;
        }

        return null;
    }

    /// <summary>A property line: <c>nogc=true|false</c> for both of its accessors.</summary>
    private static string? ApplyPropertyFact(ManifestEntry entry, string key, string value)
    {
        if (key != "nogc")
        {
            return $"Unknown property key '{key}'; expected 'nogc'";
        }

        if (ParseFlag(key, value, out var flag) is { } problem)
        {
            return problem;
        }

        entry.NoGC = flag;
        return null;
    }

    private static string? ParseFlag(string key, string value, out bool flag)
    {
        switch (value)
        {
            case "true":
                flag = true;
                return null;
            case "false":
                flag = false;
                return null;
            default:
                flag = false;
                return $"Unknown value '{value}' for '{key}'; expected 'true' or 'false'";
        }
    }

    private static string? ApplyMethodFact(ManifestEntry entry, string key, string value)
    {
        if (key == "returns")
        {
            switch (value)
            {
                case "owned":
                    entry.Returns = ReturnOwnership.Owned;
                    return null;
                case "borrowed":
                    entry.Returns = ReturnOwnership.Borrowed;
                    return null;
                case "rental":
                    entry.Returns = ReturnOwnership.Owned;   // a rental is owned; the pool it goes back to is tracked apart
                    return null;
                default:
                    return $"Unknown value '{value}' for 'returns'; expected 'owned', 'borrowed', or 'rental'";
            }
        }

        if (key == "nocopy")
        {
            if (ParseFlag(key, value, out var noCopy) is { } problem)
            {
                return problem;
            }

            entry.NoCopy = noCopy;
            return null;
        }

        if (key == "nogc")
        {
            if (ParseFlag(key, value, out var noGC) is { } problem)
            {
                return problem;
            }

            entry.NoGC = noGC;
            return null;
        }

        if (key == "borrowed")
        {
            foreach (var name in value.Split(','))
            {
                if (name.Length == 0)
                {
                    return $"Empty parameter name in 'borrowed={value}'; expected 'borrowed=name' or 'borrowed=name1,name2'";
                }

                entry.BorrowedNames.Add(name);
            }

            return null;
        }

        if (key == "this")
        {
            switch (value)
            {
                case "releases":
                    entry.ReleasesReceiver = true;
                    return null;
                case "borrows":
                    entry.ReleasesReceiver = false; // takes back a this=releases the line overrides
                    return null;
                default:
                    return $"Unknown value '{value}' for 'this'; expected 'releases' or 'borrows'";
            }
        }

        if (key.StartsWith("arg", StringComparison.Ordinal)
            && int.TryParse(key.Substring(3), NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal))
        {
            ParameterOwnership? ownership = value switch
            {
                "owns" => new ParameterOwnership(ParameterOwnershipKind.Owns),
                "borrows" => ParameterOwnership.Borrows,
                "releases" => new ParameterOwnership(ParameterOwnershipKind.Releases),
                "releases-rental" => new ParameterOwnership(ParameterOwnershipKind.Releases),   // returning a rental is releasing it
                _ when value.StartsWith("owns-unless:", StringComparison.Ordinal) && value.Length > 12
                    => new ParameterOwnership(ParameterOwnershipKind.OwnsUnless, value.Substring(12)),
                _ when value.StartsWith("owns-if:", StringComparison.Ordinal) && value.Length > 8
                    => new ParameterOwnership(ParameterOwnershipKind.OwnsIf, value.Substring(8)),
                "owns-when:true" => new ParameterOwnership(ParameterOwnershipKind.OwnsWhen, whenReturns: true),
                "owns-when:false" => new ParameterOwnership(ParameterOwnershipKind.OwnsWhen, whenReturns: false),
                _ => null,
            };

            if (ownership is null)
            {
                return $"Unknown value '{value}' for '{key}'; expected 'owns', 'borrows', 'releases', 'releases-rental', 'owns-unless:<param>', 'owns-if:<param>', or 'owns-when:true|false'";
            }

            entry.Arguments[ordinal] = ownership.Value;
            if (value == "borrows")
            {
                entry.BorrowedOrdinals.Add(ordinal);
            }

            return null;
        }

        return $"Unknown method key '{key}'; expected 'returns', 'this', 'argN', 'borrowed', 'nocopy', or 'nogc'";
    }

    /// <summary>A comment starts at a '#' that begins the line or follows whitespace, so '#ctor' in an ID survives.</summary>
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

    private static List<(int Start, string Text)> Tokenize(string content)
    {
        var tokens = new List<(int, string)>();
        var i = 0;
        while (i < content.Length)
        {
            while (i < content.Length && char.IsWhiteSpace(content[i]))
            {
                i++;
            }

            var start = i;
            while (i < content.Length && !char.IsWhiteSpace(content[i]))
            {
                i++;
            }

            if (i > start)
            {
                tokens.Add((start, content.Substring(start, i - start)));
            }
        }

        return tokens;
    }

    private static OwnershipManifest LoadBuiltIn()
    {
        using var stream = typeof(OwnershipManifest).GetTypeInfo().Assembly.GetManifestResourceStream(BuiltInResourceName)
            ?? throw new InvalidOperationException("The built-in Patina manifest is missing from the analyzer assembly.");
        using var reader = new StreamReader(stream);
        var text = SourceText.From(reader.ReadToEnd());
        var entries = new Dictionary<string, ManifestEntry>(StringComparer.Ordinal);
        foreach (var entry in Parse(text, BuiltInResourceName, errors: null))
        {
            if (entries.TryGetValue(entry.Id, out var existing))
            {
                existing.MergeFrom(entry);
            }
            else
            {
                entries.Add(entry.Id, entry);
            }
        }

        return new OwnershipManifest(entries);
    }
}
