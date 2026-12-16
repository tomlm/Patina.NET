using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT042 (Info): a public member whose body implies an ownership attribute its signature doesn't declare. Patina
/// infers these for members only this compilation calls; a public member is called from other code too, so its
/// signature has to say it, as Rust's do. The code fix adds what the body implies.
/// </summary>
internal static class InferenceRules
{
    /// <summary>The diagnostic property with the attributes to add: entries separated by '|', see <see cref="Encode"/>.</summary>
    public const string AttributesProperty = "Attributes";

    public static void AnalyzeMethod(System.Action<Diagnostic> report, IMethodSymbol method, OwnershipModel model, DisposableTracking tracking)
    {
        if (method.IsImplicitlyDeclared || method.Locations.Length == 0 || !method.Locations[0].IsInSource)
        {
            return;
        }

        // A [NativeObject] or [Recyclable] constructor is called through the generated factories, which declare what
        // the constructor keeps.
        if (method.MethodKind == MethodKind.Constructor
            && (Patina.Generation.NativeObjectModelBuilder.IsNativeObject(method.ContainingType) || Patina.Generation.RecyclableModelBuilder.IsRecyclable(method.ContainingType)))
        {
            return;
        }

        var inference = model.GetInference(tracking);
        if (inference.IsInferable(method) || inference.GetImplied(method) is not { } implied)
        {
            return;
        }

        var missing = new List<(string Encoded, string Shown)>();
        for (var i = 0; i < method.Parameters.Length && i < implied.Parameters.Length; i++)
        {
            var parameter = method.Parameters[i];
            var fact = implied.Parameters[i];
            var attributes = parameter.GetAttributes();
            if (fact.Owns && !DeclaresOwnership(method, parameter))
            {
                missing.Add(($"param:Owns:{parameter.Name}", $"[Owns] on '{parameter.Name}'"));
            }

            // An out parameter the body only writes owned values to: its callers own them.
            if (fact.OwnedOut && !OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.Owned))
            {
                missing.Add(($"param:Owned:{parameter.Name}", $"[Owned] on '{parameter.Name}'"));
            }

            // Region facts matter to callers only for arena objects (a delegate parameter's would be noise here).
            if (!model.IsArenaObject(parameter.Type)
                || OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.Borrowed)
                || OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.StoredIn))
            {
                continue;
            }

            switch (fact.Region)
            {
                case InferredRegion.Borrowed:
                    missing.Add(($"param:Borrowed:{parameter.Name}", $"[Borrowed] on '{parameter.Name}'"));
                    break;
                case InferredRegion.StoredIn:
                    missing.Add(($"param:StoredIn:{parameter.Name}:{fact.StoredInTarget}",
                        fact.StoredInTarget is null ? $"[StoredIn] on '{parameter.Name}'" : $"[StoredIn(nameof({fact.StoredInTarget}))] on '{parameter.Name}'"));
                    break;
            }
        }

        if (implied.Returns is { } returns && model.GetMethodOwnership(method, tracking).Returns != returns)
        {
            missing.Add(returns == ReturnOwnership.Owned ? ("return:Owned", "[return: Owned]") : ("return:Borrowed", "[return: Borrowed]"));
        }

        if (implied.HasRegionOf)
        {
            missing.Add(($"return:RegionOf:{implied.RegionOf}", implied.RegionOf is null ? "[return: RegionOf]" : $"[return: RegionOf(nameof({implied.RegionOf}))]"));
        }

        if (implied.ReturnsReceiver && !OwnershipModel.IsReturnsReceiver(method))
        {
            missing.Add(("return:This", "[return: This]"));
        }

        if (missing.Count == 0)
        {
            return;
        }

        var encoded = new List<string>(missing.Count);
        var shown = new List<string>(missing.Count);
        foreach (var (e, s) in missing)
        {
            encoded.Add(e);
            shown.Add(s);
        }

        var properties = ImmutableDictionary<string, string?>.Empty.Add(AttributesProperty, string.Join("|", encoded));
        report(Diagnostic.Create(
            Descriptors.PAT042_UndeclaredOwnership,
            method.Locations[0],
            properties,
            method.MethodKind == MethodKind.Constructor ? method.ContainingType.Name : method.Name,
            string.Join(", ", shown)));
    }

    private static bool DeclaresOwnership(IMethodSymbol method, IParameterSymbol parameter)
    {
        var attributes = parameter.GetAttributes();
        if (OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.Owns)
            || OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.Borrowed)
            || OwnershipModel.HasPatinaAttribute(attributes, PatinaNames.OwnsWhen))
        {
            return true;
        }

        foreach (var attribute in method.GetAttributes())
        {
            if (OwnershipModel.IsPatinaAttribute(attribute, PatinaNames.Releases) && attribute.ConstructorArguments.Length == 1
                && attribute.ConstructorArguments[0].Value as string == parameter.Name)
            {
                return true;
            }
        }

        return false;
    }
}
