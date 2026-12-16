using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT055: <c>[Owned]</c> on a parameter that isn't <c>out</c>. On an <c>out</c> parameter it hands what the method
/// writes to the caller, as <c>[return: Owned]</c> does a result; on any other parameter it would do nothing.
/// </summary>
internal static class OwnedParameterRules
{
    public static void AnalyzeMethod(SymbolAnalysisContext context)
        => Check((IMethodSymbol)context.Symbol, context.ReportDiagnostic);

    /// <summary>The same on a local function, which no symbol action reaches.</summary>
    public static void AnalyzeLocalFunction(OperationAnalysisContext context)
        => Check(((ILocalFunctionOperation)context.Operation).Symbol, context.ReportDiagnostic);

    private static void Check(IMethodSymbol method, Action<Diagnostic> report)
    {
        foreach (var parameter in method.Parameters)
        {
            if (parameter.RefKind == RefKind.Out)
            {
                continue;
            }

            foreach (var attribute in parameter.GetAttributes())
            {
                if (OwnershipModel.IsPatinaAttribute(attribute, PatinaNames.Owned))
                {
                    var location = attribute.ApplicationSyntaxReference?.GetSyntax() is AttributeSyntax syntax
                        ? syntax.GetLocation()
                        : parameter.Locations.Length > 0 ? parameter.Locations[0] : Location.None;
                    report(Diagnostic.Create(Descriptors.PAT055_OwnedOnNonOutParameter, location, parameter.Name, method.Name));
                }
            }
        }
    }
}
