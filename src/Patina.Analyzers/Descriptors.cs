using Microsoft.CodeAnalysis;

namespace Patina.Analyzers;

/// <summary>The Patina diagnostic catalog. Rule pages live in docs/rules/PATnnn.md.</summary>
internal static class Descriptors
{
    public const string Category = "Ownership";

    private const string HelpRoot = "https://github.com/tomlm/Patina.NET/blob/main/docs/rules/";

    public static readonly DiagnosticDescriptor PAT001_MayLeak = Create(
        "PAT001",
        "Owned value may leak",
        "'{0}' may leak: the value it owns is not released, moved, or returned on every path",
        DiagnosticSeverity.Warning,
        "An owned local is still Live on some path to method exit, or is overwritten while Live. Release it with 'using', move it with Own.Move, or mark a deliberate leak with Own.Forget.");

    public static readonly DiagnosticDescriptor PAT002_UseAfterMoveOrRelease = Create(
        "PAT002",
        "Use after move or release",
        "'{0}' is used after it was {1}",
        DiagnosticSeverity.Error,
        "The variable is read after its value was moved to a new owner or released on every path that reaches this use.");

    public static readonly DiagnosticDescriptor PAT003_PossibleUseAfterMoveOrRelease = Create(
        "PAT003",
        "Possible use after move or release",
        "'{0}' may be used after it was {1}",
        DiagnosticSeverity.Warning,
        "The variable is read after its value was moved to a new owner or released on some path that reaches this use.");

    public static readonly DiagnosticDescriptor PAT004_DoubleRelease = Create(
        "PAT004",
        "Double release",
        "'{0}' may already have been released",
        DiagnosticSeverity.Error,
        "The value is released again after it was already released on some path. For pooled buffers this corrupts the pool.");

    public static readonly DiagnosticDescriptor PAT900_InvalidManifestEntry = Create(
        "PAT900",
        "Invalid ownership manifest entry",
        "Ownership manifest entry ignored: {0}",
        DiagnosticSeverity.Warning,
        "A line in a *.patina.txt ownership manifest could not be parsed, so Patina ignores it.");

    private static DiagnosticDescriptor Create(string id, string title, string message, DiagnosticSeverity severity, string description)
        => new(id, title, message, Category, severity, isEnabledByDefault: true, description: description, helpLinkUri: HelpRoot + id + ".md");
}
