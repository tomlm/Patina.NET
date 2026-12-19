using System.Collections.Generic;
using System.Linq;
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

    private readonly Dictionary<string, int> _poolKeys = new(System.StringComparer.Ordinal);
    private readonly List<PoolIdentity> _pools = new() { default };
    private readonly CaptureAnalysis _captures;
    private readonly int _memberCount;
    private bool[] _usingVariables = System.Array.Empty<bool>();

    /// <param name="ownedMembers">
    /// <c>[Owns]</c> fields and properties of the containing type to track through this body (a Dispose
    /// method): they start Live, and any still Live at exit are not released on every path (PAT006).
    /// </param>
    /// <param name="assumeTrue">A boolean parameter assumed true, such as <c>disposing</c> in <c>Dispose(bool)</c>.</param>
    public FunctionContext(
        OwnershipModel model,
        DisposableTracking tracking,
        ISymbol function,
        ControlFlowGraph graph,
        CaptureAnalysis captures,
        IReadOnlyList<ISymbol>? ownedMembers = null,
        IParameterSymbol? assumeTrue = null)
    {
        Model = model;
        Tracking = tracking;
        Function = function;
        Graph = graph;
        AssumeTrue = assumeTrue;
        _captures = captures;
        if (ownedMembers is not null)
        {
            foreach (var member in ownedMembers)
            {
                AddVariable(member.OriginalDefinition);
            }
        }

        _memberCount = _variables.Count;
        if (_memberCount > 0 && graph.OriginalOperation is { } body)
        {
            foreach (var (site, member) in ElementReleases.Find(body, model, tracking))
            {
                if (_variableIndex.TryGetValue(member.OriginalDefinition, out var index))
                {
                    _elementReleases[site] = index;
                }
            }
        }

        Initialize();
        FindFlags();
        _usingVariables = new bool[_variables.Count];
        for (var i = 0; i < _variables.Count; i++)
        {
            _usingVariables[i] = OwnershipSyntax.IsUsingLocal(_variables[i]);
        }
    }

    public OwnershipModel Model { get; }

    public DisposableTracking Tracking { get; }

    public ISymbol Function { get; }

    public ControlFlowGraph Graph { get; }

    public int VariableCount => _variables.Count;

    public ISymbol GetVariable(int index) => _variables[index];

    /// <summary>
    /// In a <c>[Consuming]</c> method of a tracked type: the index of the variable standing for <c>this</c> (keyed by the
    /// method symbol), which starts Live like an <c>[Owns]</c> parameter. -1 otherwise.
    /// </summary>
    public int ThisIndex { get; private set; } = -1;

    /// <summary>The name to report for a tracked variable: <c>this</c> for the receiver of a <c>[Consuming]</c> method.</summary>
    public static string DisplayName(ISymbol variable) => variable is IMethodSymbol ? "this" : variable.Name;

    /// <summary>A boolean parameter whose tests are treated as constant true.</summary>
    public IParameterSymbol? AssumeTrue { get; }

    /// <summary>Whether the variable is an <c>[Owns]</c> member of the containing type rather than a local.</summary>
    public bool IsMember(int index) => index < _memberCount;

    /// <summary>
    /// The pool behind an instance call that produces or releases a pooled value (<c>pool.Rent</c>,
    /// <c>pool.Return(x)</c>, a custom pool's <c>[Releases]</c> method): 0 for a static call, <see cref="FlowState.UnknownPool"/>
    /// when the pool cannot be identified, otherwise a key for <see cref="GetPoolIdentity"/>.
    /// </summary>
    public int GetPoolKey(IInvocationOperation invocation)
    {
        if (invocation.Instance is null && !invocation.TargetMethod.IsExtensionMethod)
        {
            return 0;
        }

        // Asked again on every pass over the block: computed once per call (it may read other declarations).
        if (!_poolIdentities.TryGetValue(invocation, out var identity))
        {
            identity = PoolIdentity.Of(invocation, Model.Compilation);
            _poolIdentities.Add(invocation, identity);
        }

        if (identity is null)
        {
            return FlowState.UnknownPool;
        }

        var text = identity.Value.PoolType + "|" + identity.Value.Key;
        if (!_poolKeys.TryGetValue(text, out var key))
        {
            key = _pools.Count;
            _pools.Add(identity.Value);
            _poolKeys.Add(text, key);
        }

        return key;
    }

    public PoolIdentity GetPoolIdentity(int key) => _pools[key];

    private readonly Dictionary<IInvocationOperation, PoolIdentity?> _poolIdentities = new();

    /// <summary>Whether any <c>[Owns]</c> members are tracked through this body.</summary>
    public bool HasMembers => _memberCount > 0;

    /// <summary>
    /// The state slot (after the variables) that is Live on paths that branched on a member named like
    /// <c>_disposed</c>/<c>IsDisposed</c>. Only present when <see cref="HasMembers"/>.
    /// </summary>
    public int GuardSlot => _variables.Count;

    // ---------------------------------------------------------------------------------------------
    // Flags: bool locals that branch conditions test
    // ---------------------------------------------------------------------------------------------

    // The bool locals a condition tests ('if (!ok)'), with their slot after the variables and the guard slot. A slot holds
    // Live when the flag may be true and Unassigned when it may be false, so joins (bitwise OR) merge them as they should.
    private readonly Dictionary<ILocalSymbol, int> _flagIndex = new(SymbolEqualityComparer.Default);

    private int FlagBase => _variables.Count + (HasMembers ? 1 : 0);

    /// <summary>The state slot of a flag local, or -1 when the local isn't one.</summary>
    public int FlagSlot(ILocalSymbol local) => _flagIndex.TryGetValue(local, out var index) ? FlagBase + index : -1;

    /// <summary>
    /// Records what an operation writes to flags: a constant (<c>ok = true;</c>, <c>var ok = false;</c>) sets the flag,
    /// any other write (a computed value, <c>out</c>, <c>&amp;=</c>, a deconstruction) makes it unknown.
    /// </summary>
    public void UpdateFlags(IOperation operation, FlowState state)
    {
        if (_flagIndex.Count == 0)
        {
            return;
        }

        foreach (var node in operation.DescendantsAndSelf())
        {
            if (node is not ILocalReferenceOperation reference || FlagSlot(reference.Local) is var slot && slot < 0)
            {
                continue;
            }

            if (node.Parent is ISimpleAssignmentOperation assignment && assignment.Target == node)
            {
                state[slot] = OperationHelpers.Unwrap(assignment.Value) is { ConstantValue: { HasValue: true, Value: bool value } }
                    ? value ? OwnState.Live : OwnState.Unassigned
                    : OwnState.Live | OwnState.Unassigned;
            }
            else if (IsOtherWrite(node))
            {
                state[slot] = OwnState.Live | OwnState.Unassigned;
            }
        }

        static bool IsOtherWrite(IOperation reference)
        {
            var current = reference;
            if (current.Parent is IDeclarationExpressionOperation declaration)
            {
                current = declaration;
            }

            switch (current.Parent)
            {
                case ICompoundAssignmentOperation compound when compound.Target == current:
                case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out }:
                    return true;
            }

            for (var ancestor = reference.Parent; ancestor is not null; ancestor = ancestor.Parent)
            {
                if (ancestor is IDeconstructionAssignmentOperation deconstruction)
                {
                    return deconstruction.Target.DescendantsAndSelf().Contains(reference);
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The value of a flag condition (<c>ok</c>, <c>!ok</c>, <c>ok == false</c>) when the flag is known on this path.
    /// </summary>
    public bool TryGetFlagValue(IOperation condition, FlowState state, out bool value)
    {
        value = false;
        if (_flagIndex.Count == 0)
        {
            return false;
        }

        var negated = false;
        var operation = OperationHelpers.Unwrap(condition);
        while (true)
        {
            switch (operation)
            {
                case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } not:
                    negated = !negated;
                    operation = OperationHelpers.Unwrap(not.Operand);
                    continue;

                case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } binary:
                    var left = OperationHelpers.Unwrap(binary.LeftOperand);
                    var right = OperationHelpers.Unwrap(binary.RightOperand);
                    var (flag, constant) = right is { ConstantValue: { HasValue: true, Value: bool r } } ? (left, r)
                        : left is { ConstantValue: { HasValue: true, Value: bool l } } ? (right, l)
                        : (null, false);
                    if (flag is null)
                    {
                        return false;
                    }

                    // 'ok == true' is 'ok'; 'ok == false' and 'ok != true' are '!ok'.
                    if (constant != (binary.OperatorKind == BinaryOperatorKind.Equals))
                    {
                        negated = !negated;
                    }

                    operation = flag;
                    continue;
            }

            break;
        }

        if (operation is not ILocalReferenceOperation local || FlagSlot(local.Local) is var slot && slot < 0)
        {
            return false;
        }

        switch (state[slot])
        {
            case OwnState.Live:
                value = !negated;
                return true;
            case OwnState.Unassigned:
                value = negated;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// The bool locals of this function that a branch condition tests, and that only this function's own statements
    /// write: not captured by a lambda or local function, not aliased by <c>ref</c> or address-of.
    /// </summary>
    private void FindFlags()
    {
        if (Graph.OriginalOperation is not { } body)
        {
            return;
        }

        var tested = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        foreach (var block in Graph.Blocks)
        {
            if (block.ConditionalSuccessor is not null && block.BranchValue is { } condition)
            {
                foreach (var node in condition.DescendantsAndSelf())
                {
                    if (node is ILocalReferenceOperation { Local: { IsRef: false, Type.SpecialType: SpecialType.System_Boolean } local }
                        && SymbolEqualityComparer.Default.Equals(local.ContainingSymbol, Function))
                    {
                        tested.Add(local);
                    }
                }
            }
        }

        if (tested.Count == 0)
        {
            return;
        }

        foreach (var node in body.DescendantsAndSelf())
        {
            if (node is not ILocalReferenceOperation reference || !tested.Contains(reference.Local))
            {
                continue;
            }

            var aliased = reference.Parent is IAddressOfOperation
                          || reference.Parent is ISimpleAssignmentOperation { IsRef: true } refAssignment && refAssignment.Value == reference
                          || reference.Parent is IVariableInitializerOperation { Parent: IVariableDeclaratorOperation { Symbol.IsRef: true } };
            var captured = false;
            for (var ancestor = reference.Parent; ancestor is not null && ancestor != body && !captured; ancestor = ancestor.Parent)
            {
                captured = ancestor is IAnonymousFunctionOperation or ILocalFunctionOperation;
            }

            if (aliased || captured)
            {
                tested.Remove(reference.Local);
            }
        }

        foreach (var local in tested)
        {
            _flagIndex.Add(local, _flagIndex.Count);
        }
    }

    /// <summary>The initial state at function entry: <c>[Owns]</c> parameters (and a consumed <c>this</c>) are Live, everything else Unassigned.</summary>
    public FlowState CreateEntryState()
    {
        // With members, one extra slot records whether the path branched on a "disposed" flag (see GuardSlot); then one
        // slot per flag, which starts with no value (a local is assigned before it is read).
        var state = new FlowState(_variables.Count + (HasMembers ? 1 : 0) + _flagIndex.Count);
        for (var i = 0; i < _variables.Count; i++)
        {
            state[i] = IsMember(i) || i == ThisIndex || (_variables[i] is IParameterSymbol parameter && OwnershipModel.IsOwnsParameter(parameter))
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
            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }:
                return ThisIndex;
            case IFieldReferenceOperation or IPropertyReferenceOperation when _memberCount > 0:
                var member = GetThisMember(operation);
                return member is not null && _variableIndex.TryGetValue(member, out var memberIndex) ? memberIndex : -1;
            default:
                return -1;
        }
    }

    /// <summary>True when a flow capture is defined from different values on different paths (a ternary or coalesce).</summary>
    public bool IsMixedCapture(CaptureId id) => GetCaptureInfo(id).Mixed;

    /// <summary>True when every read of a flow capture is returned from the function (not a <c>yield return</c>).</summary>
    public bool IsReturnedCapture(CaptureId id) => _captureReturned.TryGetValue(id, out var returned) && returned;

    private readonly Dictionary<CaptureId, bool> _captureReturned = new();

    // The values the function returns: branch values of blocks that leave by Return.
    private readonly HashSet<IOperation> _returnedValues = new();

    /// <summary>
    /// True when every read of a flow capture is assigned straight to a view variable: <c>view = c ? view[1..] : view</c>.
    /// The value stays in a view the analysis follows, as if assigned directly.
    /// </summary>
    public bool CaptureOnlyFeedsViews(CaptureId id)
    {
        if (!_captureTargets.TryGetValue(id, out var targets) || targets is null)
        {
            return false;
        }

        foreach (var assigned in targets)
        {
            var target = assigned;
            if (target is IFlowCaptureReferenceOperation captured
                && _captureDefinitions.TryGetValue(captured.Id, out var definitions)
                && definitions.Count == 1)
            {
                target = definitions[0];
            }

            if (ResolveAssignmentTarget(target) is var index && (index < 0 || !IsView(index)))
            {
                return false;
            }
        }

        return true;
    }

    // Per capture: the local/parameter targets its reads are assigned to, or null if any read goes elsewhere.
    private readonly Dictionary<CaptureId, List<IOperation>?> _captureTargets = new();

    /// <summary>
    /// Classifies an expression that produces a new owned value regardless of flow state, including a flow
    /// capture of one (a ternary or switch expression whose arms all produce owned values).
    /// </summary>
    public ReturnOwnership ClassifyProducer(IOperation? operation)
        => Producers.Classify(Model, Tracking, operation, id => GetCaptureInfo(id).Producer);

    /// <summary>Captured by a lambda: a leak is reported at <paramref name="location"/> as PAT005.</summary>
    public bool TryGetLambdaCapture(int variable, out Location location)
        => _captures.TryGetLambdaCapture(_variables[variable], out location);

    /// <summary>Taken by a lambda (released, handed off, or stored there): not this function's to release.</summary>
    public bool IsTakenByLambda(int variable) => _captures.IsTakenByLambda(_variables[variable]);

    /// <summary>
    /// The tracked variables a lambda or local function captures, with the first reference inside it and whether
    /// it takes ownership of each (see <see cref="CaptureAnalysis"/>).
    /// </summary>
    public IEnumerable<(int Variable, Location Location, bool Taken)> CapturesOf(ISymbol function)
    {
        foreach (var (symbol, location, taken) in _captures.CapturesOf(function))
        {
            if (_variableIndex.TryGetValue(symbol, out var index))
            {
                yield return (index, location, taken);
            }
        }
    }

    /// <summary>Declared by a <c>using</c> declaration or statement.</summary>
    public bool IsUsingVariable(int variable) => _usingVariables[variable];

    /// <summary>
    /// Whether this reference (to an <c>[Owns]</c> collection member, or to a local snapshot of one) is enumerated
    /// by a loop that releases every element (see <see cref="ElementReleases"/>); if so, the member's index.
    /// </summary>
    public bool TryGetElementRelease(SyntaxNode syntax, out int member) => _elementReleases.TryGetValue(syntax, out member);

    private readonly Dictionary<SyntaxNode, int> _elementReleases = new();

    private readonly HashSet<ILocalSymbol> _removedLocals = new(SymbolEqualityComparer.Default);

    // ---------------------------------------------------------------------------------------------
    // Pre-pass
    // ---------------------------------------------------------------------------------------------

    private void Initialize()
    {
        var assignments = new List<(IOperation Target, IOperation Value)>();
        foreach (var block in Graph.Blocks)
        {
            if (block is { ConditionalSuccessor: null, BranchValue: { } value, FallThroughSuccessor.Semantics: ControlFlowBranchSemantics.Return })
            {
                _returnedValues.Add(value);
            }
        }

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
            // In a [Consuming] method the receiver is owned, like an [Owns] parameter. The method symbol stands for 'this'.
            if (OwnershipModel.IsConsuming(method) && !OwnershipModel.IsReturnsReceiver(method) && Model.IsTracked(method.ContainingType, Tracking))
            {
                ThisIndex = _variables.Count;
                AddVariable(method);
            }

            foreach (var parameter in method.Parameters)
            {
                if (OwnershipModel.IsOwnsParameter(parameter))
                {
                    AddVariable(parameter);
                }
            }
        }

        // Out values the caller owns: taken out of an [Owns] collection (_byId.TryRemove(id, out var x)), or from an
        // [Owned] out parameter (TryOpen(p, out var s)).
        foreach (var local in _removedLocals)
        {
            if (IsOwnVariable(local))
            {
                AddVariable(local);
            }
        }

        // Variables assigned a freshly produced owned value.
        foreach (var assignment in assignments)
        {
            var target = GetAssignableSymbol(assignment.Target);
            if (target is not null && IsOwnVariable(target)
                && ClassifyProducer(assignment.Value) != ReturnOwnership.Borrowed)
            {
                AddVariable(target);
            }
        }

        // Local pools: 'var pool = ArrayPool<T>.Shared.WithLimit(n);' or 'ArrayPool<T>.Create(...)'. Not owned (an ArrayPool
        // has no Dispose), but an allocator whose lifetime is this method: PAT025 judges what is rented from it.
        foreach (var assignment in assignments)
        {
            if (GetAssignableSymbol(assignment.Target) is ILocalSymbol { IsRef: false } target
                && !_variableIndex.ContainsKey(target)
                && SymbolEqualityComparer.Default.Equals(target.ContainingSymbol, Function)
                && IsLocalPoolCreation(assignment.Value))
            {
                AddVariable(target);
                _localPools.Add(target);
            }
        }

        // Variables assigned Own.Give(x), Own.Take(ref x), or an alias of a tracked variable, to a fixed point.
        bool added;
        do
        {
            added = false;
            _captureInfo.Clear();
            foreach (var assignment in assignments)
            {
                var target = GetAssignableSymbol(assignment.Target);
                if (target is null || _variableIndex.ContainsKey(target) || !IsOwnVariable(target))
                {
                    continue;
                }

                var value = OperationHelpers.Unwrap(assignment.Value);
                var source = value switch
                {
                    IInvocationOperation { Arguments.Length: 1 } invocation
                        when OwnershipModel.GetOwnHelper(invocation.TargetMethod) is OwnHelper.Give or OwnHelper.Take
                        => invocation.Arguments[0].Value,
                    ILocalReferenceOperation or IParameterReferenceOperation => value,
                    _ => null,
                };

                if (source is not null && Resolve(source) >= 0)
                {
                    AddVariable(target);
                    added = true;
                }
            }
        }
        while (added);

        AddPatternAliases(assignments);

        // Views: span/memory/pointer locals derived from an owned value (or from another view), to a fixed point.
        bool addedView;
        do
        {
            addedView = false;
            _captureInfo.Clear();
            foreach (var assignment in assignments)
            {
                if (GetAssignableSymbol(assignment.Target) is ILocalSymbol target
                    && !_variableIndex.ContainsKey(target)
                    && IsOwnVariable(target)
                    && IsViewType(target.Type)
                    && ResolveViewSource(assignment.Value) >= 0)
                {
                    AddVariable(target);
                    _views.Add(target);
                    addedView = true;
                }
            }
        }
        while (addedView);

        // Capture facts depend on the variable set, which is now final.
        _captureInfo.Clear();
    }

    private readonly HashSet<ISymbol> _views = new(SymbolEqualityComparer.Default);

    // 'x is FileStream f' (and a switch case): the value tested, and the local the pattern declares for it.
    private readonly List<(IOperation Value, ILocalSymbol Alias)> _patternCandidates = new();
    private readonly HashSet<ILocalSymbol> _patternAliases = new(SymbolEqualityComparer.Default);

    /// <summary>The local a pattern declares for the whole value it tests (<c>FileStream f</c>, <c>{ } f</c>), if any.</summary>
    public static ILocalSymbol? PatternAlias(IPatternOperation pattern)
        => pattern switch
        {
            IDeclarationPatternOperation { DeclaredSymbol: ILocalSymbol alias } => alias,
            IRecursivePatternOperation { DeclaredSymbol: ILocalSymbol alias } => alias,
            _ => null,
        };

    /// <summary>Whether <paramref name="local"/> is a pattern's other name for a tracked variable (see <see cref="AddPatternAliases"/>).</summary>
    public bool IsPatternAliasLocal(ILocalSymbol local) => _patternAliases.Contains(local);

    /// <summary>Whether the pattern's declared local is another name for the tracked variable it tests (see <see cref="AddPatternAliases"/>).</summary>
    public bool IsPatternAlias(IPatternOperation pattern) => PatternAlias(pattern) is { } alias && _patternAliases.Contains(alias);

    /// <summary>
    /// In <c>s is FileStream f</c>, <c>f</c> is another name for the value <c>s</c> owns: it resolves to <c>s</c>'s
    /// slot, so releasing or giving away either acts on both. Only while the alias can't go stale: <c>f</c> is written
    /// nowhere else, <c>s</c> is written at most once, neither is passed by reference, and no lambda or local function
    /// reads <c>f</c>. Otherwise the pattern stays an escape, as Patina can't follow it.
    /// </summary>
    private void AddPatternAliases(List<(IOperation Target, IOperation Value)> assignments)
    {
        foreach (var (value, alias) in _patternCandidates)
        {
            _captureInfo.Clear();
            var source = Resolve(value);
            if (source < 0 || _variableIndex.ContainsKey(alias) || source == ThisIndex || IsMember(source) || IsView(source))
            {
                continue;
            }

            var symbol = _variables[source];
            if (WriteCount(assignments, alias) != 0 || WriteCount(assignments, symbol) > 1
                || IsPassedByReference(alias) || IsPassedByReference(symbol) || IsReadInNestedFunction(alias))
            {
                continue;
            }

            _variableIndex.Add(alias, source);
            _patternAliases.Add(alias);
        }

        _captureInfo.Clear();
    }

    private static int WriteCount(List<(IOperation Target, IOperation Value)> assignments, ISymbol symbol)
    {
        var count = 0;
        foreach (var (target, _) in assignments)
        {
            if (GetAssignableSymbol(OperationHelpers.Unwrap(target)!) is { } written && SymbolEqualityComparer.Default.Equals(written, symbol))
            {
                count++;
            }
        }

        return count;
    }

    private bool IsPassedByReference(ISymbol symbol)
    {
        foreach (var operation in Graph.OriginalOperation.DescendantsAndSelf())
        {
            if (operation is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument
                && GetAssignableSymbol(OperationHelpers.Unwrap(argument.Value) is IDeclarationExpressionOperation declaration ? declaration.Expression : OperationHelpers.Unwrap(argument.Value)!) is { } passed
                && SymbolEqualityComparer.Default.Equals(passed, symbol))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsReadInNestedFunction(ILocalSymbol local)
    {
        foreach (var operation in Graph.OriginalOperation.DescendantsAndSelf())
        {
            if (operation is ILocalReferenceOperation reference && SymbolEqualityComparer.Default.Equals(reference.Local, local))
            {
                for (var parent = reference.Parent; parent is not null && parent != Graph.OriginalOperation; parent = parent.Parent)
                {
                    if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the variable is a view: a <c>Span</c>, <c>Memory</c>, <c>ArraySegment</c>, or pointer into memory
    /// another variable owns. Views own nothing; they become invalid when their owner is released or given away.
    /// </summary>
    public bool IsView(int index) => _views.Contains(_variables[index]);

    private readonly HashSet<ISymbol> _localPools = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// A local pool (<c>ArrayPool&lt;T&gt;.Shared.WithLimit(n)</c>, <c>ArrayPool&lt;T&gt;.Create(...)</c>): Live from its
    /// creation to the end of the method, never a leak, and an allocator for PAT025.
    /// </summary>
    public bool IsLocalPool(int index) => _localPools.Contains(_variables[index]);

    /// <summary>A fresh <c>System.Buffers.ArrayPool&lt;T&gt;</c>: <c>pool.WithLimit(n)</c> or <c>ArrayPool&lt;T&gt;.Create(...)</c>.</summary>
    public static bool IsLocalPoolCreation(IOperation? value)
        => OperationHelpers.Unwrap(value) is IInvocationOperation { TargetMethod: { Name: "WithLimit" or "Create" } method }
           && method.ReturnType is INamedTypeSymbol { Name: "ArrayPool", Arity: 1, ContainingNamespace: { Name: "Buffers", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
           && (method.Name == "WithLimit" || method.ContainingType is { Name: "ArrayPool", Arity: 1 });

    public static bool IsViewType(ITypeSymbol? type)
        => type is IPointerTypeSymbol
           || (type is INamedTypeSymbol { IsGenericType: true, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } named
               && named.Name is "Span" or "ReadOnlySpan" or "Memory" or "ReadOnlyMemory" or "ArraySegment");

    /// <summary>
    /// The tracked variable (owner or view) an expression views into: through conversions, slicing, extension
    /// methods (<c>buf.AsSpan()</c>), member access (<c>owner.Memory.Span</c>), view constructors
    /// (<c>new Span&lt;byte&gt;(p, n)</c>), and pointer arithmetic. -1 when it views nothing tracked.
    /// </summary>
    public int ResolveViewSource(IOperation? operation)
    {
        for (var depth = 0; depth < 16 && operation is not null; depth++)
        {
            var resolved = Resolve(operation);
            if (resolved >= 0)
            {
                return resolved;
            }

            switch (operation)
            {
                case IConversionOperation conversion:
                    operation = conversion.Operand;
                    continue;
                case IParenthesizedOperation parenthesized:
                    operation = parenthesized.Operand;
                    continue;
                case IInvocationOperation { Instance: { } instance }:
                    operation = instance;
                    continue;
                case IInvocationOperation { TargetMethod.IsExtensionMethod: true, Arguments.Length: > 0 } extension:
                    operation = extension.Arguments[0].Value;
                    continue;
                case IPropertyReferenceOperation { Instance: { } instance }:
                    operation = instance;
                    continue;
                case IImplicitIndexerReferenceOperation indexer:
                    operation = indexer.Instance;
                    continue;
                case IObjectCreationOperation creation when IsViewType(creation.Type) && creation.Arguments.Length > 0:
                    operation = creation.Arguments[0].Value;
                    continue;
                case IFlowCaptureReferenceOperation capture:
                    return ResolveCapturedViewSource(capture.Id);
                case IBinaryOperation { Type: IPointerTypeSymbol } arithmetic:
                    operation = arithmetic.LeftOperand.Type is IPointerTypeSymbol ? arithmetic.LeftOperand : arithmetic.RightOperand;
                    continue;
                default:
                    return -1;
            }
        }

        return -1;
    }

    /// <summary>
    /// <c>c ? rest : rest[..i]</c>, <c>c ? default : rest[1..]</c>: a conditional whose every branch views the same
    /// variable (a <c>default</c> branch views nothing) views that variable.
    /// </summary>
    private int ResolveCapturedViewSource(CaptureId id)
    {
        if (!_captureDefinitions.TryGetValue(id, out var definitions) || !_viewCapturesInProgress.Add(id))
        {
            return -1;
        }

        try
        {
            var source = -1;
            foreach (var definition in definitions)
            {
                if (OperationHelpers.Unwrap(definition) is IDefaultValueOperation or ILiteralOperation { ConstantValue: { HasValue: true, Value: null } })
                {
                    continue;
                }

                var resolved = ResolveViewSource(definition);
                if (resolved < 0 || (source >= 0 && resolved != source))
                {
                    return -1;
                }

                source = resolved;
            }

            return source;
        }
        finally
        {
            _viewCapturesInProgress.Remove(id);
        }
    }

    private readonly HashSet<CaptureId> _viewCapturesInProgress = new();

    private void Collect(IOperation root, List<(IOperation Target, IOperation Value)> assignments)
    {
        foreach (var operation in root.DescendantsAndSelf())
        {
            switch (operation)
            {
                case IFlowCaptureReferenceOperation reference:
                    // Whether every read of the capture is returned ('return c ? x : y;', 'return y ?? x;'). In the flow graph a
                    // returned value is the branch value of a block that leaves by Return, not an IReturnOperation.
                    var returned = OperationHelpers.GetConsumer(reference, out var outermost) is null && _returnedValues.Contains(outermost);
                    _captureReturned[reference.Id] = returned && (!_captureReturned.TryGetValue(reference.Id, out var before) || before);

                    _captureTargets.TryGetValue(reference.Id, out var targets);
                    if (!_captureTargets.ContainsKey(reference.Id) || targets is not null)
                    {
                        // The target may itself be captured: view = c ? a : b assigns capture to capture.
                        if (OperationHelpers.GetConsumer(reference, out var fed) is ISimpleAssignmentOperation feedAssignment
                            && feedAssignment.Value == fed)
                        {
                            (targets ??= new List<IOperation>()).Add(feedAssignment.Target);
                            _captureTargets[reference.Id] = targets;
                        }
                        else
                        {
                            _captureTargets[reference.Id] = null;
                        }
                    }

                    break;

                case IFlowCaptureOperation capture:
                    if (!_captureDefinitions.TryGetValue(capture.Id, out var definitions))
                    {
                        definitions = new List<IOperation>();
                        _captureDefinitions.Add(capture.Id, definitions);
                    }

                    definitions.Add(capture.Value);
                    break;

                case ISimpleAssignmentOperation assignment:
                    assignments.Add((assignment.Target, assignment.Value));
                    break;

                // var (a, b) = (File.OpenRead(p), File.OpenRead(q)): each target is assigned its element.
                case IDeconstructionAssignmentOperation deconstruction:
                    assignments.AddRange(OperationHelpers.DeconstructionPairs(deconstruction));
                    break;

                case IIsPatternOperation pattern when PatternAlias(pattern.Pattern) is { } alias:
                    _patternCandidates.Add((pattern.Value, alias));
                    break;

                case IInvocationOperation call when Storage.HasOwnedOut(call, Model, Tracking):
                    foreach (var argument in call.Arguments)
                    {
                        var value = OperationHelpers.Unwrap(argument.Value);
                        if (value is IDeclarationExpressionOperation declaration)
                        {
                            value = declaration.Expression;
                        }

                        if (Storage.IsOwnedOut(argument, Model, Tracking) && value is ILocalReferenceOperation local)
                        {
                            _removedLocals.Add(local.Local);
                        }
                    }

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

    private readonly Dictionary<ISymbol, bool> _neverReassigned = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// Whether a local or by-value parameter of this function holds the same object throughout: declared here, and never
    /// written after its declaration (no assignment, compound assignment, deconstruction, <c>++</c>, or <c>ref</c>/<c>out</c>
    /// argument), not in a nested lambda or local function either. Its members then name the same place each time.
    /// </summary>
    public bool IsNeverReassigned(ISymbol symbol)
    {
        if (symbol is not (ILocalSymbol { IsRef: false } or IParameterSymbol { RefKind: RefKind.None or RefKind.In })
            || !SymbolEqualityComparer.Default.Equals(symbol.ContainingSymbol, Function))
        {
            return false;
        }

        if (_neverReassigned.TryGetValue(symbol, out var known))
        {
            return known;
        }

        var result = true;
        foreach (var operation in Graph.OriginalOperation.DescendantsAndSelf())
        {
            var written = operation switch
            {
                ISimpleAssignmentOperation assignment => assignment.Target,
                ICompoundAssignmentOperation compound => compound.Target,
                ICoalesceAssignmentOperation coalesce => coalesce.Target,
                IIncrementOrDecrementOperation increment => increment.Target,
                IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument => argument.Value,
                IDeconstructionAssignmentOperation deconstruction => deconstruction.Target,
                _ => null,
            };

            if (written is not null && Writes(written, symbol))
            {
                result = false;
                break;
            }
        }

        _neverReassigned[symbol] = result;
        return result;

        // x = ..., (x, y) = ..., var (x, y) = ...: the variable itself, not a member of it (x.Hook = ...).
        static bool Writes(IOperation target, ISymbol symbol)
            => OperationHelpers.Unwrap(target) switch
            {
                ITupleOperation tuple => tuple.Elements.Any(element => Writes(element, symbol)),
                IDeclarationExpressionOperation declaration => Writes(declaration.Expression, symbol),
                { } other => GetAssignableSymbol(other) is { } written && SymbolEqualityComparer.Default.Equals(written, symbol),
                null => false,
            };
    }

    /// <summary>A field or (non-indexer) property of <c>this</c>, as its original definition.</summary>
    public static ISymbol? GetThisMember(IOperation? operation)
        => OperationHelpers.Unwrap(operation) switch
        {
            IFieldReferenceOperation { Instance: IInstanceReferenceOperation } field => field.Field.OriginalDefinition,
            IPropertyReferenceOperation { Instance: IInstanceReferenceOperation, Arguments.Length: 0 } property => property.Property.OriginalDefinition,
            _ => null,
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
        var symbol = GetAssignableSymbol(target) ?? (_memberCount > 0 ? GetThisMember(target) : null);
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
