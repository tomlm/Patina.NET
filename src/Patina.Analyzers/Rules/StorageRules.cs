using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT005 for freshly produced owned values stored straight into unowned storage, such as
/// <c>_cache.Add(File.OpenRead(path))</c> or a field initializer. Values held in locals are judged by the dataflow.
/// </summary>
internal static class StorageRules
{
    public static void AnalyzeProducer(OperationAnalysisContext context, OwnershipModel model, bool trackAll)
    {
        var producer = context.Operation;
        if (Producers.Classify(model, trackAll, producer) == ReturnOwnership.Borrowed)
        {
            return;
        }

        var destination = Describe(model, producer);
        if (destination is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Descriptors.PAT005_EscapesToUnownedStorage,
                producer.Syntax.GetLocation(),
                Abbreviate(producer.Syntax.ToString()),
                destination));
        }
    }

    /// <summary>Where the produced value ends up, when that place does not own it; otherwise null.</summary>
    private static string? Describe(OwnershipModel model, IOperation producer)
    {
        var child = producer;
        var parent = producer.Parent;
        while (parent is IConversionOperation { Conversion.IsUserDefined: false } or IParenthesizedOperation or ICoalesceOperation
               || (parent is IConditionalOperation conditional && conditional.Condition != child))
        {
            child = parent;
            parent = parent.Parent;
        }

        string description;
        switch (parent)
        {
            case ISimpleAssignmentOperation assignment when assignment.Value == child:
                return Storage.Classify(assignment.Target, model, out description) == StoreKind.Unowned ? description : null;

            case IFieldInitializerOperation initializer:
                foreach (var field in initializer.InitializedFields)
                {
                    if (Storage.ClassifyField(field, model, out description) == StoreKind.Unowned)
                    {
                        return description;
                    }
                }

                return null;

            case IPropertyInitializerOperation initializer:
                foreach (var property in initializer.InitializedProperties)
                {
                    if (Storage.ClassifyProperty(property, model, out description) == StoreKind.Unowned)
                    {
                        return description;
                    }
                }

                return null;

            case IArgumentOperation { Parameter: { } parameter } when model.IsCollectionStore(parameter):
                return "a collection";

            case IArrayInitializerOperation { Parent: IArrayCreationOperation { IsImplicit: false } }:
                return "an array element";

            default:
                return null;
        }
    }

    private static string Abbreviate(string text)
    {
        text = string.Join(" ", text.Split(new[] { ' ', '\t', '\r', '\n' }, System.StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= 48 ? text : text.Substring(0, 45) + "...";
    }
}
