using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CShellNet;
using Mono.Cecil;

namespace Patina;

/// <summary>The <c>patina</c> command line, declared with CShell's <see cref="Cli"/>.</summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        var command = Cli.For(args)
            .Program("patina")
            .Description("Patina's command-line tools.")
            .UsageWhenEmpty()
            .Command("manifest", "draft an ownership manifest (*.patina.txt) for compiled libraries from their IL", c => c
                .Description(
                    "Reads the IL of compiled libraries and drafts their ownership manifest. Every line is an inference with "
                    + "its evidence after '#': review it before you rely on it. Ship the file in the library's package as "
                    + "patina/Foo.patina.txt (or next to Foo.dll) and Patina picks it up from every project that references it.")
                .Option("output|o", "write the manifest to this file instead of standard output")
                .Option("reference|r", "more folders to resolve referenced assemblies from, separated by ';'")
                .Option("compare", "compare the draft with this reference manifest and print how far they agree")
                .Rest("assemblies", "the compiled libraries (.dll) to draft a manifest for")
                .Example("patina manifest -o:MyLib.patina.txt bin/Release/net8.0/MyLib.dll", "draft MyLib's manifest into a file (options come first)")
                .Example("patina manifest -compare:MyLib.patina.txt MyLib.dll", "check a draft against a hand-written manifest"))
            .Parse();

        return command.Command == "manifest" ? Manifest(command) : command.ExitCode;
    }

    private static int Manifest(CliResult command)
    {
        var assemblies = command.Rest;
        if (assemblies.Count == 0)
        {
            Console.Error.WriteLine("patina manifest: name at least one assembly (patina manifest --help).");
            return 1;
        }

        // Rest takes the rest of the line verbatim, so an option written after the assemblies would arrive here.
        if (assemblies.FirstOrDefault(a => a.StartsWith('-')) is { } late)
        {
            Console.Error.WriteLine($"patina manifest: '{late}' came after the assemblies; write options first: patina manifest {late} <assembly>...");
            return 1;
        }

        var references = (command.Option("reference") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // An assembly is a file; a reference may also be a directory to search. The comparison manifest is read last, so
        // check it first: a missing one shouldn't come after the output is already written.
        var compare = command.Option("compare");
        var missing = assemblies.FirstOrDefault(path => !File.Exists(path))
                      ?? references.FirstOrDefault(path => !File.Exists(path) && !Directory.Exists(path))
                      ?? (compare is not null && !File.Exists(compare) ? compare : null);
        if (missing is not null)
        {
            Console.Error.WriteLine(Directory.Exists(missing)
                ? $"patina manifest: '{missing}' is a directory; name the assembly file (a directory can be given with -reference)."
                : $"patina manifest: '{missing}' does not exist.");
            return 1;
        }

        string text;
        HashSet<string> analyzedTypes;
        try
        {
            text = Generate(assemblies, references, out analyzedTypes);
        }
        catch (BadImageFormatException e)
        {
            Console.Error.WriteLine($"patina manifest: an input isn't a .NET assembly: {e.Message}");
            return 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"patina manifest: {e.Message}");
            return 1;
        }
        if (command.Option("output") is { } output)
        {
            File.WriteAllText(output, text);
            Console.Error.WriteLine($"Wrote {output}.");
        }
        else
        {
            Console.Out.Write(text);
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
