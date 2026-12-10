using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Patina.Analyzers.Flow;

/// <summary>
/// Which locals and parameters of a method body are referenced from nested functions. A lambda capture is a
/// borrow while the enclosing function still owns the value; if the value is still Live when that function
/// exits, ownership went to the lambda and PAT005 reports the capture. Locals captured by local functions are
/// not tracked at all, because calls to a local function hide what it does with them.
/// </summary>
internal sealed class CaptureAnalysis
{
    private readonly HashSet<ISymbol> _excluded = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, Location> _lambdaCaptures = new(SymbolEqualityComparer.Default);

    private CaptureAnalysis()
    {
    }

    public static CaptureAnalysis Analyze(IOperation body)
    {
        var analysis = new CaptureAnalysis();
        analysis.Walk(body, new List<(ISymbol Function, bool IsLambda)>());
        foreach (var symbol in analysis._excluded)
        {
            analysis._lambdaCaptures.Remove(symbol);
        }

        return analysis;
    }

    /// <summary>Captured by a local function: never tracked.</summary>
    public bool IsExcluded(ISymbol symbol) => _excluded.Contains(symbol);

    /// <summary>Captured by a lambda: tracked, and a leak is reported at the first capture as PAT005.</summary>
    public bool TryGetLambdaCapture(ISymbol symbol, out Location location) => _lambdaCaptures.TryGetValue(symbol, out location!);

    private void Walk(IOperation operation, List<(ISymbol Function, bool IsLambda)> functions)
    {
        var pushed = false;
        switch (operation)
        {
            case IAnonymousFunctionOperation lambda:
                functions.Add((lambda.Symbol, true));
                pushed = true;
                break;

            case ILocalFunctionOperation localFunction:
                functions.Add((localFunction.Symbol, false));
                pushed = true;
                break;

            case ILocalReferenceOperation local:
                Record(local.Local, operation, functions);
                break;

            case IParameterReferenceOperation parameter:
                Record(parameter.Parameter, operation, functions);
                break;
        }

        foreach (var child in operation.ChildOperations)
        {
            Walk(child, functions);
        }

        if (pushed)
        {
            functions.RemoveAt(functions.Count - 1);
        }
    }

    private void Record(ISymbol symbol, IOperation reference, List<(ISymbol Function, bool IsLambda)> functions)
    {
        // Every nested function between the reference and the symbol's declaring function captures it.
        for (var i = functions.Count - 1; i >= 0; i--)
        {
            var (function, isLambda) = functions[i];
            if (SymbolEqualityComparer.Default.Equals(function, symbol.ContainingSymbol))
            {
                return;
            }

            if (!isLambda)
            {
                _excluded.Add(symbol);
            }
            else if (!_lambdaCaptures.ContainsKey(symbol))
            {
                _lambdaCaptures.Add(symbol, reference.Syntax.GetLocation());
            }
        }
    }
}
