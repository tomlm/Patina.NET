using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Flow;

/// <summary>How a block-level root operation's value is consumed.</summary>
internal enum RootRole : byte
{
    /// <summary>A statement, or a branch condition: the value is only read.</summary>
    Use,

    /// <summary>A <c>return</c> value: ownership goes to the caller.</summary>
    Return,

    /// <summary>A branch condition: the value is read, and the branch may refine ownership.</summary>
    Condition,

    /// <summary>A thrown value: ownership leaves with the exception.</summary>
    Throw,
}

/// <summary>
/// The transfer function. Walks one block's operations in evaluation order, updating the
/// <see cref="FlowState"/> and, during the reporting pass, recording <see cref="FlowEvents"/>.
/// </summary>
/// <remarks>
/// Every read of a tracked variable is classified by the operation that consumes it. Only consumers known
/// to borrow (member access, borrowed arguments, null checks) keep the value Live; anything Patina cannot
/// follow marks it Escaped, so imprecision produces silence rather than false positives.
/// </remarks>
internal sealed class OwnershipTransfer
{
    private enum Action : byte
    {
        None,
        Use,
        Release,
        Give,
        ImplicitGive,
        HandOff,
        Take,
        Escape,
        Forget,
        StoreEscape,
        OutWrite,

        /// <summary>Stored in an owner of this object: the owner takes the value, the variable keeps a borrow.</summary>
        Lend,

        /// <summary>An out value taken out of an <c>[Owns]</c> collection: the variable owns it now.</summary>
        OutOwned,
    }

    private readonly FunctionContext _context;
    /// <summary>Expressions now carrying a given value, and the variable it came from (-1 when produced fresh).</summary>
    private readonly Dictionary<IOperation, int> _ownedTemporaries = new();

    /// <summary>For the PAT021 message: the escaped view expression per owner.</summary>
    private readonly Dictionary<int, string> _escapedViews = new();

    /// <summary>For PAT025: per allocator, where values allocated from it escaped, and how to describe each.</summary>
    private readonly Dictionary<int, List<(Location Location, string Description)>> _escapedAllocations = new();

    /// <summary>Whether any variable was ever linked to an allocator: until then, allocation bookkeeping is skipped.</summary>
    private bool _hasAllocations;

    /// <summary>The owner each variable was last lent to (an <c>[Owns]</c> member or collection of this object).</summary>
    private readonly Dictionary<int, ISymbol> _lentTo = new();

    /// <summary>Variables handed off with <c>Own.Escape</c>: a lambda capturing them afterwards is the owner they went to.</summary>
    private readonly HashSet<int> _handedOff = new();

    /// <summary>
    /// Per variable, the <c>[Consuming]</c> method that took it (null when different methods did), for the PAT002
    /// message "consumed by 'Build()'". Not used for a variable that is also given away some other way.
    /// </summary>
    private readonly Dictionary<int, string?> _consumedBy = new();

    /// <summary>Variables given away other than to a <c>[Consuming]</c> call.</summary>
    private readonly HashSet<int> _givenOtherwise = new();

    /// <summary>Set by classification when the consumer stores into an owner: the owning member.</summary>
    private ISymbol? _pendingOwner;
    private FlowState _state = null!;
    private FlowEvents? _events;

    public OwnershipTransfer(FunctionContext context)
    {
        _context = context;
    }

    /// <summary>Runs one root operation of a block.</summary>
    public void Apply(IOperation root, FlowState state, FlowEvents? events, RootRole role = RootRole.Use)
    {
        _state = state;
        _events = events;
        _ownedTemporaries.Clear();
        _storedNow.Clear();
        Visit(root, role);
    }

    /// <summary>Records the exit observation for every tracked variable.</summary>
    public void ApplyExit(FlowState state, FlowEvents events, FlowState? memberState = null)
    {
        for (var i = 0; i < _context.VariableCount; i++)
        {
            var variable = _context.GetVariable(i);
            if (_context.IsView(i))
            {
                continue; // a view owns nothing
            }

            if (_context.IsLocalPool(i))
            {
                // The pool's lifetime ends here: what was rented from it and escaped now outlives it (PAT025).
                if ((state[i] & OwnState.Live) != 0 && (state[i] & OwnState.AllocationEscaped) != 0
                    && _escapedAllocations.TryGetValue(i, out var escapes))
                {
                    foreach (var (escapeLocation, description) in escapes)
                    {
                        events.Add(FlowEventKind.AllocationOutlivesAllocator, variable, escapeLocation, state[i], description);
                    }
                }

                continue;
            }

            if (_context.IsMember(i))
            {
                events.Add(FlowEventKind.MemberExit, variable, DeclarationLocation(variable), (memberState ?? state)[i]);
            }
            else if (_context.IsTakenByLambda(i))
            {
                continue; // a lambda releases or keeps it
            }
            else if (_context.TryGetLambdaCapture(i, out var capture))
            {
                // Still owned at exit after a lambda captured it: ownership went to the lambda.
                events.Add(FlowEventKind.CapturedExit, variable, capture, state[i], "a lambda");
            }
            else
            {
                events.Add(FlowEventKind.Exit, variable, DeclarationLocation(variable), i == _context.ThisIndex ? ThisExitState(state) : state[i]);
            }
        }
    }

    /// <summary>
    /// <c>this</c> in a <c>[Consuming]</c> method is discharged by releasing it or giving it away, or by taking (or releasing)
    /// every <c>[Owns]</c> member out of it: what is left owns nothing.
    /// </summary>
    private OwnState ThisExitState(FlowState state)
    {
        var self = state[_context.ThisIndex];
        if (!_context.HasMembers || (self & OwnState.Live) == 0)
        {
            return self;
        }

        for (var i = 0; i < _context.VariableCount; i++)
        {
            if (_context.IsMember(i) && (state[i] & OwnState.Live) != 0)
            {
                return self;
            }
        }

        return (self & ~OwnState.Live) | OwnState.Given;
    }

    /// <summary>'this' left the method (released, given away, lost track of): its [Owns] members went with it.</summary>
    private void ReleaseThisMembers()
    {
        for (var i = 0; i < _context.VariableCount; i++)
        {
            if (_context.IsMember(i) && (_state[i] & OwnState.Live) != 0)
            {
                _state[i] = (_state[i] & ~OwnState.Live) | OwnState.Escaped;
            }
        }
    }

    /// <summary>"consumed by 'Build()'" when the variable was only ever given to one [Consuming] method.</summary>
    private string? DeadDetail(int variable)
        => !_givenOtherwise.Contains(variable) && _consumedBy.TryGetValue(variable, out var method) && method is not null
            ? $"consumed by '{method}()'"
            : null;

    /// <summary>
    /// Along a branch on a call with <c>[OwnsWhen(v)]</c> parameters (<c>if (!queue.TryAdd(s))</c>), those
    /// arguments are given away only on the side where the call returned <c>v</c>.
    /// </summary>
    public static void RefineOwnershipTransfer(FunctionContext context, IOperation condition, bool conditionValue, FlowState state)
    {
        var operation = OperationHelpers.Unwrap(condition);
        var value = conditionValue;
        while (operation is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } not)
        {
            value = !value;
            operation = OperationHelpers.Unwrap(not.Operand);
        }

        if (operation is not IInvocationOperation invocation)
        {
            return;
        }

        // _byId.TryRemove(id, out var x), TryOpen(p, out var s) on an [Owned] out: on the false side nothing came out.
        if (!value && Storage.HasOwnedOut(invocation, context.Model, context.Tracking))
        {
            foreach (var argument in invocation.Arguments)
            {
                var outValue = argument.Value is IDeclarationExpressionOperation declaration ? declaration.Expression : argument.Value;
                if (Storage.IsOwnedOut(argument, context.Model, context.Tracking) && context.Resolve(outValue) is var removed && removed >= 0)
                {
                    state[removed] = OwnState.Unassigned;
                }
            }

            if (Storage.IsOwnedOutRemoval(invocation))
            {
                return;
            }
        }

        // _byId.TryAdd(id, db) on an [Owns] collection: stored only when it returned true.
        if (IsConditionalStore(invocation.TargetMethod) && Storage.GetOwnedCollection(invocation.Instance, out var here) is not null)
        {
            foreach (var argument in invocation.Arguments)
            {
                if (value && argument.Parameter is { } stored && context.Model.IsCollectionStore(stored)
                    && context.Resolve(argument.Value) is var lent && lent >= 0 && (state[lent] & OwnState.Live) != 0)
                {
                    state[lent] = (state[lent] & ~OwnState.Live) | (here ? OwnState.Lent : OwnState.Given);
                }
            }

            return;
        }

        var ownership = context.Model.GetMethodOwnership(invocation.TargetMethod, context.Tracking);
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is { } parameter
                && ownership.GetParameter(parameter.Ordinal) is { Kind: ParameterOwnershipKind.OwnsWhen } conditional
                && conditional.WhenReturns == value)
            {
                var variable = context.Resolve(argument.Value);
                if (variable >= 0)
                {
                    state[variable] = OwnState.Given;
                }
            }
        }
    }

    /// <summary>
    /// Narrows the state along a conditional branch that tests a tracked variable for null: on the
    /// null side the variable holds nothing, so it cannot leak there.
    /// </summary>
    public static void RefineNullCheck(FunctionContext context, IOperation condition, bool conditionValue, FlowState state)
    {
        if (!TryGetNullTest(context, condition, out var variable, out var nullWhenTrue))
        {
            return;
        }

        if (nullWhenTrue == conditionValue)
        {
            state[variable] = OwnState.Unassigned;
        }
        else if ((state[variable] & OwnState.Vacated) != 0 && VariableType(context.GetVariable(variable)) is { IsReferenceType: true })
        {
            // Own.Give(ref x) left null behind: the non-null side (x?.Dispose(), if (x != null)) is not reached that way.
            var rest = state[variable] & ~OwnState.Vacated;
            state[variable] = rest == OwnState.None ? OwnState.Unassigned : rest;
        }
    }

    /// <summary>The type of a tracked local or parameter (null for 'this' and members).</summary>
    public static ITypeSymbol? VariableType(ISymbol variable)
        => variable switch
        {
            ILocalSymbol local => local.Type,
            IParameterSymbol parameter => parameter.Type,
            _ => null,
        };

    /// <summary>
    /// <c>Own.Give(x)</c>: gives the value away and resets the variable to its default (the parameter is <c>in</c>, a
    /// reference to the variable itself), so what is left is empty.
    /// </summary>
    private static bool IsClearingGive(IOperation? consumer)
        => consumer is IArgumentOperation { Parent: IInvocationOperation helper }
           && OwnershipModel.GetOwnHelper(helper.TargetMethod) == OwnHelper.Give;

    // ---------------------------------------------------------------------------------------------
    // Walk
    // ---------------------------------------------------------------------------------------------

    private void Visit(IOperation operation, RootRole role)
    {
        if (operation is IFlowAnonymousFunctionOperation lambda)
        {
            // Analyzed as its own graph; here, creating it uses (or takes) what it captures.
            OnNestedFunction(lambda.Symbol, lambda, role);
            return;
        }

        foreach (var child in operation.ChildOperations)
        {
            Visit(child, role);
        }

        if (operation is IInvocationOperation allocation && AllocatorOperand(allocation) is { } allocatorInstance)
        {
            OnAllocation(allocation, allocatorInstance, role);
        }

        // Own.Give(b).Url("x"): a [return: This] call on a value given away carries that value on.
        if (operation is IInvocationOperation { Instance: { } fluentReceiver } fluent
            && _ownedTemporaries.TryGetValue(OperationHelpers.Unwrap(fluentReceiver)!, out var carried)
            && _context.Model.GetMethodOwnership(fluent.TargetMethod, _context.Tracking).ReturnsReceiver)
        {
            _ownedTemporaries[fluent] = carried;
        }

        switch (operation)
        {
            case ILocalReferenceOperation or IParameterReferenceOperation or IFlowCaptureReferenceOperation
                or IFieldReferenceOperation or IPropertyReferenceOperation:
                OnReference(operation, role);
                break;

            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } when _context.ThisIndex >= 0:
                OnReference(operation, role);
                break;

            case ISimpleAssignmentOperation assignment:
                OnSlotWrite(assignment);
                OnAssignment(assignment);
                break;

            case IEventAssignmentOperation { Adds: false } unsubscribe:
                OnSlotWrite(unsubscribe);
                break;

            case IDeconstructionAssignmentOperation deconstruction:
                foreach (var (target, value) in OperationHelpers.DeconstructionPairs(deconstruction))
                {
                    Assign(target, value, TargetLocation(target));
                }

                break;

            case IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction } call:
                OnNestedFunction(call.TargetMethod);
                break;

            case IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } reference:
                OnNestedFunction(reference.Method, reference, role);
                break;

            case IInvocationOperation invocation when OwnershipModel.IsCollectionRemoval(invocation.TargetMethod):
                if (Storage.GetOwnedCollection(invocation.Instance, out _) is { } collection)
                {
                    ReleaseLends(collection, except: -1);
                }

                break;
        }
    }

    /// <summary>
    /// Creating a lambda, or calling (or referencing) a local function: each captured variable is used there, so
    /// capturing a released or given-away value is PAT002/PAT003, reported at the reference inside the function. A
    /// function that takes a captured value takes ownership with it.
    /// </summary>
    private void OnNestedFunction(ISymbol function, IOperation? delegateValue = null, RootRole role = RootRole.Use)
    {
        List<int>? borrowed = null;
        foreach (var (variable, location, taken) in _context.CapturesOf(function))
        {
            if (_context.IsView(variable))
            {
                continue; // views are judged where they are read
            }

            var before = _state[variable];
            if (!_handedOff.Contains(variable))
            {
                // Own.Escape(x); Task.Run(() => ...x...): the lambda is the invisible owner it was handed to.
                _events?.Add(FlowEventKind.Use, _context.GetVariable(variable), location, before);
            }

            // A 'using' variable is still disposed by its scope; the function only borrows it until then.
            if (taken && (before & OwnState.Live) != 0 && !_context.IsUsingVariable(variable))
            {
                _state[variable] = (before & ~OwnState.Live) | OwnState.Escaped;

                // A value allocated from an allocator here goes with the lambda: if it escapes, so does the value (PAT025).
                if (_state.GetLink(variable) > 0)
                {
                    (borrowed ??= new List<int>()).Add(variable);
                }
            }
            else if (!taken || _context.IsUsingVariable(variable))
            {
                (borrowed ??= new List<int>()).Add(variable);
            }
        }

        if (borrowed is not null && delegateValue is not null)
        {
            // The delegate borrows these: if it escapes, releasing them afterwards is PAT021.
            var value = delegateValue.Parent is IDelegateCreationOperation creation ? creation : delegateValue;
            OnDelegate(value, borrowed, role);
        }
    }

    /// <summary>Delegate locals and the owners their lambdas borrow.</summary>
    private readonly Dictionary<ISymbol, HashSet<int>> _delegateLocals = new(SymbolEqualityComparer.Default);

    /// <summary>Where a delegate value goes: escaping marks the owners it borrows; a local is followed.</summary>
    private void OnDelegate(IOperation value, IEnumerable<int> owners, RootRole role)
    {
        switch (DelegateDestination(value, role, out var local, out var storedBy))
        {
            case DelegateFate.Escapes:
                // Hooks.Current = () => cts.Cancel(); just before a try whose finally puts the old value back: the escape
                // lasts until that write (see OnSlotWrite). Anything else (run later, returned, a collection) is for good.
                var slot = storedBy is null ? 0 : RestorableSlot(storedBy, store: true);
                foreach (var owner in owners)
                {
                    // w.Hook = _ => w.Poke(): the delegate is reachable only through the value it captured, so it can't
                    // outlive it. Not for any other value the lambda captures, which w may outlive.
                    if (storedBy is ISimpleAssignmentOperation selfStore && IsHeldBy(selfStore.Target, owner))
                    {
                        continue;
                    }

                    if ((_state[owner] & OwnState.Released) != 0 && _events is not null)
                    {
                        // Already released (on some path) when the lambda leaves: it carries a dead value out.
                        _events.Add(FlowEventKind.ViewOutlivesOwner, _context.GetVariable(owner), value.Syntax.GetLocation(), _state[owner], "a lambda that captured it");
                    }

                    if ((_state[owner] & OwnState.Live) != 0)
                    {
                        // One restorable slot so far (on every path that escaped): the write that restores it ends the
                        // escape. A second slot, or any other escape, can't be undone that way.
                        var hook = slot > 0 && ((_state[owner] & OwnState.ViewEscaped) == 0 || _state.GetHook(owner) == slot) ? slot : FlowState.UnknownPool;
                        _state[owner] |= OwnState.ViewEscaped;
                        _state.SetHook(owner, hook);
                        _escapedViews[owner] = "a lambda that captured it";
                        if (slot > 0)
                        {
                            _storedNow.Add((storedBy!, owner));
                        }
                    }

                    if (_state.GetLink(owner) > 0 && (_state[owner] & (OwnState.Live | OwnState.Escaped)) != 0)
                    {
                        var name = _context.GetVariable(owner).Name;
                        MarkAllocationEscape(_state.GetLink(owner) - 1, value.Syntax.GetLocation(), $"'{name}', allocated from it, is captured by a lambda that escapes (returned, stored, or run later)");
                    }
                }

                break;

            case DelegateFate.Local:
                if (!_delegateLocals.TryGetValue(local!, out var held))
                {
                    _delegateLocals[local!] = held = new HashSet<int>();
                }

                held.UnionWith(owners);
                break;
        }
    }

    private enum DelegateFate : byte
    {
        Stays,
        Local,
        Escapes,
    }

    /// <summary>Owners a lambda just stored in a restorable slot, by the write that stored it: that write doesn't end its own escape.</summary>
    private readonly HashSet<(IOperation Write, int Owner)> _storedNow = new();

    /// <summary>Restorable slots by key (see <see cref="RestorableSlot"/>), numbered from 1 for <see cref="FlowState.GetHook"/>.</summary>
    private readonly Dictionary<string, int> _slots = new(System.StringComparer.Ordinal);

    /// <summary>
    /// A write to a restorable slot from the <c>finally</c> that guards it (<c>Hooks.Current = previous;</c>,
    /// <c>Changed -= handler;</c>): a lambda stored there earlier can't be reached any more, so the owners it borrowed are
    /// no longer escaped through it. Releasing them afterwards is fine. Every path must get here for the release to be
    /// quiet: states join, so a path that skipped the write keeps the escape.
    /// </summary>
    private void OnSlotWrite(IOperation write)
    {
        if (_slots.Count == 0)
        {
            return; // no lambda was stored in a restorable slot: the common case, and every assignment comes here
        }

        var slot = RestorableSlot(write, store: false);
        if (slot <= 0)
        {
            return;
        }

        for (var i = 0; i < _context.VariableCount; i++)
        {
            if ((_state[i] & OwnState.ViewEscaped) != 0 && _state.GetHook(i) == slot && !_storedNow.Contains((write, i)))
            {
                _state[i] &= ~OwnState.ViewEscaped;
                _state.SetHook(i, 0);
            }
        }
    }

    /// <summary>
    /// The slot a delegate is stored in (or a write to it), when the store can be undone: a field or property of a static,
    /// of <c>this</c>, of a local or parameter that is never reassigned, or of a readonly field of one of those; or an event
    /// of such a receiver, subscribed with a delegate local that is never reassigned (<c>-=</c> with a new lambda removes
    /// nothing). A store counts only when an exception can't skip the restore: it is inside a <c>try</c> with a
    /// <c>finally</c>, or the very next statement is one. A write restores the slot only from that <c>finally</c>. A
    /// property's setter is taken to replace what the property held. 0 when the slot can't be restored.
    /// </summary>
    private int RestorableSlot(IOperation write, bool store)
    {
        var member = write switch
        {
            ISimpleAssignmentOperation assignment => SlotKey(assignment.Target),
            IEventAssignmentOperation subscription => EventSlotKey(subscription),
            _ => null,
        };

        var guard = member is null ? null : store ? GuardingFinally(write.Syntax) : EnclosingFinally(write.Syntax);
        if (guard is null)
        {
            return 0;
        }

        var key = member + "#" + guard.SpanStart.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_slots.TryGetValue(key, out var id))
        {
            return id;
        }

        if (!store)
        {
            return 0; // nothing was ever stored there
        }

        id = _slots.Count + 1;
        _slots.Add(key, id);
        return id;
    }

    private string? SlotKey(IOperation target)
        => OperationHelpers.Unwrap(target) switch
        {
            IFieldReferenceOperation field when ReceiverKey(field.Instance, field.Field.IsStatic) is { } receiver
                => receiver + "." + field.Field.OriginalDefinition.ToDisplayString(),
            IPropertyReferenceOperation { Property.IsIndexer: false } property when ReceiverKey(property.Instance, property.Property.IsStatic) is { } receiver
                => receiver + "." + property.Property.OriginalDefinition.ToDisplayString(),
            _ => null,
        };

    private string? EventSlotKey(IEventAssignmentOperation subscription)
        => OperationHelpers.Unwrap(subscription.EventReference) is IEventReferenceOperation reference
           && ReceiverKey(reference.Instance, reference.Event.IsStatic) is { } receiver
           && OperationHelpers.Unwrap(subscription.HandlerValue) is ILocalReferenceOperation handler
           && _context.IsNeverReassigned(handler.Local)
            ? receiver + "." + reference.Event.OriginalDefinition.ToDisplayString() + "(" + VariableKey(handler.Local) + ")"
            : null;

    /// <summary>A receiver that is the same object every time this function names it, or null.</summary>
    private string? ReceiverKey(IOperation? instance, bool isStatic)
    {
        if (isStatic)
        {
            return "static";
        }

        return OperationHelpers.Unwrap(instance) switch
        {
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => "this",
            ILocalReferenceOperation local when _context.IsNeverReassigned(local.Local) => VariableKey(local.Local),
            IParameterReferenceOperation parameter when _context.IsNeverReassigned(parameter.Parameter) => VariableKey(parameter.Parameter),
            IFieldReferenceOperation { Field.IsReadOnly: true } field when ReceiverKey(field.Instance, field.Field.IsStatic) is { } outer
                => outer + "." + field.Field.Name,
            _ => null,
        };
    }

    private static string VariableKey(ISymbol variable)
        => variable.Name + "@" + (variable.Locations.Length > 0 ? variable.Locations[0].SourceSpan.Start : -1).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The <c>finally</c> that runs after a store on every path, exceptions included: the innermost <c>try</c> (with a
    /// <c>finally</c>) whose block contains the store, or one that is the next statement after the store's.
    /// </summary>
    private static FinallyClauseSyntax? GuardingFinally(SyntaxNode node)
    {
        var innermost = true;
        for (var current = node; current is not null; current = current.Parent)
        {
            if (current is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax)
            {
                return null;
            }

            if (current is not StatementSyntax statement)
            {
                continue;
            }

            if (statement.Parent is BlockSyntax block)
            {
                if (block.Parent is TryStatementSyntax { Finally: { } inside } enclosing && enclosing.Block == block)
                {
                    return inside;
                }

                // Only straight after the store itself: after an enclosing statement, more of it may run (and throw) first.
                var index = block.Statements.IndexOf(statement);
                if (innermost && index + 1 < block.Statements.Count && block.Statements[index + 1] is TryStatementSyntax { Finally: { } next })
                {
                    return next;
                }
            }

            innermost = false;
        }

        return null;
    }

    /// <summary>The <c>finally</c> a write is in, within this function (not in a lambda or local function inside it).</summary>
    private static FinallyClauseSyntax? EnclosingFinally(SyntaxNode node)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case FinallyClauseSyntax clause:
                    return clause;
                case AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax:
                    return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a store target (<c>w.Hook</c>, <c>w.Waits.AfterCollect</c>) is a member of the owner itself, or of an
    /// object only the owner holds: an <c>[Owns]</c> member, or a readonly field or get-only property the owner creates
    /// in its declaration (<c>Waits { get; } = new()</c>). A delegate kept there lives and dies with the owner. A member
    /// in between that may hold a shared object (passed in, or set from outside) doesn't count: the delegate could
    /// outlive the owner there.
    /// </summary>
    private bool IsHeldBy(IOperation target, int owner)
    {
        var current = OperationHelpers.Unwrap(target);
        var slot = true;
        while (current is IFieldReferenceOperation or IPropertyReferenceOperation { Property.IsIndexer: false })
        {
            var (member, instance) = current is IFieldReferenceOperation field
                ? ((ISymbol)field.Field, field.Instance)
                : (((IPropertyReferenceOperation)current).Property, ((IPropertyReferenceOperation)current).Instance);
            if (member.IsStatic || (!slot && !IsOwnPart(member)))
            {
                return false;
            }

            slot = false;
            current = OperationHelpers.Unwrap(instance);
        }

        return !slot && current is not null && _context.Resolve(current) == owner;
    }

    /// <summary>A member whose object belongs to its containing object: <c>[Owns]</c>, or created in its own readonly declaration.</summary>
    private static bool IsOwnPart(ISymbol member)
    {
        if (OwnershipModel.IsOwnsMember(member))
        {
            return true;
        }

        if (member is not (IFieldSymbol { IsReadOnly: true } or IPropertySymbol { SetMethod: null }))
        {
            return false;
        }

        foreach (var reference in member.DeclaringSyntaxReferences)
        {
            var initializer = reference.GetSyntax() switch
            {
                VariableDeclaratorSyntax declarator => declarator.Initializer,
                PropertyDeclarationSyntax property => property.Initializer,
                _ => null,
            };

            if (initializer?.Value is BaseObjectCreationExpressionSyntax)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A delegate escapes when it is returned, stored outside a local, subscribed to an event, added to a collection,
    /// or handed to something that runs it later (<c>Task.Run</c>, <c>StartNew</c>, <c>ContinueWith</c>, the thread
    /// pool) without waiting for it. Synchronous callbacks (LINQ, <c>List.ForEach</c>) and awaited work stay.
    /// </summary>
    private DelegateFate DelegateDestination(IOperation value, RootRole role, out ISymbol? local, out IOperation? storedBy)
    {
        local = null;
        storedBy = null;
        var consumer = OperationHelpers.GetConsumer(value, out var child);
        switch (consumer)
        {
            case null:
                return role == RootRole.Return ? DelegateFate.Escapes : DelegateFate.Stays;

            case IReturnOperation:
                return DelegateFate.Escapes;

            case ISimpleAssignmentOperation assignment when assignment.Value == child:
                switch (OperationHelpers.Unwrap(assignment.Target))
                {
                    case ILocalReferenceOperation target:
                        local = target.Local;
                        return DelegateFate.Local;
                    case IDiscardOperation:
                        return DelegateFate.Stays;
                    default:
                        storedBy = assignment;
                        return DelegateFate.Escapes; // a field, property, static, or element
                }

            case IEventAssignmentOperation { Adds: true } subscription when subscription.HandlerValue == child:
                storedBy = subscription;
                return DelegateFate.Escapes;

            case IArgumentOperation { Parameter: { } parameter, Parent: IInvocationOperation call }:
                if (_context.Model.IsCollectionStore(parameter))
                {
                    return DelegateFate.Escapes;
                }

                return RunsLater(call.TargetMethod) && !IsWaitedFor(call, role) ? DelegateFate.Escapes : DelegateFate.Stays;

            default:
                return DelegateFate.Stays;
        }
    }

    private static bool RunsLater(IMethodSymbol method)
    {
        var type = method.ContainingType?.OriginalDefinition;
        if (type is null || type.ContainingNamespace?.ToDisplayString() is not ("System.Threading.Tasks" or "System.Threading"))
        {
            return false;
        }

        return (type.Name, method.Name) switch
        {
            ("Task", "Run" or "ContinueWith") => true,
            ("TaskFactory", "StartNew") => true,
            ("ThreadPool", "QueueUserWorkItem" or "UnsafeQueueUserWorkItem") => true,
            _ => false,
        };
    }

    /// <summary>
    /// Whether the work a call starts is waited for right there: awaited (also through <c>ConfigureAwait</c>), or
    /// kept in a local or passed on (followed no further: silence). Discarded, returned, or stored, it runs on.
    /// </summary>
    private static bool IsWaitedFor(IInvocationOperation call, RootRole role)
    {
        if (call.Type?.SpecialType == SpecialType.System_Boolean)
        {
            return false; // ThreadPool.QueueUserWorkItem
        }

        IOperation current = call;
        for (var depth = 0; depth < 4; depth++)
        {
            var consumer = OperationHelpers.GetConsumer(current, out var child);
            switch (consumer)
            {
                case null:
                    return role != RootRole.Return && role != RootRole.Use;
                case IReturnOperation:
                    return false;
                case IExpressionStatementOperation:
                    return false; // Task.Run(...); as a statement: fire-and-forget, like _ = Task.Run(...)
                case ISimpleAssignmentOperation assignment when assignment.Value == child:
                    return OperationHelpers.Unwrap(assignment.Target) is ILocalReferenceOperation;
                case IInvocationOperation { TargetMethod.Name: "ConfigureAwait" } configure when configure.Instance == child:
                    current = configure;
                    continue;
                default:
                    return true; // awaited, waited on, or passed on
            }
        }

        return true;
    }

    /// <summary>
    /// Something was taken out of (or replaced in) an owner: a variable lent to it may be the value removed, which
    /// its new holder may release. Stop judging those variables rather than guess.
    /// </summary>
    private void ReleaseLends(ISymbol owner, int except)
    {
        foreach (var lent in _lentTo)
        {
            if (lent.Key != except && SymbolEqualityComparer.Default.Equals(lent.Value, owner) && (_state[lent.Key] & OwnState.Lent) != 0)
            {
                _state[lent.Key] = (_state[lent.Key] & ~OwnState.Lent) | OwnState.Escaped;
            }
        }
    }

    private static bool IsConditionalStore(IMethodSymbol method) => method.Name.StartsWith("Try", System.StringComparison.Ordinal);

    private void OnReference(IOperation reference, RootRole role)
    {
        if (reference is ILocalReferenceOperation delegateLocal && _delegateLocals.TryGetValue(delegateLocal.Local, out var borrowedBy)
            && !(OperationHelpers.GetConsumer(reference, out var written) is ISimpleAssignmentOperation target && target.Target == written))
        {
            OnDelegate(reference, borrowedBy, role);
        }

        if (_context.HasMembers && reference is not IInstanceReferenceOperation && _context.TryGetElementRelease(reference.Syntax, out var collection))
        {
            // foreach (var x in _items) x.Dispose(); releases the elements. The collection itself stays usable
            // (_items.Clear()), so it is no longer judged rather than marked released.
            _state[collection] = OwnState.Escaped;
            return;
        }

        var variable = _context.Resolve(reference);
        if (variable < 0)
        {
            return;
        }

        var consumer = OperationHelpers.GetConsumer(reference, out var child);
        string? detail = null;
        _pendingOwner = null;
        var action = consumer is null ? RootAction(role) : Classify(consumer, child, role, out detail);
        if (_pendingOwner is not null)
        {
            _lentTo[variable] = _pendingOwner;
        }

        if (action == Action.None)
        {
            return;
        }

        if (action is not (Action.Release or Action.OutWrite or Action.OutOwned or Action.Take) && IsBoxed(reference, child))
        {
            action = Action.StoreEscape;
            detail = "a boxed copy";
        }

        var before = _state[variable];

        // Compiler-generated disposal (using, await using) is never reported: a 'using' local that was
        // given away or released explicitly is handled by the dedicated rules, not as a double release.
        var report = _events is not null && !(reference.IsImplicit && (consumer?.IsImplicit ?? true));

        // Through a pattern alias ('f' in 's is FileStream f'), a diagnostic at 'f' names 'f'.
        var symbol = reference is ILocalReferenceOperation { Local: var local } && _context.IsPatternAliasLocal(local)
            ? local
            : _context.GetVariable(variable);

        // Compiler-generated references from 'using' point at the whole declarator: report at its name.
        var location = reference.Syntax is VariableDeclaratorSyntax declarator ? declarator.Identifier.GetLocation() : reference.Syntax.GetLocation();

        _role = role;
        if (_context.IsView(variable))
        {
            OnViewReference(variable, action, reference, consumer, before, report, symbol, location);
            return;
        }

        if ((before & OwnState.Lent) != 0 && action != Action.Use)
        {
            if (GivesAway(action, consumer, role))
            {
                // Released or handed to another owner while an owner of this object still holds it.
                if (report)
                {
                    var owner = _lentTo.TryGetValue(variable, out var lentTo) ? lentTo.Name : "an owner";
                    _events!.Add(FlowEventKind.LentGivenAway, symbol, location, before,
                        owner + "|" + (action == Action.Release ? "released" : "handed to another owner"));
                }
            }
            else if ((before & OwnState.Live) == 0 && action is not (Action.OutWrite or Action.OutOwned))
            {
                // A borrow returned, copied, or stored where nothing owns it: still a borrow.
                if (report)
                {
                    _events!.Add(FlowEventKind.Use, symbol, location, before);
                }

                return;
            }
        }

        // A value allocated from an allocator of this method, handed somewhere that may outlive the allocator.
        if (_state.GetLink(variable) is var allocator && allocator > 0 && (before & OwnState.Live) != 0
            && AllocationEscapes(action, consumer, child, role))
        {
            MarkAllocationEscape(allocator - 1, location, $"'{symbol.Name}', allocated from it, has escaped (returned, stored, or handed to another owner)");
        }

        if (action is Action.Give or Action.ImplicitGive or Action.HandOff or Action.Take)
        {
            if (action == Action.Give && consumer is IInvocationOperation consuming && consuming.Instance == child)
            {
                var name = consuming.TargetMethod.Name;
                _consumedBy[variable] = _consumedBy.TryGetValue(variable, out var previous) && previous != name ? null : name;
            }
            else
            {
                _givenOtherwise.Add(variable);
            }
        }

        var deadDetail = DeadDetail(variable);
        InvalidateViews(variable, action, location, before);
        if (action == Action.Use)
        {
            TrackDirectViewEscape(variable, reference, role);
            if (consumer is IInvocationOperation reset && reset.Instance == child
                && _context.Model.GetMethodOwnership(reset.TargetMethod, _context.Tracking).InvalidatesBorrows)
            {
                ResetViews(variable);
            }
        }

        switch (action)
        {
            case Action.Use:
                if (report)
                {
                    _events!.Add(FlowEventKind.Use, symbol, location, before, deadDetail);
                }

                break;

            case Action.Release:
                if (report)
                {
                    _events!.Add(FlowEventKind.Release, symbol, location, before, deadDetail);
                    CheckPool(variable, symbol, location, consumer);
                    if ((before & OwnState.Forgotten) != 0)
                    {
                        _events.Add(FlowEventKind.ForgottenRelease, symbol, location, before);
                    }
                }

                _state[variable] = OwnState.Released;
                break;

            case Action.Give:
            case Action.ImplicitGive:
            case Action.HandOff:
                // Own.Give(x) empties the 'using' variable, so the using's Dispose has nothing left to release: not PAT009.
                var outOfUsing = (before & OwnState.Live) != 0
                                 && _context.IsUsingVariable(variable)
                                 && !IsClearingGive(consumer)
                                 && !GiveStaysInUsingScope(consumer, child);
                if (report)
                {
                    var flags = (before & OwnState.Dead) != 0 && OwnershipSyntax.IsInLoopWithoutAssignment(reference.Syntax, symbol.Name)
                        ? FlowEventFlags.InLoop
                        : FlowEventFlags.None;
                    _events!.Add(action == Action.ImplicitGive ? FlowEventKind.ImplicitGive : FlowEventKind.Give, symbol, location, before, deadDetail, flags);
                    if (outOfUsing)
                    {
                        _events.Add(FlowEventKind.GiveOutOfUsing, symbol, location, before);
                    }
                }

                if (action == Action.HandOff)
                {
                    _handedOff.Add(variable);
                }

                // Giving a value out of a 'using' hands over one that will be disposed anyway: the receiver gets nothing.
                // Own.Escape hands it to an owner Patina cannot see: the result is not owned here either.
                if ((before & OwnState.Live) != 0 && !outOfUsing && action != Action.HandOff)
                {
                    MarkOwnedTemporary(consumer, reference, variable);
                }

                // A variable holding only a borrow (or null) gives nothing away: it stays as it was. On a path where it
                // may hold either, it is given away when it owned the value and unchanged when it didn't.
                if ((before & ~OwnState.Unassigned) != 0)
                {
                    _state[variable] = (IsClearingGive(consumer) ? OwnState.Vacated : OwnState.Given) | (before & OwnState.Unassigned);
                }

                break;

            case Action.Take:
                if ((before & OwnState.Live) != 0)
                {
                    MarkOwnedTemporary(consumer, reference, variable);
                }

                _state[variable] = OwnState.Unassigned;
                break;

            case Action.Lend:
                var lentOutOfUsing = (before & OwnState.Live) != 0 && _context.IsUsingVariable(variable);
                if (report)
                {
                    _events!.Add(FlowEventKind.Give, symbol, location, before);
                    if (lentOutOfUsing)
                    {
                        _events.Add(FlowEventKind.GiveOutOfUsing, symbol, location, before);
                    }
                }

                if ((before & OwnState.Live) != 0)
                {
                    _state[variable] = (before & ~OwnState.Live) | OwnState.Lent;
                }

                break;

            case Action.Escape:
                if (report)
                {
                    _events!.Add(FlowEventKind.Use, symbol, location, before);
                }

                _state[variable] = OwnState.Escaped;
                break;

            case Action.Forget:
                if (report)
                {
                    _events!.Add(FlowEventKind.Use, symbol, location, before);
                }

                _state[variable] = OwnState.Forgotten;
                break;

            case Action.StoreEscape:
                if (report)
                {
                    _events!.Add(FlowEventKind.Use, symbol, location, before);
                    _events.Add(FlowEventKind.StoreEscape, symbol, location, before, detail);
                }

                _state[variable] = OwnState.Escaped;
                break;

            case Action.OutWrite:
                ReportOutOverwrite(variable, symbol, location, before, report);
                _state[variable] = OwnState.Escaped;
                break;

            case Action.OutOwned:
                ReportOutOverwrite(variable, symbol, location, before, report);
                _state[variable] = OwnState.Live;
                _state.SetPool(variable, 0);
                _state.SetLink(variable, 0);
                break;
        }

        if (variable == _context.ThisIndex && _context.HasMembers && (_state[variable] & OwnState.Live) == 0)
        {
            ReleaseThisMembers();
        }
    }

    /// <summary>
    /// <c>TryMake(out s)</c> while <c>s</c> still owns a value: the callee writes over it, so the value is dropped, as
    /// an assignment would drop it (PAT001; for an <c>[Owns]</c> member in Dispose, PAT006).
    /// </summary>
    private void ReportOutOverwrite(int variable, ISymbol symbol, Location location, OwnState before, bool report)
    {
        if (!report || (before & OwnState.Live) == 0 || _context.TryGetLambdaCapture(variable, out _))
        {
            return;
        }

        if (_context.IsMember(variable))
        {
            _events!.Add(FlowEventKind.MemberExit, symbol, DeclarationLocation(symbol), before);
        }
        else
        {
            _events!.Add(FlowEventKind.Overwrite, symbol, location, before);
        }
    }

    /// <summary>
    /// A read of a view: any use checks that its owner is still alive. Handing the view anywhere that may
    /// outlive this method (returned, stored, captured, passed to generic storage) marks it escaped, so releasing
    /// the owner afterwards is PAT021.
    /// </summary>
    private void OnViewReference(int view, Action action, IOperation reference, IOperation? consumer, OwnState before, bool report, ISymbol symbol, Location location)
    {
        if (report && _state.GetLink(view) is var link && link > 0)
        {
            _events!.Add(FlowEventKind.ViewUse, symbol, location, before, _context.GetVariable(link - 1).Name);
        }

        // Copying into another view variable is just another view of the same owner, also through a conditional.
        if ((consumer is ISimpleAssignmentOperation copy && _context.ResolveAssignmentTarget(copy.Target) is var target && target >= 0 && _context.IsView(target))
            || (consumer is IFlowCaptureOperation capture && _context.CaptureOnlyFeedsViews(capture.Id)))
        {
            return;
        }

        // part.Slice(2), part[2..], (ReadOnlySpan<byte>)part: a further view; judge where that expression goes.
        if (ViewChainTop(reference) is var top && top != reference)
        {
            action = ChainAction(top);
        }

        switch (action)
        {
            case Action.Give:
            case Action.ImplicitGive:
            case Action.HandOff:
            case Action.Take:
            case Action.Escape:
            case Action.StoreEscape:
                _state[view] = (before & (OwnState.Dead | OwnState.Invalidated)) | OwnState.Escaped;
                break;
            case Action.OutWrite:
                _state[view] = OwnState.Unassigned;
                _state.SetLink(view, 0);
                break;
        }
    }

    /// <summary>
    /// The owner's value is released, given away, or lost track of: every view into it is now invalid (or, when Patina
    /// loses track of the owner, no longer judged). Releasing an owner whose view escaped is PAT021.
    /// </summary>
    private void InvalidateViews(int owner, Action action, Location location, OwnState before)
    {
        if (action == Action.Release && (before & OwnState.ViewEscaped) != 0 && _events is not null)
        {
            _events.Add(FlowEventKind.ViewOutlivesOwner, _context.GetVariable(owner), location, before,
                _escapedViews.TryGetValue(owner, out var escaped) ? escaped : "a view into it");
        }

        ReleaseAllocations(owner, action, location, before);

        OwnState? invalidated = action switch
        {
            Action.Release => OwnState.Released,

            // Given away or handed off: the memory lives on with its new owner (often together with the view,
            // as in 'return (Own.Escape(owner), slice)'), so stop judging its views rather than guess.
            Action.Give or Action.ImplicitGive or Action.HandOff or Action.Take
                or Action.Escape or Action.StoreEscape or Action.OutWrite => OwnState.Unassigned,
            _ => null,
        };

        if (invalidated is not { } state)
        {
            return;
        }

        for (var view = 0; view < _context.VariableCount; view++)
        {
            if (!_context.IsView(view) || _state.GetLink(view) != owner + 1)
            {
                continue;
            }

            var current = _state[view];
            if (state == OwnState.Released && (current & OwnState.Escaped) != 0 && _events is not null)
            {
                _events.Add(FlowEventKind.ViewOutlivesOwner, _context.GetVariable(owner), location, current, $"'{_context.GetVariable(view).Name}', a view into it,");
            }

            _state[view] = state;
            if (state == OwnState.Unassigned)
            {
                _state.SetLink(view, 0);
            }
        }
    }

    /// <summary>
    /// An <c>[InvalidatesBorrows]</c> call (an arena's <c>Reset()</c>): every view into the owner is invalid now, but the
    /// owner itself lives on.
    /// </summary>
    private void ResetViews(int owner)
    {
        for (var view = 0; view < _context.VariableCount; view++)
        {
            if (_context.IsView(view) && _state.GetLink(view) == owner + 1)
            {
                _state[view] = OwnState.Invalidated;
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Allocations (PAT025)
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// What an <c>[AllocatedFrom]</c> call allocates from: its receiver, or for <c>[AllocatedFrom(nameof(pool))]</c> the
    /// argument passed for that parameter (none when it was left to its default, such as a null meaning the shared pool).
    /// </summary>
    private IOperation? AllocatorOperand(IInvocationOperation invocation)
    {
        var ownership = _context.Model.GetMethodOwnership(invocation.TargetMethod, _context.Tracking);
        if (ownership.AllocatedFromReceiver)
        {
            return invocation.Instance;
        }

        if (ownership.AllocatedFromParameter < 0)
        {
            return null;
        }

        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter?.Ordinal == ownership.AllocatedFromParameter && argument.ArgumentKind != ArgumentKind.DefaultValue)
            {
                return argument.Value;
            }
        }

        return null;
    }

    /// <summary>
    /// The allocator behind an <c>[AllocatedFrom]</c> call: a variable this method owns and still holds. A parameter,
    /// field, or static allocator outlives the call, so nothing allocated from it is judged.
    /// </summary>
    private int ResolveAllocator(IOperation instance)
    {
        var allocator = _context.Resolve(instance);
        return allocator >= 0 && !_context.IsView(allocator) && !_context.IsMember(allocator) && (_state[allocator] & OwnState.Live) != 0
            ? allocator
            : -1;
    }

    /// <summary>
    /// <c>return pool.New();</c>, <c>_lease = pool.New();</c>: an allocation handed somewhere that can outlive this method
    /// straight away, with no variable in between. Assigned to a variable, it is linked to its allocator instead
    /// (see <see cref="OnAssignment"/>).
    /// </summary>
    private void OnAllocation(IInvocationOperation allocation, IOperation instance, RootRole role)
    {
        var allocator = ResolveAllocator(instance);
        if (allocator < 0)
        {
            return;
        }

        var consumer = OperationHelpers.GetConsumer(allocation, out var child);
        _pendingOwner = null;
        var action = consumer is null ? RootAction(role) : Classify(consumer, child, role, out _);
        _pendingOwner = null;
        if (AllocationEscapes(action, consumer, child, role))
        {
            MarkAllocationEscape(allocator, allocation.Syntax.GetLocation(), $"'{allocation.Syntax}', allocated from it, has escaped (returned, stored, or handed to another owner)");
        }
    }

    /// <summary>
    /// Whether an owned value goes somewhere that may outlive this method: returned, stored in a field, static, or
    /// collection, handed to an <c>[Owns]</c> parameter or member, or handed off with <c>Own.Escape</c>. Giving it to
    /// another local (also through <c>Own.Give</c>) keeps it here; anything Patina cannot follow is not judged.
    /// </summary>
    private bool AllocationEscapes(Action action, IOperation? consumer, IOperation child, RootRole role)
    {
        // Own.Give(x), Own.Take(ref x), Own.Claim(x): where the result goes decides.
        for (var depth = 0; depth < 8; depth++)
        {
            if (consumer is not IArgumentOperation { Parent: IInvocationOperation helper }
                || OwnershipModel.GetOwnHelper(helper.TargetMethod) is not (OwnHelper.Give or OwnHelper.Take or OwnHelper.Claim))
            {
                break;
            }

            consumer = OperationHelpers.GetConsumer(helper, out child);
            _pendingOwner = null;
            action = consumer is null ? RootAction(role) : Classify(consumer, child, role, out _);
            _pendingOwner = null;
        }

        switch (action)
        {
            case Action.HandOff:
            case Action.StoreEscape:
            case Action.Lend:
                return true;

            case Action.Give:
                // Handed to a wrapper (or other call) whose result stays in a local: followed no further.
                return !(consumer is IArgumentOperation { Parent: { } call } && ResultStaysLocal(call));

            default:
                return false;
        }
    }

    private static bool ResultStaysLocal(IOperation call)
        => OperationHelpers.GetConsumer(call, out var child) switch
        {
            ISimpleAssignmentOperation assignment when assignment.Value == child => OperationHelpers.Unwrap(assignment.Target) is ILocalReferenceOperation,
            IFlowCaptureOperation => true, // using (new Wrapper(x)) { } and other compiler-managed temporaries
            _ => false,
        };

    /// <summary>A value allocated from <paramref name="allocator"/> escaped: releasing the allocator afterwards is PAT025, reported here.</summary>
    private void MarkAllocationEscape(int allocator, Location location, string description)
    {
        if (allocator < 0 || allocator >= _context.VariableCount || (_state[allocator] & OwnState.Live) == 0)
        {
            return;
        }

        _hasAllocations = true;
        _state[allocator] |= OwnState.AllocationEscaped;
        if (!_escapedAllocations.TryGetValue(allocator, out var escapes))
        {
            _escapedAllocations[allocator] = escapes = new List<(Location, string)>();
        }

        foreach (var escape in escapes)
        {
            if (escape.Location.Equals(location))
            {
                return;
            }
        }

        escapes.Add((location, description));
    }

    /// <summary>
    /// The allocator is released: any value allocated from it that is still live, or that escaped, now points into
    /// freed memory (PAT025). Given away or lost track of, the allocator lives on elsewhere: stop judging its allocations.
    /// </summary>
    private void ReleaseAllocations(int allocator, Action action, Location location, OwnState before)
    {
        var released = action == Action.Release;
        if (!released && action is not (Action.Give or Action.ImplicitGive or Action.HandOff or Action.Take
                or Action.Escape or Action.StoreEscape or Action.OutWrite))
        {
            return;
        }

        if (!_hasAllocations)
        {
            return;
        }

        var symbol = _context.GetVariable(allocator);
        if (released && (before & OwnState.AllocationEscaped) != 0 && _events is not null
            && _escapedAllocations.TryGetValue(allocator, out var escapes))
        {
            foreach (var (escapeLocation, description) in escapes)
            {
                _events.Add(FlowEventKind.AllocationOutlivesAllocator, symbol, escapeLocation, before, description);
            }
        }

        for (var allocation = 0; allocation < _context.VariableCount; allocation++)
        {
            if (allocation == allocator || _context.IsView(allocation) || _state.GetLink(allocation) != allocator + 1)
            {
                continue;
            }

            var state = _state[allocation];
            if (released && (state & OwnState.Live) != 0 && _events is not null)
            {
                var name = _context.GetVariable(allocation).Name;
                _events.Add(FlowEventKind.AllocationOutlivesAllocator, symbol, location, state,
                    state == OwnState.Live ? $"'{name}', allocated from it, is still live" : $"'{name}', allocated from it, may still be live");
            }

            _state.SetLink(allocation, 0);
        }
    }

    /// <summary>
    /// PAT009 applies only when a given-away 'using' value outlives the using scope. Handing it to a wrapper that
    /// is itself a 'using' local (or using resource) in the same scope is fine: the wrapper is disposed first,
    /// and the second dispose does nothing.
    /// </summary>
    private static bool GiveStaysInUsingScope(IOperation? consumer, IOperation child)
    {
        switch (consumer)
        {
            case ISimpleAssignmentOperation assignment when assignment.Value == child:
                return IsUsingLocalTarget(assignment.Target);
            case IArgumentOperation { Parent: { } call }:
                return ResultGoesToUsing(call);
            default:
                return false; // return, yield return, [Owns] member, ...
        }
    }

    private static bool ResultGoesToUsing(IOperation producer)
    {
        for (var depth = 0; depth < 8; depth++)
        {
            switch (OperationHelpers.GetConsumer(producer, out var child))
            {
                case ISimpleAssignmentOperation assignment when assignment.Value == child:
                    return IsUsingLocalTarget(assignment.Target);
                case IFlowCaptureOperation:
                    return true; // using (new Wrapper(x)) { } and other compiler-managed temporaries
                case IArgumentOperation { Parent: { } outer }:
                    producer = outer; // nested wrappers: new GZipStream(new BufferedStream(x), ...)
                    continue;
                default:
                    return false;
            }
        }

        return false;
    }

    private static bool IsUsingLocalTarget(IOperation target)
        => OperationHelpers.Unwrap(target) is ILocalReferenceOperation local && OwnershipSyntax.IsUsingLocal(local.Local);

    private static bool IsBoxed(IOperation reference, IOperation outermost)
    {
        for (var current = reference; current != outermost && current.Parent is { } parent; current = parent)
        {
            if (parent is IConversionOperation { Conversion.IsUserDefined: false, Operand.Type.IsValueType: true, Type.IsReferenceType: true })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the action releases the value or hands it to an owner; returning it only lends it on.</summary>
    private static bool GivesAway(Action action, IOperation? consumer, RootRole role)
        => action switch
        {
            Action.Release or Action.HandOff or Action.Take or Action.Lend => true,
            Action.Give => !(consumer is null ? role == RootRole.Return : consumer is IReturnOperation),
            _ => false,
        };

    /// <summary>Remembers the expression that now carries the given value, so an assignment of it becomes Live.</summary>
    private void MarkOwnedTemporary(IOperation? consumer, IOperation reference, int source)
    {
        if (consumer is IArgumentOperation { Parent: IInvocationOperation invocation }
            && OwnershipModel.GetOwnHelper(invocation.TargetMethod) != OwnHelper.None)
        {
            _ownedTemporaries[invocation] = source; // Own.Give(x) / Own.Take(ref x)
        }
        else
        {
            _ownedTemporaries[reference] = source; // var b = a;
        }
    }

    /// <summary>
    /// <c>return owner.Memory;</c>, <c>_field = buf.AsMemory();</c>: a view expression built straight from the owner
    /// and handed somewhere that can outlive the method, with no view variable in between. Marks the owner.
    /// </summary>
    private void TrackDirectViewEscape(int owner, IOperation reference, RootRole role)
    {
        _role = role;
        var top = ViewChainTop(reference);
        if (top == reference)
        {
            return;
        }

        if (ChainAction(top) is Action.Give or Action.ImplicitGive or Action.HandOff or Action.Escape or Action.StoreEscape)
        {
            _state[owner] |= OwnState.ViewEscaped;
            _state.SetHook(owner, FlowState.UnknownPool);
            _escapedViews[owner] = $"'{top.Syntax}', a view into it,";
        }
    }

    private RootRole _role;

    /// <summary>The outermost view expression built from <paramref name="reference"/> (the reference itself if none).</summary>
    private static IOperation ViewChainTop(IOperation reference)
    {
        var top = reference;
        for (var depth = 0; depth < 16; depth++)
        {
            var consumer = OperationHelpers.GetConsumer(top, out var child);
            IOperation? next = consumer switch
            {
                IConversionOperation conversion when FunctionContext.IsViewType(conversion.Type) => conversion,
                IInvocationOperation invocation when invocation.Instance == child && FunctionContext.IsViewType(invocation.Type) => invocation,
                IArgumentOperation { Parent: IInvocationOperation { TargetMethod.IsExtensionMethod: true } extension } argument
                    when extension.Arguments.Length > 0 && extension.Arguments[0] == argument && FunctionContext.IsViewType(extension.Type) => extension,
                IArgumentOperation { Parent: IObjectCreationOperation creation } argument
                    when creation.Arguments.Length > 0 && creation.Arguments[0] == argument && FunctionContext.IsViewType(creation.Type) => creation,
                IPropertyReferenceOperation property when property.Instance == child && FunctionContext.IsViewType(property.Type) => property,
                IImplicitIndexerReferenceOperation indexer when indexer.Instance == child && FunctionContext.IsViewType(indexer.Type) => indexer,
                _ => null,
            };

            if (next is null)
            {
                break;
            }

            top = next;
        }

        return top;
    }

    /// <summary>What happens to a view expression: Use when it only feeds a local (a view variable follows it).</summary>
    private Action ChainAction(IOperation top)
    {
        var consumer = OperationHelpers.GetConsumer(top, out var child);
        if (consumer is ISimpleAssignmentOperation { Target: ILocalReferenceOperation or IParameterReferenceOperation } assignment && assignment.Value == child)
        {
            return Action.Use;
        }

        // view = flag ? view[1..] : default: the same, through the conditional's capture into a view variable.
        if (consumer is IFlowCaptureOperation capture && _context.CaptureOnlyFeedsViews(capture.Id))
        {
            return Action.Use;
        }

        return consumer is null ? RootAction(_role) : Classify(consumer, child, _role, out _);
    }

    /// <summary>A view takes its owner (directly, or through the view it was derived from) and is valid while the owner is.</summary>
    private void AssignView(int view, IOperation value)
    {
        var source = _context.ResolveViewSource(value);
        var owner = source < 0 ? -1 : _context.IsView(source) ? _state.GetLink(source) - 1 : source;
        if (owner < 0 || (_state[owner] & OwnState.Escaped) != 0)
        {
            // Viewing nothing tracked, or an owner Patina lost track of: not judged.
            _state[view] = OwnState.Unassigned;
            _state.SetLink(view, 0);
            return;
        }

        var ownerState = _state[owner];
        var state = (ownerState & OwnState.Dead) | ((ownerState & (OwnState.Live | OwnState.Forgotten | OwnState.Lent | OwnState.Unassigned)) != 0 ? OwnState.Live : OwnState.None);
        if (_context.TryGetLambdaCapture(view, out _))
        {
            // A lambda can run later: the view has escaped from the moment it exists.
            state = (state & OwnState.Dead) | OwnState.Escaped;
        }

        _state[view] = state == OwnState.None ? OwnState.Unassigned : state;
        _state.SetLink(view, owner + 1);
    }

    /// <summary>PAT011: a release through a pool instance must go to the pool the rental came from.</summary>
    private void CheckPool(int variable, ISymbol symbol, Location location, IOperation? consumer)
    {
        if (consumer is not IArgumentOperation { Parent: IInvocationOperation release })
        {
            return;
        }

        var rented = _state.GetPool(variable);
        var returned = _context.GetPoolKey(release);
        if (rented <= 0 || returned <= 0 || rented == returned)
        {
            return;
        }

        var from = _context.GetPoolIdentity(rented);
        var to = _context.GetPoolIdentity(returned);
        if (from.PoolType == to.PoolType)
        {
            _events!.Add(FlowEventKind.PoolMismatch, symbol, location, _state[variable], from.Display + "|" + to.Display);
        }
    }

    private void OnAssignment(ISimpleAssignmentOperation assignment)
        => Assign(assignment.Target, assignment.Value, TargetLocation(assignment.Target));

    /// <summary>A write of <paramref name="value"/> to <paramref name="target"/>: an assignment, or one target of a deconstruction.</summary>
    private void Assign(IOperation target, IOperation value, Location location)
    {
        // _stream = other; replaces what an [Owns] member held, possibly a value lent to it.
        if (_lentTo.Count > 0 && Storage.Classify(target, _context.Model, out _, out var owner) == StoreKind.OwnedHere
            && OperationHelpers.Unwrap(target) is IFieldReferenceOperation or IPropertyReferenceOperation { Property.IsIndexer: false })
        {
            ReleaseLends(owner!, except: _context.Resolve(value));
        }

        var variable = _context.ResolveAssignmentTarget(target);
        if (variable < 0)
        {
            return;
        }

        if (_context.IsView(variable))
        {
            AssignView(variable, value);
            return;
        }

        var before = _state[variable];
        UnlinkAllocations(variable);
        if (_context.IsLocalPool(variable))
        {
            // A local pool is Live from its creation; anything else assigned to it is a pool Patina doesn't judge.
            _state[variable] = FunctionContext.IsLocalPoolCreation(value) ? OwnState.Live : OwnState.Unassigned;
            _state.SetPool(variable, 0);
            _state.SetLink(variable, 0);
            return;
        }

        if ((before & OwnState.Live) != 0 && _events is not null)
        {
            var symbol = _context.GetVariable(variable);
            if (_context.IsMember(variable))
            {
                // Overwriting an [Owns] member in Dispose drops its value: it was not released.
                _events.Add(FlowEventKind.MemberExit, symbol, DeclarationLocation(symbol), before);
            }
            else if (!_context.TryGetLambdaCapture(variable, out _))
            {
                _events.Add(FlowEventKind.Overwrite, symbol, location, before);
            }
        }

        var produced = OperationHelpers.Unwrap(value);
        var pool = 0;
        var link = 0;
        var owned = false;
        if (_context.ClassifyProducer(produced) != ReturnOwnership.Borrowed)
        {
            owned = true;
            pool = produced is IInvocationOperation producer ? _context.GetPoolKey(producer) : FlowState.UnknownPool;
            link = AllocatorLink(produced);
        }
        else if (produced is not null && _ownedTemporaries.TryGetValue(produced, out var source))
        {
            owned = true;
            pool = source >= 0 ? _state.GetPool(source) : FlowState.UnknownPool;
            link = source >= 0 && !_context.IsView(source) ? _state.GetLink(source) : 0;
        }

        _state[variable] = owned ? OwnState.Live : OwnState.Unassigned;
        _state.SetPool(variable, pool);
        _state.SetLink(variable, link);
    }

    /// <summary>
    /// For a value produced by <c>allocator.New()</c> (an <c>[AllocatedFrom]</c> method, also through <c>Own.Give</c>) on an
    /// allocator this method owns: the allocator's index plus one; otherwise 0.
    /// </summary>
    private int AllocatorLink(IOperation? value)
    {
        for (var depth = 0; depth < 8; depth++)
        {
            if (OperationHelpers.Unwrap(value) is not IInvocationOperation invocation)
            {
                return 0;
            }

            if (OwnershipModel.GetOwnHelper(invocation.TargetMethod) == OwnHelper.Give && invocation.Arguments.Length == 1)
            {
                value = invocation.Arguments[0].Value;
                continue;
            }

            if (AllocatorOperand(invocation) is { } instance
                && ResolveAllocator(instance) is var allocator && allocator >= 0)
            {
                _hasAllocations = true;
                return allocator + 1;
            }

            return 0;
        }

        return 0;
    }

    /// <summary>The variable gets a new value: what was allocated from its old one is no longer judged against it.</summary>
    private void UnlinkAllocations(int allocator)
    {
        if (!_hasAllocations)
        {
            return;
        }

        for (var allocation = 0; allocation < _context.VariableCount; allocation++)
        {
            if (allocation != allocator && !_context.IsView(allocation) && _state.GetLink(allocation) == allocator + 1)
            {
                _state.SetLink(allocation, 0);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Classification of consumers
    // ---------------------------------------------------------------------------------------------

    /// <summary>An <c>[Owned] out</c> parameter (or <c>argN=owned</c>) of the method being analyzed.</summary>
    private bool IsOwnedOutParameter(IOperation target)
        => OperationHelpers.Unwrap(target) is IParameterReferenceOperation { Parameter: { RefKind: RefKind.Out, ContainingSymbol: IMethodSymbol method } parameter }
           && _context.Model.GetMethodOwnership(method, _context.Tracking).GetParameter(parameter.Ordinal).Kind == ParameterOwnershipKind.OwnedOut;

    private static Action RootAction(RootRole role)
        => role switch
        {
            RootRole.Return => Action.Give,
            RootRole.Throw => Action.Escape,
            _ => Action.Use,
        };

    private Action Classify(IOperation consumer, IOperation child, RootRole role, out string? detail)
    {
        detail = null;
        switch (consumer)
        {
            // (a, b) = ...: a target of a deconstruction is written, handled with the deconstruction.
            case ITupleOperation or IDeclarationExpressionOperation or IDeconstructionAssignmentOperation when OperationHelpers.IsDeconstructionTarget(child):
                return Action.None;

            case ISimpleAssignmentOperation assignment:
                if (assignment.Target == child)
                {
                    return Action.None; // a write, handled by OnAssignment
                }

                switch (Storage.Classify(assignment.Target, _context.Model, out var description, out var owner))
                {
                    case StoreKind.Variable:
                        // 's = t;' to this method's [Owned] out parameter hands the value to the caller, as a return does.
                        if (IsOwnedOutParameter(assignment.Target))
                        {
                            return Action.Give;
                        }

                        // 'var b = a;' aliases the owner: a give without Own.Give (PAT010).
                        return _context.ResolveAssignmentTarget(assignment.Target) >= 0 ? Action.ImplicitGive : Action.Escape;
                    case StoreKind.OwnsMember:
                        return Action.Give;
                    case StoreKind.OwnedHere:
                        _pendingOwner = owner;
                        return Action.Lend;
                    case StoreKind.Unowned:
                        detail = description;
                        return Action.StoreEscape;
                    default:
                        return Action.Escape;
                }

            case IInvocationOperation invocation when invocation.Instance == child:
                var receiverOwnership = _context.Model.GetMethodOwnership(invocation.TargetMethod, _context.Tracking);
                return receiverOwnership.ReleasesReceiver
                    ? Action.Release
                    : receiverOwnership.Consuming
                        ? Action.Give // [Consuming]: the method takes the receiver
                        : Action.Use;

            case IArgumentOperation argument:
                return ClassifyArgument(argument, role, out detail);

            case IDeclarationExpressionOperation { Parent: IArgumentOperation declared }:
                return ClassifyArgument(declared, role, out detail); // out var x

            case IPropertyReferenceOperation property when property.Instance == child:
            case IFieldReferenceOperation field when field.Instance == child:
            case IEventReferenceOperation eventReference when eventReference.Instance == child:
            case IArrayElementReferenceOperation:
            case IAwaitOperation:
            case IUnaryOperation:
            case IInterpolationOperation:
            case IIsTypeOperation:
            case IImplicitIndexerReferenceOperation:
                return Action.Use;

            case IBinaryOperation binary:
                return binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals
                       && (OperationHelpers.IsNullConstant(binary.LeftOperand) || OperationHelpers.IsNullConstant(binary.RightOperand))
                    ? Action.None
                    : Action.Use;

            case IIsNullOperation:
                return Action.None;

            case IConversionOperation { Conversion.IsUserDefined: true } conversion when FunctionContext.IsViewType(conversion.Type):
                return Action.Use; // Span<byte> s = buffer;

            case IIsPatternOperation pattern:
                // 'x is FileStream fs': fs is another name for x's value where it can't go stale (FunctionContext.AddPatternAliases),
                // so the test is only a test. Any other declaration is an alias Patina does not follow.
                return DeclaresSymbols(pattern.Pattern) && !_context.IsPatternAlias(pattern.Pattern) ? Action.Escape : Action.None;

            case IFlowCaptureOperation capture:
                // A capture of exactly this variable is transparent: its uses are judged where it is read. In a mixed
                // capture that is returned ('return c ? x : y;'), the arm that picks x gives it to the caller: a 'using'
                // x is then disposed under the caller (PAT009). Any other mixed capture goes where Patina can't follow.
                return !_context.IsMixedCapture(capture.Id) ? Action.None
                    : _context.IsReturnedCapture(capture.Id) ? Action.Give
                    : Action.Escape;

            case IReturnOperation:
                return Action.Give; // yield return

            case IArrayInitializerOperation { Parent: IArrayCreationOperation { IsImplicit: true } }:
                return Action.Use; // a params argument, e.g. a logging call

            default:
                // Pointer element access and other constructs without an IOperation shape are plain reads.
                return consumer.Kind == OperationKind.None ? Action.Use : Action.Escape;
        }
    }

    private Action ClassifyArgument(IArgumentOperation argument, RootRole role, out string? detail)
    {
        detail = null;
        var parameter = argument.Parameter;
        if (parameter is null)
        {
            return Action.Escape;
        }

        if (argument.Parent is IInvocationOperation helperCall)
        {
            switch (OwnershipModel.GetOwnHelper(helperCall.TargetMethod))
            {
                case OwnHelper.Give:
                case OwnHelper.Claim:
                    return Action.Give; // claiming a value you already own is a plain give
                case OwnHelper.Take:
                    return Action.Take;
                case OwnHelper.Escape:
                    return Action.HandOff;
                case OwnHelper.Forget:
                    return Action.Forget;
            }
        }

        switch (parameter.RefKind)
        {
            case RefKind.Out:
                // _byId.TryRemove(id, out x) on an [Owns] collection hands x over (null when it returns false).
                // So does an [Owned] out parameter (TryOpen(p, out s)).
                return Storage.IsOwnedOut(argument, _context.Model, _context.Tracking) ? Action.OutOwned : Action.OutWrite;
            case RefKind.Ref:
                return Action.Escape;
        }

        if (parameter.ContainingSymbol is not IMethodSymbol method)
        {
            return Action.Escape;
        }

        var ownership = _context.Model.GetMethodOwnership(method, _context.Tracking);
        if (ownership.GetParameter(parameter.Ordinal).Kind == ParameterOwnershipKind.OwnsWhen)
        {
            // Ownership depends on the call's result. Branching directly on it lets the branch decide
            // (RefineOwnershipTransfer); anything else is too indirect to follow, so stay silent.
            return role == RootRole.Condition && IsBranchedOn(argument.Parent) ? Action.Use : Action.Escape;
        }

        var parameterOwnership = ownership.GetParameter(parameter.Ordinal);

        // new StreamReader(s) over a 'using' local: the reader only borrows it (see Producers.WrapsOwned).
        if (parameterOwnership.Kind is ParameterOwnershipKind.Owns or ParameterOwnershipKind.OwnsUnless or ParameterOwnershipKind.OwnsIf
            && argument.Parent is IObjectCreationOperation wrapper && _context.Model.IsWrapper(wrapper.Type)
            && !Producers.IsOwnedArgument(_context.Model, _context.Tracking, argument.Value))
        {
            return Action.Use;
        }

        switch (parameterOwnership.Kind)
        {
            case ParameterOwnershipKind.Owns:
                return Action.Give; // the [Owns] or manifest declaration already makes the transfer explicit

            case ParameterOwnershipKind.Releases:
                return Action.Release;

            case ParameterOwnershipKind.OwnsUnless:
            case ParameterOwnershipKind.OwnsIf:
                var condition = GetConstantBooleanArgument(argument, parameterOwnership.ConditionParameter);
                if (condition is not { } value)
                {
                    return Action.Escape; // not a constant: never a false positive
                }

                var gives = parameterOwnership.Kind == ParameterOwnershipKind.OwnsUnless ? !value : value;
                return gives ? Action.Give : Action.Use;

            default:
                if (_context.Model.IsCollectionStore(parameter))
                {
                    if (argument.Parent is IInvocationOperation store && Storage.GetOwnedCollection(store.Instance, out var here) is { } collection)
                    {
                        // _items.Add(x) on an [Owns] collection. TryAdd stores only when it returns true: branching
                        // on it lets the branch decide (RefineOwnershipTransfer); anything else stays silent.
                        _pendingOwner = collection;
                        if (IsConditionalStore(store.TargetMethod))
                        {
                            return role == RootRole.Condition && IsBranchedOn(store) ? Action.Use : Action.Escape;
                        }

                        return here ? Action.Lend : Action.Give;
                    }

                    detail = "a collection";
                    return Action.StoreEscape;
                }

                // Any other generic parameter (Task.FromResult, Interlocked.Exchange) stores the value somewhere
                // Patina can't follow. A delegate call's isn't one: Action<Stream>'s T is a borrow for the call, as a
                // non-generic delegate's parameter is.
                return parameter.OriginalDefinition.Type.TypeKind == TypeKind.TypeParameter
                       && parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.DelegateInvoke }
                    ? Action.Escape
                    : Action.Use;
        }
    }

    /// <summary>Whether the call's result is the branch condition itself, possibly negated.</summary>
    private static bool IsBranchedOn(IOperation? call)
    {
        for (var current = call; current is not null; current = current.Parent)
        {
            if (current.Parent is null)
            {
                return true;
            }

            if (current.Parent is not (IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } or IParenthesizedOperation or IConversionOperation))
            {
                return false;
            }
        }

        return false;
    }

    private static bool? GetConstantBooleanArgument(IArgumentOperation argument, string? parameterName)
    {
        if (parameterName is null || argument.Parent is null)
        {
            return null;
        }

        IEnumerable<IArgumentOperation> siblings = argument.Parent switch
        {
            IInvocationOperation invocation => invocation.Arguments,
            IObjectCreationOperation creation => creation.Arguments,
            _ => System.Array.Empty<IArgumentOperation>(),
        };

        foreach (var sibling in siblings)
        {
            if (sibling.Parameter?.Name == parameterName)
            {
                return sibling.Value.ConstantValue is { HasValue: true, Value: bool value } ? value : null;
            }
        }

        return null;
    }

    private static bool DeclaresSymbols(IPatternOperation pattern)
    {
        foreach (var operation in pattern.DescendantsAndSelf())
        {
            switch (operation)
            {
                case IDeclarationPatternOperation { DeclaredSymbol: not null }:
                case IRecursivePatternOperation { DeclaredSymbol: not null }:
                case IListPatternOperation { DeclaredSymbol: not null }:
                    return true;
            }
        }

        return false;
    }

    /// <summary>Whether matching <paramref name="matched"/> can fail only for null: no type, or one every non-null input already is.</summary>
    private static bool IsOnlyNullTest(FunctionContext context, ITypeSymbol input, ITypeSymbol? matched)
    {
        if (matched is null || SymbolEqualityComparer.Default.Equals(matched, input))
        {
            return true;
        }

        var conversion = context.Model.Compilation.ClassifyCommonConversion(input, matched);
        return input.IsReferenceType && conversion.IsImplicit && (conversion.IsIdentity || conversion.IsReference);
    }

    private static bool TryGetNullTest(FunctionContext context, IOperation condition, out int variable, out bool nullWhenTrue)
    {
        variable = -1;
        nullWhenTrue = true;
        condition = OperationHelpers.Unwrap(condition)!;
        switch (condition)
        {
            case IIsNullOperation isNull:
                variable = context.Resolve(isNull.Operand);
                nullWhenTrue = true;
                break;

            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } binary:
                if (OperationHelpers.IsNullConstant(binary.RightOperand))
                {
                    variable = context.Resolve(binary.LeftOperand);
                }
                else if (OperationHelpers.IsNullConstant(binary.LeftOperand))
                {
                    variable = context.Resolve(binary.RightOperand);
                }

                nullWhenTrue = binary.OperatorKind == BinaryOperatorKind.Equals;
                break;

            case IIsPatternOperation pattern:
                variable = context.Resolve(pattern.Value);
                switch (pattern.Pattern)
                {
                    case IConstantPatternOperation constant when OperationHelpers.IsNullConstant(constant.Value):
                        nullWhenTrue = true;
                        break;
                    case INegatedPatternOperation { Pattern: IConstantPatternOperation negated } when OperationHelpers.IsNullConstant(negated.Value):
                        nullWhenTrue = false;
                        break;
                    // 'x is {}', 'x is {} y', or 'x is T y' with T a type x already is (its own, a base, an interface):
                    // only a null test. 'x is FileStream {}' on a Stream is a type test: failing it doesn't make x null.
                    case IRecursivePatternOperation { DeconstructionSubpatterns.Length: 0, PropertySubpatterns.Length: 0 } recursive
                        when IsOnlyNullTest(context, recursive.InputType, recursive.MatchedType):
                    case IDeclarationPatternOperation declaration
                        when IsOnlyNullTest(context, declaration.InputType, declaration.MatchedType):
                        nullWhenTrue = false;
                        break;
                    default:
                        variable = -1;
                        break;
                }

                break;

            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } not:
                if (TryGetNullTest(context, not.Operand, out variable, out var inner))
                {
                    nullWhenTrue = !inner;
                    return true;
                }

                return false;
        }

        return variable >= 0;
    }

    // ---------------------------------------------------------------------------------------------
    // Locations
    // ---------------------------------------------------------------------------------------------

    private static Location DeclarationLocation(ISymbol variable)
        => variable.Locations.Length > 0 ? variable.Locations[0] : Location.None;

    private static Location TargetLocation(IOperation target)
    {
        // Declarations ('var s = ...') are lowered to implicit assignments whose syntax is the declarator.
        return target.Syntax is VariableDeclaratorSyntax declarator
            ? declarator.Identifier.GetLocation()
            : target.Syntax.GetLocation();
    }
}
