using System;
using System.Collections.Immutable;
using System.Composition;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Text;
using Patina.Analyzers;
using Patina.Analyzers.Rules;
using Patina.CodeFixes.Infrastructure;

namespace Patina.CodeFixes;

/// <summary>
/// PAT052: a library member <c>[NoGC]</c> code calls isn't known to be allocation-free. Vouch for it in the project's
/// manifest: append <c>M:... nogc=true</c> to its <c>*.patina.txt</c>, or start <c>NoGC.patina.txt</c> when it has none.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(NoGCManifestFixer)), Shared]
public sealed class NoGCManifestFixer : PatinaFixer
{
    private const string NewManifestName = "NoGC.patina.txt";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(Descriptors.PAT052_CallNotKnownAllocationFree.Id);

    internal override Task<ImmutableArray<PatinaFix>> GetFixesAsync(Document document, SyntaxNode node, Diagnostic diagnostic, CancellationToken cancellationToken)
    {
        if (!diagnostic.Properties.TryGetValue(NoGCRules.ManifestIdProperty, out var id) || id is null)
        {
            return Task.FromResult(ImmutableArray<PatinaFix>.Empty);
        }

        return Task.FromResult(ImmutableArray.Create(new PatinaFix(
            $"Add '{id}' to the project manifest as allocation-free",
            EquivalenceKeys.AddToManifest,
            c => AddAsync(document.Project, id, c))));
    }

    private static async Task<Solution> AddAsync(Project project, string id, CancellationToken cancellationToken)
    {
        var line = id + " nogc=true";

        // The project's own manifest: one under its directory. A manifest from a dependency (a package's patina/ folder)
        // is an additional file too, but not this project's to edit. Without a project path, the first one.
        var directory = project.FilePath is { } projectPath ? Path.GetDirectoryName(projectPath) : null;
        var manifest = project.AdditionalDocuments
            .Where(d => (d.FilePath ?? d.Name).EndsWith(".patina.txt", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault(d => directory is null || IsUnder(d.FilePath, directory));
        if (manifest is not null)
        {
            var text = await manifest.GetTextAsync(cancellationToken).ConfigureAwait(false);
            var content = text.ToString();
            if (content.Split('\n').Any(existing => existing.Trim() == line))
            {
                return project.Solution;
            }

            var newLine = content.Contains("\r\n") ? "\r\n" : "\n";
            var separator = content.Length == 0 || content.EndsWith("\n", StringComparison.Ordinal) ? string.Empty : newLine;
            return project.Solution.WithAdditionalDocumentText(manifest.Id, SourceText.From(content + separator + line + newLine, text.Encoding));
        }

        const string Header = "# Members this project's [NoGC] code may call: they make no GC allocations (see Patina's docs/NoGC.md).\n";
        return project.Solution.AddAdditionalDocument(
            DocumentId.CreateNewId(project.Id),
            NewManifestName,
            SourceText.From(Header + line + "\n"),
            filePath: directory is null ? null : Path.Combine(directory, NewManifestName));
    }

    private static bool IsUnder(string? path, string directory)
    {
        if (path is null)
        {
            return false;
        }

        static string Normalize(string p) => p.Replace('\\', '/');
        var prefix = Normalize(directory).TrimEnd('/') + "/";
        return Normalize(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
