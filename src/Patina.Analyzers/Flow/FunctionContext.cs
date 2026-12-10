using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Flow;

/// <summary>
/// Facts about one function body (method, lambda, or local function) that do not change during the
/// fixed-point iteration: which variables are tracked, and what each flow capture stands for.
/// </summary>
internal sealed class FunctionContext
{
    private readonly Dictionary<ISymbol, int> _variableIndex = new(SymbolEqualityComparer.Default);
    private readonly List<ISymbol> _variables = new();
    private readonly Dictionary<CaptureId, List<IOperation>> _captureDefinitions = new();
    private readonly Dictionary<CaptureId, CaptureInfo> _captureInfo = new();
    private readonly HashSet<CaptureId> _capturesInProgress = new();

    public FunctionContext(OwnershipModel model, bool trackAllDisposables, ISymbol function, ControlFlowGraph graph, ISet<ISymbol> captured)
    {
        Model = model;
        TrackAllDisposables = trackAllDisposables;
        Function = function;
        Graph = graph;
        Initialize(captured);
    }

    public OwnershipModel Model { get; }

    public bool TrackAllDisposables { get; }

    public ISymbol Function { get; }

    public ControlFlowGraph Graph { get; }

    public int VariableCount => _variables.Count;

    public ISymbol GetVariable(int index) => _variables[index];

    /// <summary>The initial state at function entry: <c>[Owns]</c> parameters are Live, everything else Unassigned.</summary>
    public FlowState CreateEntryState()
    {
        var state = new FlowState(_variables.Count);
        for (var i = 0; i < _variables.Count; i++)
        {
            state[i] = _variables[i] is IParameterSymbol parameter && OwnershipModel.IsOwnsParameter(parameter)
                ? OwnState.Live
                : OwnState.Unassigned;
        }

        return state;
    }

    /// <summary>Resolves a local, parameter, or flow-capture reference to a tracked variable index, or -1.</summary>
    public int Resolve(IOperation? operation)
    {
        operation = OperationHelpers.Unwrap(operation);
        switch (operation)
        {
            case ILocalReferenceOperation local:
                return _variableIndex.TryGetValue(local.Local, out var localIndex) ? localIndex : -1;
            case IParameterReferenceOperation parameter:
                return _variableIndex.TryGetValue(parameter.Parameter, out var parameterIndex) ? parameterIndex : -1;
            case IFlowCaptureReferenceOperation capture:
                return GetCaptureInfo(capture.Id).Variable;
            default:
                return -1;
        }
    }

    /// <summary>True when a flow capture is defined from different values on different paths (a ternary or coalesce).</summary>
    public bool IsMixedCapture(CaptureId id) => GetCaptureInfo(id).Mixed;

    /// <summary>
    /// Classifies an expression that produces a new owned value regardless of flow state: <c>new</c> of a
    /// tracked type, an owned-returning call, an awaited owned-returning async call, or a flow capture of one.
    /// </summary>
    public ReturnOwnership ClassifyProducer(IOperation? operation)
    {
        operation = OperationHelpers.Unwrap(operation);
        switch (operation)
        {
            case IObjectCreationOperation creation:
                return Model.IsTracked(creation.Type, TrackAllDisposables) ? ReturnOwnership.Owned : ReturnOwnership.Borrowed;

            case IInvocationOperation invocation:
                switch (OwnershipModel.GetOwnHelper(invocation.TargetMethod))
                {
                    case OwnHelper.Move:
                        // Own.Move(File.OpenRead(p)) is as owned as its argument; Own.Move(local) is decided by flow.
                        return invocation.Arguments.Length == 1 ? ClassifyProducer(invocation.Arguments[0].Value) : ReturnOwnership.Borrowed;
                    case OwnHelper.Take:
                        return invocation.Arguments.Length == 1 && IsOwnedStorage(invocation.Arguments[0].Value) ? ReturnOwnership.Owned : ReturnOwnership.Borrowed;
                    case OwnHelper.None:
                        var ownership = Model.GetMethodOwnership(invocation.TargetMethod, TrackAllDisposables);
                        return ownership.ReturnIsAwaited ? ReturnOwnership.Borrowed : ownership.Returns;
                    default:
                        return ReturnOwnership.Borrowed;
                }

            case IAwaitOperation await:
                var awaited = OperationHelpers.Unwrap(await.Operation);
                if (awaited is IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Instance: { } configured })
                {
                    awaited = OperationHelpers.Unwrap(configured);
                }

                if (awaited is IInvocationOperation asyncCall)
                {
                    var asyncOwnership = Model.GetMethodOwnership(asyncCall.TargetMethod, TrackAllDisposables);
                    return asyncOwnership.ReturnIsAwaited ? asyncOwnership.Returns : ReturnOwnership.Borrowed;
                }

                return ReturnOwnership.Borrowed;

            case IFlowCaptureReferenceOperation capture:
                return GetCaptureInfo(capture.Id).Producer;

            default:
                return ReturnOwnership.Borrowed;
        }
    }

    /// <summary>A field or property whose value the containing object owns (<c>[Owns]</c> or of a tracked type).</summary>
    private bool IsOwnedStorage(IOperation? operation)
    {
        operation = OperationHelpers.Unwrap(operation);
        return operation switch
        {
            IFieldReferenceOperation field => OwnershipModel.IsOwnsMember(field.Field) || Model.IsTracked(field.Type, TrackAllDisposables),
            IPropertyReferenceOperation property => OwnershipModel.IsOwnsMember(property.Property) || Model.IsTracked(property.Type, TrackAllDisposables),
            _ => false,
        };
    }

    // ---------------------------------------------------------------------------------------------
    // Pre-pass
    // ---------------------------------------------------------------------------------------------

    private void Initialize(ISet<ISymbol> captured)
    {
        var assignments = new List<ISimpleAssignmentOperation>();
        foreach (var block in Graph.Blocks)
        {
            foreach (var root in block.Operations)
            {
                Collect(root, assignments);
            }

            if (block.BranchValue is { } branchValue)
            {
                Collect(branchValue, assignments);
            }
        }

        // Owned parameters start Live.
        if (Function is IMethodSymbol method)
        {
            foreach (var parameter in method.Parameters)
            {
                if (OwnershipModel.IsOwnsParameter(parameter) && !captured.Contains(parameter))
                {
                    AddVariable(parameter);
                }
            }
        }

        // Variables assigned a freshly produced owned value.
        foreach (var assignment in assignments)
        {
            var target = GetAssignableSymbol(assignment.Target);
            if (target is not null && IsOwnVariable(target) && !captured.Contains(target)
                && ClassifyProducer(assignment.Value) != ReturnOwnership.Borrowed)
            {
                AddVariable(target);
            }
        }

        // Variables assigned Own.Move(x) / Own.Take(ref x) of a tracked variable, to a fixed point.
        bool added;
        do
        {
            added = false;
            _captureInfo.Clear();
            foreach (var assignment in assignments)
            {
                var target = GetAssignableSymbol(assignment.Target);
                if (target is null || _variableIndex.ContainsKey(target) || !IsOwnVariable(target) || captured.Contains(target))
                {
                    continue;
                }

                if (OperationHelpers.Unwrap(assignment.Value) is IInvocationOperation { Arguments.Length: 1 } invocation
                    && OwnershipModel.GetOwnHelper(invocation.TargetMethod) is OwnHelper.Move or OwnHelper.Take
                    && Resolve(invocation.Arguments[0].Value) >= 0)
                {
                    AddVariable(target);
                    added = true;
                }
            }
        }
        while (added);

        // Capture facts depend on the variable set, which is now final.
        _captureInfo.Clear();
    }

    private void Collect(IOperation root, List<ISimpleAssignmentOperation> assignments)
    {
        foreach (var operation in OperationHelpers.DescendantsAndSelf(root))
        {
            switch (operation)
            {
                case IFlowCaptureOperation capture:
                    if (!_captureDefinitions.TryGetValue(capture.Id, out var definitions))
                    {
                        definitions = new List<IOperation>();
                        _captureDefinitions.Add(capture.Id, definitions);
                    }

                    definitions.Add(capture.Value);
                    break;

                case ISimpleAssignmentOperation assignment:
                    assignments.Add(assignment);
                    break;
            }
        }
    }

    /// <summary>
    /// What a flow capture stands for, over all of its definitions: a single tracked variable (transparent,
    /// as in <c>x?.Dispose()</c>), a mix of values (a ternary or coalesce), and/or a freshly produced owned value.
    /// </summary>
    private CaptureInfo GetCaptureInfo(CaptureId id)
    {
        if (_captureInfo.TryGetValue(id, out var info))
        {
            return info;
        }

        if (!_captureDefinitions.TryGetValue(id, out var definitions) || !_capturesInProgress.Add(id))
        {
            return new CaptureInfo(-1, mixed: false, ReturnOwnership.Borrowed);
        }

        var variable = -2; // -2: nothing seen yet
        var anyVariable = false;
        var producer = ReturnOwnership.Borrowed;
        var allProduce = true;
        foreach (var definition in definitions)
        {
            var resolved = Resolve(definition);
            anyVariable |= resolved >= 0;
            variable = variable == -2 || variable == resolved ? resolved : -1;

            if (OperationHelpers.IsNullOrDefault(definition))
            {
                continue;
            }

            var produced = ClassifyProducer(definition);
            if (produced == ReturnOwnership.Borrowed)
            {
                allProduce = false;
            }
            else
            {
                producer = produced;
            }
        }

        _capturesInProgress.Remove(id);
        info = new CaptureInfo(
            variable >= 0 ? variable : -1,
            mixed: anyVariable && variable < 0,
            allProduce ? producer : ReturnOwnership.Borrowed);
        _captureInfo[id] = info;
        return info;
    }

    /// <summary>
    /// Locals and by-value parameters declared by this function. <c>out</c> and <c>ref</c> parameters are
    /// storage the caller owns, so a value assigned to one has left this function; they are not tracked.
    /// </summary>
    private bool IsOwnVariable(ISymbol symbol)
        => symbol switch
        {
            ILocalSymbol { IsRef: false } => SymbolEqualityComparer.Default.Equals(symbol.ContainingSymbol, Function),
            IParameterSymbol { RefKind: RefKind.None or RefKind.In } => SymbolEqualityComparer.Default.Equals(symbol.ContainingSymbol, Function),
            _ => false,
        };

    private static ISymbol? GetAssignableSymbol(IOperation target)
        => target switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            _ => null,
        };

    private void AddVariable(ISymbol symbol)
    {
        if (!_variableIndex.ContainsKey(symbol))
        {
            _variableIndex.Add(symbol, _variables.Count);
            _variables.Add(symbol);
        }
    }

    /// <summary>The symbol written by an assignment target, if it is a tracked variable of this function.</summary>
    public int ResolveAssignmentTarget(IOperation target)
    {
        var symbol = GetAssignableSymbol(target);
        return symbol is not null && _variableIndex.TryGetValue(symbol, out var index) ? index : -1;
    }

    private readonly struct CaptureInfo
    {
        public CaptureInfo(int variable, bool mixed, ReturnOwnership producer)
        {
            Variable = variable;
            Mixed = mixed;
            Producer = producer;
        }

        public int Variable { get; }

        public bool Mixed { get; }

        public ReturnOwnership Producer { get; }
    }
}
