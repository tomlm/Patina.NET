using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Flow;

/// <summary>
/// What each nested function (lambda or local function) of a method body does with the variables it captures,
/// directly or through local functions it calls:
/// <list type="bullet">
/// <item>Creating a lambda, or calling a local function, is a use of every variable it captures: capturing a value
/// that was already released or given away is PAT002/PAT003.</item>
/// <item>A nested function that <em>takes</em> a captured value (releases it, hands it to an owner, stores it,
/// returns it, or assigns the variable) takes ownership with it: the enclosing function no longer has to release
/// it.</item>
/// <item>A value a lambda captures but does not take is borrowed by the lambda; still owned at exit, it went
/// with the lambda (PAT005).</item>
/// </list>
/// </summary>
internal sealed class CaptureAnalysis
{
    private readonly OwnershipModel _model;
    private readonly DisposableTracking _tracking;
    private readonly Dictionary<ISymbol, FunctionCaptures> _functions = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, Location> _lambdaCaptures = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ISymbol> _takenByLambda = new(SymbolEqualityComparer.Default);

    private CaptureAnalysis(OwnershipModel model, DisposableTracking tracking)
    {
        _model = model;
        _tracking = tracking;
    }

    public static CaptureAnalysis Analyze(IOperation body, OwnershipModel model, DisposableTracking tracking)
    {
        var analysis = new CaptureAnalysis(model, tracking);
        analysis.Walk(body, new List<FunctionCaptures>());
        analysis.PropagateThroughCalls();
        foreach (var function in analysis._functions.Values)
        {
            if (!function.IsLambda)
            {
                continue;
            }

            foreach (var captured in function.Captures)
            {
                if (!analysis._lambdaCaptures.ContainsKey(captured.Key))
                {
                    analysis._lambdaCaptures.Add(captured.Key, captured.Value);
                }

                if (function.Taken.Contains(captured.Key))
                {
                    analysis._takenByLambda.Add(captured.Key);
                }
            }
        }

        return analysis;
    }

    /// <summary>Captured by a lambda that keeps it without taking it: a leak at exit is PAT005, reported at the capture.</summary>
    public bool TryGetLambdaCapture(ISymbol symbol, out Location location)
        => _lambdaCaptures.TryGetValue(symbol, out location!) && !_takenByLambda.Contains(symbol);

    /// <summary>Taken by some lambda (released, handed off, or stored there): the lambda is responsible for it.</summary>
    public bool IsTakenByLambda(ISymbol symbol) => _takenByLambda.Contains(symbol);

    /// <summary>
    /// The variables a lambda or local function captures (with the first reference inside it), and whether it takes
    /// each. Empty for anything else.
    /// </summary>
    public IEnumerable<(ISymbol Variable, Location Location, bool Taken)> CapturesOf(ISymbol function)
    {
        if (!_functions.TryGetValue(function.OriginalDefinition, out var captures))
        {
            yield break;
        }

        foreach (var captured in captures.Captures)
        {
            yield return (captured.Key, captured.Value, captures.Taken.Contains(captured.Key));
        }
    }

    private void Walk(IOperation operation, List<FunctionCaptures> functions)
    {
        FunctionCaptures? pushed = null;
        switch (operation)
        {
            case IAnonymousFunctionOperation lambda:
                pushed = Function(lambda.Symbol, isLambda: true);
                break;

            case ILocalFunctionOperation localFunction:
                pushed = Function(localFunction.Symbol, isLambda: false);
                break;

            case ILocalReferenceOperation local:
                Record(local.Local, operation, functions);
                break;

            case IParameterReferenceOperation parameter:
                Record(parameter.Parameter, operation, functions);
                break;

            case IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction } call when functions.Count > 0:
                functions[functions.Count - 1].Calls.Add(call.TargetMethod.OriginalDefinition);
                break;

            case IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } reference when functions.Count > 0:
                functions[functions.Count - 1].Calls.Add(reference.Method.OriginalDefinition);
                break;
        }

        if (pushed is not null)
        {
            functions.Add(pushed);
        }

        foreach (var child in operation.ChildOperations)
        {
            Walk(child, functions);
        }

        if (pushed is not null)
        {
            functions.RemoveAt(functions.Count - 1);
        }
    }

    private FunctionCaptures Function(IMethodSymbol symbol, bool isLambda)
    {
        var key = symbol.OriginalDefinition;
        if (!_functions.TryGetValue(key, out var function))
        {
            function = new FunctionCaptures(key, isLambda);
            _functions.Add(key, function);
        }

        return function;
    }

    private void Record(ISymbol symbol, IOperation reference, List<FunctionCaptures> functions)
    {
        // Every nested function between the reference and the symbol's declaring function captures it.
        var taken = (bool?)null;
        for (var i = functions.Count - 1; i >= 0; i--)
        {
            var function = functions[i];
            if (SymbolEqualityComparer.Default.Equals(function.Symbol, symbol.ContainingSymbol?.OriginalDefinition))
            {
                return;
            }

            if (!function.Captures.ContainsKey(symbol))
            {
                function.Captures.Add(symbol, reference.Syntax.GetLocation());
            }

            if (taken ??= Takes(reference))
            {
                function.Taken.Add(symbol);
            }
        }
    }

    /// <summary>
    /// Whether this reference does more than borrow the value: releases it, hands it to an owner, stores or
    /// returns it, or writes the variable. Anything Patina cannot classify counts as taking it (silence over noise).
    /// </summary>
    private bool Takes(IOperation reference)
    {
        var consumer = OperationHelpers.GetConsumer(reference, out var child);
        switch (consumer)
        {
            case null:
                return false;

            case IInvocationOperation invocation when invocation.Instance == child:
                return _model.GetMethodOwnership(invocation.TargetMethod, _tracking).ReleasesReceiver;

            case IConditionalAccessOperation access when access.Operation == child:
                return access.WhenNotNull is IInvocationOperation { Instance: IConditionalAccessInstanceOperation } call
                       && _model.GetMethodOwnership(call.TargetMethod, _tracking).ReleasesReceiver;

            case IArgumentOperation { Parameter: { } parameter } argument:
                if (argument.Parent is IInvocationOperation helper && OwnershipModel.GetOwnHelper(helper.TargetMethod) != OwnHelper.None)
                {
                    return true;
                }

                if (parameter.RefKind is RefKind.Ref or RefKind.Out || parameter.ContainingSymbol is not IMethodSymbol method)
                {
                    return true;
                }

                if (_model.GetMethodOwnership(method, _tracking).GetParameter(parameter.Ordinal).Kind != ParameterOwnershipKind.Borrows)
                {
                    return true;
                }

                return _model.IsCollectionStore(parameter) || parameter.OriginalDefinition.Type.TypeKind == TypeKind.TypeParameter;

            case IArgumentOperation:
            case ISimpleAssignmentOperation:
            case ICompoundAssignmentOperation:
            case IDeconstructionAssignmentOperation:
            case IReturnOperation:
            case IVariableInitializerOperation:
                return true;

            case IIsPatternOperation:
            case IPropertyReferenceOperation:
            case IFieldReferenceOperation:
            case IEventReferenceOperation:
            case IArrayElementReferenceOperation:
            case IAwaitOperation:
            case IUnaryOperation:
            case IBinaryOperation:
            case IInterpolationOperation:
            case IIsTypeOperation:
            case IImplicitIndexerReferenceOperation:
            case IConversionOperation:
            case IExpressionStatementOperation:
                return false;

            default:
                return consumer.Kind != OperationKind.None;
        }
    }

    /// <summary>A function that calls a local function captures (and takes) what that local function does, to a fixed point.</summary>
    private void PropagateThroughCalls()
    {
        bool changed;
        do
        {
            changed = false;
            foreach (var function in _functions.Values)
            {
                foreach (var callee in function.Calls)
                {
                    if (!_functions.TryGetValue(callee, out var called) || called == function)
                    {
                        continue;
                    }

                    foreach (var captured in called.Captures)
                    {
                        // Not a capture of the caller if the caller declares the variable itself.
                        if (SymbolEqualityComparer.Default.Equals(captured.Key.ContainingSymbol?.OriginalDefinition, function.Symbol))
                        {
                            continue;
                        }

                        if (!function.Captures.ContainsKey(captured.Key))
                        {
                            function.Captures.Add(captured.Key, captured.Value);
                            changed = true;
                        }

                        if (called.Taken.Contains(captured.Key) && function.Taken.Add(captured.Key))
                        {
                            changed = true;
                        }
                    }
                }
            }
        }
        while (changed);
    }

    private sealed class FunctionCaptures
    {
        public FunctionCaptures(ISymbol symbol, bool isLambda)
        {
            Symbol = symbol;
            IsLambda = isLambda;
        }

        public ISymbol Symbol { get; }

        public bool IsLambda { get; }

        public Dictionary<ISymbol, Location> Captures { get; } = new(SymbolEqualityComparer.Default);

        public HashSet<ISymbol> Taken { get; } = new(SymbolEqualityComparer.Default);

        public HashSet<ISymbol> Calls { get; } = new(SymbolEqualityComparer.Default);
    }
}
