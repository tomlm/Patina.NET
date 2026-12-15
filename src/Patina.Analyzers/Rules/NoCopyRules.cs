using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT026: a non-copyable (<c>[Owned]</c>) type used as the type argument of a generic that may copy it. Checked where
/// code names a constructed generic type (declarations of locals, fields, parameters, properties, and returns, and
/// object creation) and at generic method invocations, with explicit or inferred type arguments.
/// </summary>
/// <remarks>
/// Only the call site is checked: inside a generic declared with <c>[NoCopy] T</c>, values of type <c>T</c> are not
/// (yet) tracked as owned, so the body's own copies are not reported.
/// </remarks>
internal static class NoCopyRules
{
    /// <summary><c>List&lt;Lease&lt;int&gt;&gt; xs</c>, <c>new List&lt;Lease&lt;int&gt;&gt;()</c>: a generic type named in a declaration or creation.</summary>
    public static void AnalyzeGenericName(SyntaxNodeAnalysisContext context, OwnershipModel model)
    {
        var name = (GenericNameSyntax)context.Node;
        if (!IsCheckedTypeContext(name)
            || context.SemanticModel.GetSymbolInfo(name, context.CancellationToken).Symbol is not INamedTypeSymbol { IsGenericType: true, IsUnboundGenericType: false } type)
        {
            return;
        }

        var arguments = type.TypeArguments;
        var parameters = type.TypeParameters;
        for (var i = 0; i < arguments.Length && i < parameters.Length; i++)
        {
            if (model.IsNonCopyable(arguments[i]) && !model.IsNoCopy(parameters[i]))
            {
                Report(context.ReportDiagnostic, name.GetLocation(), arguments[i], type.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), parameters[i]);
            }
        }
    }

    /// <summary><c>leases.ToList()</c>, <c>Task.FromResult(lease)</c>: a generic method instantiated with a non-copyable type.</summary>
    public static void AnalyzeInvocation(OperationAnalysisContext context, OwnershipModel model)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        if (!method.IsGenericMethod || OwnershipModel.GetOwnHelper(method) != OwnHelper.None)
        {
            return;
        }

        // An extension method called on its receiver: the unreduced form lists every type argument.
        if (method.ReducedFrom is not null)
        {
            method = method.GetConstructedReducedFrom() ?? method;
        }

        var arguments = method.TypeArguments;
        var parameters = method.TypeParameters;
        for (var i = 0; i < arguments.Length && i < parameters.Length; i++)
        {
            if (model.IsNonCopyable(arguments[i]) && !model.IsNoCopy(parameters[i]))
            {
                var display = method.ContainingType is { } type ? type.Name + "." + method.Name : method.Name;
                Report(context.ReportDiagnostic, NameLocation(invocation.Syntax), arguments[i], display, parameters[i]);
            }
        }
    }

    private static void Report(System.Action<Diagnostic> report, Location location, ITypeSymbol argument, string generic, ITypeParameterSymbol parameter)
    {
        var what = argument is ITypeParameterSymbol ? "[NoCopy] (it may be non-copyable)" : "non-copyable ([Owned])";
        report(Diagnostic.Create(
            Descriptors.PAT026_OwnedTypeInCopyingGeneric,
            location,
            argument.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            what,
            generic,
            parameter.Name));
    }

    /// <summary>The method name of an invocation (<c>ToList</c> in <c>xs.ToList()</c>), or the whole call.</summary>
    private static Location NameLocation(SyntaxNode syntax)
    {
        var expression = (syntax as InvocationExpressionSyntax)?.Expression;
        return expression switch
        {
            MemberAccessExpressionSyntax access => access.Name.GetLocation(),
            MemberBindingExpressionSyntax binding => binding.Name.GetLocation(),
            SimpleNameSyntax simple => simple.GetLocation(),
            _ => syntax.GetLocation(),
        };
    }

    /// <summary>
    /// Whether the generic name is (part of) the type of a declaration or object creation. Base lists, constraints,
    /// <c>typeof</c>, casts, and patterns are not checked: they create no value of the generic type.
    /// </summary>
    private static bool IsCheckedTypeContext(GenericNameSyntax name)
    {
        // Climb to the outermost type: List<List<Lease>>, Outer<Lease>.Inner, List<Lease>[], (List<Lease>, int).
        SyntaxNode type = name;
        for (var depth = 0; depth < 32 && type.Parent is TypeSyntax or TypeArgumentListSyntax or TupleElementSyntax; depth++)
        {
            type = type.Parent;
        }

        return type.Parent switch
        {
            VariableDeclarationSyntax declaration => declaration.Type == type, // fields, event fields, locals, using, for, fixed
            PropertyDeclarationSyntax property => property.Type == type,
            IndexerDeclarationSyntax indexer => indexer.Type == type,
            EventDeclarationSyntax @event => @event.Type == type,
            MethodDeclarationSyntax method => method.ReturnType == type,
            LocalFunctionStatementSyntax localFunction => localFunction.ReturnType == type,
            DelegateDeclarationSyntax @delegate => @delegate.ReturnType == type,
            OperatorDeclarationSyntax @operator => @operator.ReturnType == type,
            ConversionOperatorDeclarationSyntax conversion => conversion.Type == type,
            ParameterSyntax parameter => parameter.Type == type,
            ObjectCreationExpressionSyntax creation => creation.Type == type,
            ArrayCreationExpressionSyntax arrayCreation => arrayCreation.Type == type,
            DeclarationExpressionSyntax declarationExpression => declarationExpression.Type == type, // out List<Lease> xs
            ForEachStatementSyntax forEach => forEach.Type == type,
            _ => false,
        };
    }
}
