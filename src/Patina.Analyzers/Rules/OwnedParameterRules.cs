using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT055: an ownership attribute on a parameter it can't apply to. <c>[Owned]</c> hands an <c>out</c> parameter's value
/// to the caller, as <c>[return: Owned]</c> does a result, so on any other parameter it does nothing.
/// <c>[OwnsWhen]</c> is the other direction, a value the callee takes, so on an <c>out</c> parameter it does nothing:
/// <c>[Owned] out</c> is what says the caller owns it.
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
            var isOut = parameter.RefKind == RefKind.Out;
            foreach (var attribute in parameter.GetAttributes())
            {
                string? reason = null;
                if (!isOut && OwnershipModel.IsPatinaAttribute(attribute, PatinaNames.Owned))
                {
                    reason = "only an out parameter hands its value to the caller; for a value the method takes, write [Owns]";
                }
                else if (isOut && OwnershipModel.IsPatinaAttribute(attribute, PatinaNames.OwnsWhen))
                {
                    reason = "it says when the method takes an argument, and an out parameter takes nothing; for a value the caller receives, write [Owned] out";
                }

                if (reason is null)
                {
                    continue;
                }

                var location = attribute.ApplicationSyntaxReference?.GetSyntax() is AttributeSyntax syntax
                    ? syntax.GetLocation()
                    : parameter.Locations.Length > 0 ? parameter.Locations[0] : Location.None;
                var name = attribute.AttributeClass?.Name is { } full && full.EndsWith("Attribute", StringComparison.Ordinal)
                    ? full.Substring(0, full.Length - "Attribute".Length)
                    : attribute.AttributeClass?.Name;
                report(Diagnostic.Create(Descriptors.PAT055_MisplacedParameterOwnership, location, name, parameter.Name, method.Name, reason));
            }
        }
    }
}
