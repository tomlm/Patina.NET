using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Patina.Analyzers.Model;

namespace Patina.CodeFixes.Infrastructure;

/// <summary>Adds <c>[Owns]</c> to a field, auto-property, or parameter declared in source (possibly in another document).</summary>
internal static class OwnsMarker
{
    public static PatinaFix? TryCreate(Solution solution, ISymbol? symbol)
    {
        switch (symbol)
        {
            case IFieldSymbol { IsStatic: false, IsImplicitlyDeclared: false } field when !OwnershipModel.IsOwnsMember(field):
            case IPropertySymbol { IsStatic: false, IsIndexer: false } property when !OwnershipModel.IsOwnsMember(property):
            case IParameterSymbol { RefKind: RefKind.None or RefKind.In, ContainingSymbol: IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction } } parameter
                when !OwnershipModel.IsOwnsParameter(parameter):
                break;
            default:
                return null;
        }

        if (symbol.DeclaringSyntaxReferences.Length != 1)
        {
            return null;
        }

        var reference = symbol.DeclaringSyntaxReferences[0];
        var document = solution.GetDocument(reference.SyntaxTree);
        SyntaxNode? declaration = reference.GetSyntax() switch
        {
            VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax field } when field.Declaration.Variables.Count == 1 => field,
            PropertyDeclarationSyntax property when property.AccessorList is not null => property,
            ParameterSyntax parameter => parameter,
            _ => null,
        };

        if (document is null || declaration is null)
        {
            return null;
        }

        return new PatinaFix(
            $"Mark '{symbol.Name}' [Owns]",
            EquivalenceKeys.MarkOwns,
            cancellationToken => FixHelpers.ReplaceAsync(document, declaration, FixHelpers.AddAttributeFirst(declaration, FixHelpers.OwnsAttribute()), cancellationToken, "Patina"));
    }
}

internal static class EquivalenceKeys
{
    public const string AddUsing = "Patina.AddUsing";
    public const string TryFinally = "Patina.TryFinally";
    public const string Forget = "Patina.Forget";
    public const string RemoveRelease = "Patina.RemoveRelease";
    public const string MarkOwns = "Patina.MarkOwns";
    public const string Escape = "Patina.Escape";
    public const string AddRelease = "Patina.AddRelease";
    public const string ImplementDisposable = "Patina.ImplementDisposable";
    public const string DeclareDisposable = "Patina.DeclareDisposable";
    public const string UsingDiscard = "Patina.UsingDiscard";
    public const string InsertGive = "Patina.InsertGive";
    public const string UsingToFinally = "Patina.UsingToFinally";
    public const string AddInferredOwnership = "Patina.AddInferredOwnership";
    public const string ReturnToRentalPool = "Patina.ReturnToRentalPool";
    public const string DeclareDisposeAsync = "Patina.DeclareDisposeAsync";
    public const string MakePartial = "Patina.MakePartial";
    public const string RemoveForgottenRelease = "Patina.RemoveForgottenRelease";
    public const string TakeField = "Patina.TakeField";
    public const string OwnsParameterInsteadOfClaim = "Patina.OwnsParameterInsteadOfClaim";
    public const string RemoveConsuming = "Patina.RemoveConsuming";
    public const string RemoveRecyclable = "Patina.RemoveRecyclable";
    public const string AddToManifest = "Patina.AddToManifest";
    public const string MarkBorrowed = "Patina.MarkBorrowed";
    public const string UseRecyclableFactory = "Patina.UseRecyclableFactory";
    public const string NoGCFalse = "Patina.NoGCFalse";
}
