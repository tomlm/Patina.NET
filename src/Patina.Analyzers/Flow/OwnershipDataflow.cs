using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Flow;

/// <summary>
/// Forward dataflow over Roslyn's <see cref="ControlFlowGraph"/>, one graph per function body, iterated to a
/// fixed point with a worklist. Lambdas and local functions are analyzed as separate graphs.
/// </summary>
/// <remarks>
/// <para>
/// Finally regions are entered only through branches that list them in <see cref="ControlFlowBranch.FinallyRegions"/>.
/// Each finally body is analyzed once per continuation (where control goes after it), so a <c>return</c> path and
/// a fall-through path that share a finally do not pollute each other's states.
/// </para>
/// <para>
/// Catch and filter handlers are entered from every point in their try region where an operation may throw: the state
/// before each such operation (a call, a creation, a property, an await, an element access). An exception that leaves
/// a try/finally nested in the try (a <c>using</c>) runs that finally on its way to the handler. Exceptional entry into
/// a finally that isn't followed by a handler is ignored, since those paths end by rethrowing and never reach a
/// normal exit.
/// </para>
/// </remarks>
internal static class OwnershipDataflow
{
    /// <summary>Analyzes a method body and every lambda and local function inside it.</summary>
    public static FlowEvents Analyze(
        ControlFlowGraph graph,
        ISymbol function,
        OwnershipModel model,
        DisposableTracking tracking,
        CaptureAnalysis captured,
        CancellationToken cancellationToken,
        IReadOnlyList<ISymbol>? ownedMembers = null,
        IParameterSymbol? assumeTrue = null)
    {
        var events = new FlowEvents();
        AnalyzeGraph(graph, function, model, tracking, captured, events, cancellationToken, ownedMembers, assumeTrue);
        return events;
    }

    private static void AnalyzeGraph(
        ControlFlowGraph graph,
        ISymbol function,
        OwnershipModel model,
        DisposableTracking tracking,
        CaptureAnalysis captured,
        FlowEvents events,
        CancellationToken cancellationToken,
        IReadOnlyList<ISymbol>? ownedMembers = null,
        IParameterSymbol? assumeTrue = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var context = new FunctionContext(model, tracking, function, graph, captured, ownedMembers, assumeTrue);
        if (context.VariableCount > 0)
        {
            new Solver(context, cancellationToken).Run(events);
        }

        // Nested functions are separate graphs with their own variables.
        foreach (var block in graph.Blocks)
        {
            foreach (var operation in block.Operations)
            {
                AnalyzeLambdas(graph, operation, model, tracking, captured, events, cancellationToken);
            }

            if (block.BranchValue is { } branchValue)
            {
                AnalyzeLambdas(graph, branchValue, model, tracking, captured, events, cancellationToken);
            }
        }

        foreach (var localFunction in graph.LocalFunctions)
        {
            AnalyzeGraph(graph.GetLocalFunctionControlFlowGraph(localFunction, cancellationToken), localFunction, model, tracking, captured, events, cancellationToken);
        }
    }

    private static void AnalyzeLambdas(
        ControlFlowGraph graph,
        IOperation root,
        OwnershipModel model,
        DisposableTracking tracking,
        CaptureAnalysis captured,
        FlowEvents events,
        CancellationToken cancellationToken)
    {
        foreach (var operation in root.DescendantsAndSelf())
        {
            if (operation is IFlowAnonymousFunctionOperation lambda)
            {
                AnalyzeGraph(graph.GetAnonymousFunctionControlFlowGraph(lambda, cancellationToken), lambda.Symbol, model, tracking, captured, events, cancellationToken);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Worklist solver
    // ---------------------------------------------------------------------------------------------

    private sealed class Solver
    {
        private readonly FunctionContext _context;
        private readonly ControlFlowGraph _graph;
        private readonly OwnershipTransfer _transfer;
        private readonly CancellationToken _cancellationToken;
        private readonly Dictionary<FlowKey, FlowState> _inStates = new();
        private readonly Queue<FlowKey> _worklist = new();
        private readonly HashSet<FlowKey> _queued = new();
        private readonly Dictionary<FlowKey, FlowState> _exitEdges = new();
        /// <summary>For a block in a try region: each handler an exception from it reaches, and the finally regions it runs on the way, innermost first.</summary>
        private readonly Dictionary<int, List<(int Handler, ImmutableArray<ControlFlowRegion> Finallies)>> _handlersByBlock = new();

        public Solver(FunctionContext context, CancellationToken cancellationToken)
        {
            _context = context;
            _graph = context.Graph;
            _transfer = new OwnershipTransfer(context);
            _cancellationToken = cancellationToken;
            IndexHandlers(_graph.Root);
        }

        public void Run(FlowEvents events)
        {
            Propagate(new FlowKey(0, null), _context.CreateEntryState());

            while (_worklist.Count > 0)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var key = _worklist.Dequeue();
                _queued.Remove(key);
                ProcessBlock(key, _inStates[key], events: null);
            }

            // Reporting pass over the final states. Events aggregate per location, so every rule judges a
            // location on the union of all paths and contexts that reach it.
            foreach (var pair in _inStates)
            {
                ProcessBlock(pair.Key, pair.Value, events);
            }
        }

        private void ProcessBlock(FlowKey key, FlowState input, FlowEvents? events)
        {
            var block = _graph.Blocks[key.Ordinal];
            var reporting = events is not null;

            var handlers = reporting ? null : _handlersByBlock.TryGetValue(block.Ordinal, out var found) ? found : null;
            if (handlers is not null)
            {
                ToHandlers(handlers, key.Continuation, input);
            }

            if (block.Kind == BasicBlockKind.Exit)
            {
                if (reporting)
                {
                    _transfer.ApplyExit(input, events!, MemberExitState());
                }

                return;
            }

            var state = input.Clone();
            var first = true;
            foreach (var operation in block.Operations)
            {
                // The block's input already went to the handlers: what an operation may throw from is the state before it.
                if (handlers is not null && !first && MayThrow(operation))
                {
                    ToHandlers(handlers, key.Continuation, state);
                }

                first = false;
                _transfer.Apply(operation, state, events);
                _context.UpdateFlags(operation, state);
            }

            var fallThrough = block.FallThroughSuccessor;
            if (block.BranchValue is { } branchValue)
            {
                if (handlers is not null && !first && MayThrow(branchValue))
                {
                    ToHandlers(handlers, key.Continuation, state);
                }

                var role = block.ConditionalSuccessor is null
                    ? fallThrough?.Semantics switch
                    {
                        ControlFlowBranchSemantics.Return => RootRole.Return,
                        ControlFlowBranchSemantics.Throw => RootRole.Throw,
                        _ => RootRole.Use,
                    }
                    : RootRole.Condition;
                _transfer.Apply(branchValue, state, events, role);
                _context.UpdateFlags(branchValue, state);
            }

            if (reporting)
            {
                return;
            }

            if (block.ConditionalSuccessor is { } conditional && block.BranchValue is { } condition)
            {
                var takenWhen = block.ConditionKind == ControlFlowConditionKind.WhenTrue;

                // A constant condition ('while (true)', or 'disposing' in Dispose(bool)) has one real successor, and so does
                // a flag known on this path ('ok = true; return s;' then 'finally { if (!ok) s.Dispose(); }').
                if (TryGetConstantCondition(condition, out var constant) || _context.TryGetFlagValue(condition, state, out constant))
                {
                    Follow(block, constant == takenWhen ? conditional : fallThrough, key.Continuation, state);
                    return;
                }

                if (_context.HasMembers && MentionsDisposedFlag(condition))
                {
                    state[_context.GuardSlot] |= OwnState.Live;
                }

                var whenConditional = state.Clone();
                OwnershipTransfer.RefineNullCheck(_context, condition, takenWhen, whenConditional);
                OwnershipTransfer.RefineNullCheck(_context, condition, !takenWhen, state);
                OwnershipTransfer.RefineOwnershipTransfer(_context, condition, takenWhen, whenConditional);
                OwnershipTransfer.RefineOwnershipTransfer(_context, condition, !takenWhen, state);
                Follow(block, conditional, key.Continuation, whenConditional);
            }

            Follow(block, fallThrough, key.Continuation, state);
        }

        private void Follow(BasicBlock source, ControlFlowBranch? branch, Continuation? continuation, FlowState state)
        {
            if (branch is null)
            {
                return;
            }

            switch (branch.Semantics)
            {
                case ControlFlowBranchSemantics.StructuredExceptionHandling:
                    // The end of a finally region resumes its continuation; the end of a filter goes nowhere.
                    if (continuation is null || !IsInFinally(source))
                    {
                        return;
                    }

                    if (continuation.NextIndex < continuation.Regions.Length)
                    {
                        Propagate(
                            new FlowKey(continuation.Regions[continuation.NextIndex].FirstBlockOrdinal, continuation.Next()),
                            state);
                    }
                    else if (continuation.Destination is { } resume)
                    {
                        PropagateEdge(source, continuation, new FlowKey(resume.Ordinal, continuation.Outer), state);
                    }

                    return;

                case ControlFlowBranchSemantics.Throw:
                case ControlFlowBranchSemantics.Rethrow:
                case ControlFlowBranchSemantics.Error:
                case ControlFlowBranchSemantics.ProgramTermination:
                    return;
            }

            if (!branch.FinallyRegions.IsEmpty)
            {
                var next = new Continuation(branch.FinallyRegions, 1, branch.Destination, continuation);
                Propagate(new FlowKey(branch.FinallyRegions[0].FirstBlockOrdinal, next), state);
            }
            else if (branch.Destination is { } destination)
            {
                PropagateEdge(source, continuation, new FlowKey(destination.Ordinal, continuation), state);
            }
        }

        /// <summary>Propagates along an edge, remembering each edge into the exit block separately.</summary>
        private void PropagateEdge(BasicBlock source, Continuation? sourceContinuation, FlowKey key, FlowState state)
        {
            if (_graph.Blocks[key.Ordinal].Kind == BasicBlockKind.Exit && _context.HasMembers)
            {
                var edge = new FlowKey(source.Ordinal, sourceContinuation);
                if (_exitEdges.TryGetValue(edge, out var existing))
                {
                    existing.JoinFrom(state);
                }
                else
                {
                    _exitEdges.Add(edge, state.Clone());
                }
            }

            Propagate(key, state);
        }

        /// <summary>
        /// The state of the <c>[Owns]</c> members at Dispose exit, ignoring guard paths: a path that branched on
        /// a "disposed" flag and leaves without releasing or handing off any member (<c>if (_disposed) return;</c>).
        /// </summary>
        private FlowState? MemberExitState()
        {
            if (!_context.HasMembers || _exitEdges.Count == 0)
            {
                return null;
            }

            FlowState? kept = null;
            FlowState? all = null;
            foreach (var edge in _exitEdges.Values)
            {
                (all ??= new FlowState(edge.Count)).JoinFrom(edge);
                var acted = false;
                for (var i = 0; i < _context.VariableCount && !acted; i++)
                {
                    acted = _context.IsMember(i) && (edge[i] & (OwnState.Released | OwnState.Given | OwnState.Vacated | OwnState.Escaped | OwnState.Forgotten)) != 0;
                }

                var guard = !acted && (edge[_context.GuardSlot] & OwnState.Live) != 0;
                if (!guard)
                {
                    (kept ??= new FlowState(edge.Count)).JoinFrom(edge);
                }
            }

            return kept ?? all;
        }

        private void Propagate(FlowKey key, FlowState state)
        {
            if (_inStates.TryGetValue(key, out var existing))
            {
                if (!existing.JoinFrom(state))
                {
                    return;
                }
            }
            else
            {
                _inStates.Add(key, state.Clone());
            }

            if (_queued.Add(key))
            {
                _worklist.Enqueue(key);
            }
        }

        private static bool MentionsDisposedFlag(IOperation condition)
        {
            foreach (var operation in condition.DescendantsAndSelf())
            {
                var name = operation switch
                {
                    IFieldReferenceOperation field => field.Field.Name,
                    IPropertyReferenceOperation property => property.Property.Name,
                    _ => null,
                };

                if (name is not null && name.IndexOf("disposed", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private bool TryGetConstantCondition(IOperation condition, out bool value)
        {
            var negated = false;
            var operation = OperationHelpers.Unwrap(condition);
            while (operation is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } not)
            {
                negated = !negated;
                operation = OperationHelpers.Unwrap(not.Operand);
            }

            if (operation is { ConstantValue: { HasValue: true, Value: bool constant } })
            {
                value = constant ^ negated;
                return true;
            }

            if (operation is IParameterReferenceOperation parameter
                && SymbolEqualityComparer.Default.Equals(parameter.Parameter, _context.AssumeTrue))
            {
                value = !negated;
                return true;
            }

            value = false;
            return false;
        }

        private static bool IsInFinally(BasicBlock block)
        {
            for (var region = block.EnclosingRegion; region is not null; region = region.EnclosingRegion)
            {
                switch (region.Kind)
                {
                    case ControlFlowRegionKind.Finally:
                        return true;
                    case ControlFlowRegionKind.Filter:
                    case ControlFlowRegionKind.Catch:
                        return false;
                }
            }

            return false;
        }

        /// <summary>An exception from here: each handler gets the state, through the finally regions in between.</summary>
        private void ToHandlers(List<(int Handler, ImmutableArray<ControlFlowRegion> Finallies)> handlers, Continuation? continuation, FlowState state)
        {
            foreach (var (handler, finallies) in handlers)
            {
                if (finallies.IsEmpty)
                {
                    Propagate(new FlowKey(handler, continuation), state);
                }
                else
                {
                    var next = new Continuation(finallies, 1, _graph.Blocks[handler], continuation);
                    Propagate(new FlowKey(finallies[0].FirstBlockOrdinal, next), state);
                }
            }
        }

        /// <summary>
        /// Whether evaluating <paramref name="operation"/> may throw: it calls, creates, reads a property or an element, or
        /// awaits. A constant, a local, or an assignment of one doesn't, so it is no path into a catch. Neither does creating
        /// an object whose constructor only stores its arguments (a record's positional constructor), though its arguments
        /// and initializer may.
        /// </summary>
        private static bool MayThrow(IOperation operation)
        {
            switch (operation)
            {
                case IObjectCreationOperation { Constructor: { } constructor } when OwnershipSyntax.StoresOnly(constructor):
                    break;
                case IInvocationOperation:
                case IObjectCreationOperation:
                case IPropertyReferenceOperation:
                case IArrayElementReferenceOperation:
                case IAwaitOperation:
                case IDynamicInvocationOperation:
                case IDynamicMemberReferenceOperation:
                case IConversionOperation { OperatorMethod: not null }:
                case IBinaryOperation { OperatorMethod: not null }:
                case IUnaryOperation { OperatorMethod: not null }:
                    return true;
            }

            foreach (var child in operation.ChildOperations)
            {
                if (MayThrow(child))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Maps each block of a try region with catch handlers to those handlers, with the finally regions an exception
        /// runs on its way out (innermost first). A block inside a finally nested in the try isn't mapped: it runs under
        /// that finally's continuation, not the try's.
        /// </summary>
        private void IndexHandlers(ControlFlowRegion region)
        {
            if (region.Kind == ControlFlowRegionKind.TryAndCatch && region.NestedRegions.Length > 1)
            {
                var tryRegion = region.NestedRegions[0];
                for (var ordinal = tryRegion.FirstBlockOrdinal; ordinal <= tryRegion.LastBlockOrdinal; ordinal++)
                {
                    if (FinallyRegionsOut(_graph.Blocks[ordinal], tryRegion) is not { } finallies)
                    {
                        continue;
                    }

                    if (!_handlersByBlock.TryGetValue(ordinal, out var handlers))
                    {
                        handlers = new List<(int, ImmutableArray<ControlFlowRegion>)>();
                        _handlersByBlock.Add(ordinal, handlers);
                    }

                    for (var i = 1; i < region.NestedRegions.Length; i++)
                    {
                        handlers.Add((region.NestedRegions[i].FirstBlockOrdinal, finallies));
                    }
                }
            }

            foreach (var nested in region.NestedRegions)
            {
                IndexHandlers(nested);
            }
        }

        /// <summary>
        /// The finally regions an exception from <paramref name="block"/> runs before leaving <paramref name="tryRegion"/>,
        /// innermost first; null when the block is itself in a finally (or filter) nested in the try.
        /// </summary>
        private static ImmutableArray<ControlFlowRegion>? FinallyRegionsOut(BasicBlock block, ControlFlowRegion tryRegion)
        {
            var finallies = ImmutableArray.CreateBuilder<ControlFlowRegion>();
            for (var region = block.EnclosingRegion; region is not null && region != tryRegion; region = region.EnclosingRegion)
            {
                switch (region.Kind)
                {
                    case ControlFlowRegionKind.Finally:
                    case ControlFlowRegionKind.Filter:
                        return null;
                    case ControlFlowRegionKind.Try when region.EnclosingRegion is { Kind: ControlFlowRegionKind.TryAndFinally } tryAndFinally:
                        finallies.Add(tryAndFinally.NestedRegions[1]);
                        break;
                }
            }

            return finallies.ToImmutable();
        }
    }

    /// <summary>A worklist node: a block, analyzed in the context of the finally continuation it is running under.</summary>
    private readonly struct FlowKey : IEquatable<FlowKey>
    {
        public FlowKey(int ordinal, Continuation? continuation)
        {
            Ordinal = ordinal;
            Continuation = continuation;
        }

        public int Ordinal { get; }

        public Continuation? Continuation { get; }

        public bool Equals(FlowKey other) => Ordinal == other.Ordinal && Equals(Continuation, other.Continuation);

        public override bool Equals(object? obj) => obj is FlowKey other && Equals(other);

        public override int GetHashCode() => (Ordinal * 397) ^ (Continuation?.GetHashCode() ?? 0);
    }

    /// <summary>Where control goes after the finally region currently running: more finally regions, then a destination.</summary>
    private sealed class Continuation : IEquatable<Continuation>
    {
        public Continuation(ImmutableArray<ControlFlowRegion> regions, int nextIndex, BasicBlock? destination, Continuation? outer)
        {
            Regions = regions;
            NextIndex = nextIndex;
            Destination = destination;
            Outer = outer;
        }

        public ImmutableArray<ControlFlowRegion> Regions { get; }

        public int NextIndex { get; }

        public BasicBlock? Destination { get; }

        public Continuation? Outer { get; }

        public Continuation Next() => new(Regions, NextIndex + 1, Destination, Outer);

        public bool Equals(Continuation? other)
        {
            if (other is null)
            {
                return false;
            }

            if (ReferenceEquals(this, other))
            {
                return true;
            }

            if (NextIndex != other.NextIndex
                || Destination?.Ordinal != other.Destination?.Ordinal
                || Regions.Length != other.Regions.Length
                || !Equals(Outer, other.Outer))
            {
                return false;
            }

            for (var i = 0; i < Regions.Length; i++)
            {
                if (!ReferenceEquals(Regions[i], other.Regions[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as Continuation);

        public override int GetHashCode()
        {
            var hash = (NextIndex * 31) + (Destination?.Ordinal ?? -1);
            foreach (var region in Regions)
            {
                hash = (hash * 31) + region.FirstBlockOrdinal;
            }

            return (hash * 31) + (Outer?.GetHashCode() ?? 0);
        }
    }
}
