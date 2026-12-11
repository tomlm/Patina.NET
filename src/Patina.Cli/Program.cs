using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;

namespace Patina.Cli;

/// <summary>
/// <c>patina manifest &lt;assembly.dll&gt;... [-o out.patina.txt] [-r referenceDir]... [--compare reference.patina.txt]</c>
/// </summary>
internal static class Program
{
    private const string Usage = """
        Usage:
          patina manifest <assembly.dll>... [options]

        Drafts an ownership manifest (*.patina.txt) for compiled libraries by reading their IL. Every line is an
        inference with its evidence after '#': review the file before you rely on it. Ship it next to the DLL
        (Foo.dll + Foo.patina.txt) and Patina picks it up from referenced packages and projects.

        Options:
          -o, --output <file>       Write the manifest to a file (default: standard output).
          -r, --reference <dir>     Another folder to resolve referenced assemblies from (repeatable).
          --compare <manifest>      Compare the draft with a reference manifest and print the agreement.
        """;

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" || args[0] != "manifest")
        {
            Console.Error.WriteLine(Usage);
            return args.Length == 0 || args[0] is "-h" or "--help" ? 0 : 1;
        }

        var assemblies = new List<string>();
        var references = new List<string>();
        string? output = null;
        string? compare = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-o" or "--output" when i + 1 < args.Length:
                    output = args[++i];
                    break;
                case "-r" or "--reference" when i + 1 < args.Length:
                    references.Add(args[++i]);
                    break;
                case "--compare" when i + 1 < args.Length:
                    compare = args[++i];
                    break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        Console.Error.WriteLine($"Unknown option '{args[i]}'.\n\n{Usage}");
                        return 1;
                    }

                    assemblies.Add(args[i]);
                    break;
            }
        }

        if (assemblies.Count == 0)
        {
            Console.Error.WriteLine(Usage);
            return 1;
        }

        var text = Generate(assemblies, references, out var analyzedTypes);
        if (output is null)
        {
            Console.Out.Write(text);
        }
        else
        {
            File.WriteAllText(output, text);
            Console.Error.WriteLine($"Wrote {output}.");
        }

        if (compare is not null)
        {
            Console.Error.WriteLine(ManifestComparer.Compare(ManifestFacts.Parse(text), ManifestFacts.Parse(File.ReadAllText(compare)), analyzedTypes));
        }

        return 0;
    }

    /// <summary>The manifest text for <paramref name="assemblies"/>, and the IDs of the types they declare.</summary>
    public static string Generate(IReadOnlyList<string> assemblies, IReadOnlyList<string> references, out HashSet<string> analyzedTypes)
    {
        var resolver = new DefaultAssemblyResolver();
        var directories = assemblies.Select(a => Path.GetDirectoryName(Path.GetFullPath(a))!).Concat(references).Distinct();
        foreach (var directory in directories)
        {
            resolver.AddSearchDirectory(directory);
        }

        resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location)!);

        var generator = new ManifestGenerator(ManifestFacts.BuiltIn());
        var builder = new StringBuilder();
        analyzedTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in assemblies)
        {
            using var assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = resolver });
            builder.Append("# Ownership manifest for ").Append(assembly.Name.Name).Append(' ').Append(assembly.Name.Version)
                .Append(", drafted by 'patina manifest' from its IL.\n")
                .Append("# Every line is an inference with its evidence after '#': review it before you rely on it.\n\n");

            foreach (var type in assembly.MainModule.GetTypes())
            {
                analyzedTypes.Add(DocIds.Type(type).Substring(2));
            }

            foreach (var (id, facts) in generator.Generate(assembly))
            {
                builder.Append(id);
                foreach (var fact in facts)
                {
                    builder.Append(' ').Append(fact.Key).Append('=').Append(fact.Value);
                }

                builder.Append("    # ").Append(string.Join("; ", facts.Select(f => f.Evidence))).Append('\n');
            }

            builder.Append('\n');
        }

        return builder.ToString();
    }
}
