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

    /// <summary>A <c>return</c> value: ownership moves to the caller.</summary>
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
        Move,
        ImplicitMove,
        HandOff,
        Take,
        Escape,
        Forget,
        StoreEscape,
        OutWrite,
    }

    private readonly FunctionContext _context;
    /// <summary>Expressions now carrying a moved value, and the variable it came from (-1 when produced fresh).</summary>
    private readonly Dictionary<IOperation, int> _ownedTemporaries = new();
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
        Visit(root, role);
    }

    /// <summary>Records the exit observation for every tracked variable.</summary>
    public void ApplyExit(FlowState state, FlowEvents events, FlowState? memberState = null)
    {
        for (var i = 0; i < _context.VariableCount; i++)
        {
            var variable = _context.GetVariable(i);
            if (_context.IsMember(i))
            {
                events.Add(FlowEventKind.MemberExit, variable, DeclarationLocation(variable), (memberState ?? state)[i]);
            }
            else if (_context.TryGetLambdaCapture(i, out var capture))
            {
                // Still owned at exit after a lambda captured it: ownership went to the lambda.
                events.Add(FlowEventKind.CapturedExit, variable, capture, state[i], "a lambda");
            }
            else
            {
                events.Add(FlowEventKind.Exit, variable, DeclarationLocation(variable), state[i]);
            }
        }
    }

    /// <summary>
    /// Along a branch on a call with <c>[OwnsWhen(v)]</c> parameters (<c>if (!queue.TryAdd(s))</c>), those
    /// arguments are moved only on the side where the call returned <c>v</c>.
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
                    state[variable] = OwnState.Moved;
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
        if (TryGetNullTest(context, condition, out var variable, out var nullWhenTrue) && nullWhenTrue == conditionValue)
        {
            state[variable] = OwnState.Unassigned;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Walk
    // ---------------------------------------------------------------------------------------------

    private void Visit(IOperation operation, RootRole role)
    {
        if (operation is IFlowAnonymousFunctionOperation)
        {
            // Analyzed as its own graph. A capture is a borrow; see CaptureAnalysis.
            return;
        }

        foreach (var child in operation.ChildOperations)
        {
            Visit(child, role);
        }

        switch (operation)
        {
            case ILocalReferenceOperation or IParameterReferenceOperation or IFlowCaptureReferenceOperation
                or IFieldReferenceOperation or IPropertyReferenceOperation:
                OnReference(operation, role);
                break;

            case ISimpleAssignmentOperation assignment:
                OnAssignment(assignment);
                break;
        }
    }

    private void OnReference(IOperation reference, RootRole role)
    {
        var variable = _context.Resolve(reference);
        if (variable < 0)
        {
            return;
        }

        var consumer = OperationHelpers.GetConsumer(reference, out var child);
        string? detail = null;
        var action = consumer is null ? RootAction(role) : Classify(consumer, child, role, out detail);
        if (action == Action.None)
        {
            return;
        }

        if (action is not (Action.Release or Action.OutWrite or Action.Take) && IsBoxed(reference, child))
        {
            action = Action.StoreEscape;
            detail = "a boxed copy";
        }

        var before = _state[variable];

        // Compiler-generated disposal (using, await using) is never reported: a 'using' local that was
        // moved or released explicitly is handled by the dedicated rules, not as a double release.
        var report = _events is not null && !(reference.IsImplicit && (consumer?.IsImplicit ?? true));
        var symbol = _context.GetVariable(variable);
        var location = reference.Syntax.GetLocation();

        switch (action)
        {
            case Action.Use:
                if (report)
                {
                    _events!.Add(FlowEventKind.Use, symbol, location, before);
                }

                break;

            case Action.Release:
                if (report)
                {
                    _events!.Add(FlowEventKind.Release, symbol, location, before);
                    CheckPool(variable, symbol, location, consumer);
                    if ((before & OwnState.Forgotten) != 0)
                    {
                        _events.Add(FlowEventKind.ForgottenRelease, symbol, location, before);
                    }
                }

                _state[variable] = OwnState.Released;
                break;

            case Action.Move:
            case Action.ImplicitMove:
            case Action.HandOff:
                var outOfUsing = (before & OwnState.Live) != 0
                                 && _context.IsUsingVariable(variable)
                                 && !MoveStaysInUsingScope(consumer, child);
                if (report)
                {
                    var flags = (before & OwnState.Dead) != 0 && OwnershipSyntax.IsInLoopWithoutAssignment(reference.Syntax, symbol.Name)
                        ? FlowEventFlags.InLoop
                        : FlowEventFlags.None;
                    _events!.Add(action == Action.ImplicitMove ? FlowEventKind.ImplicitMove : FlowEventKind.Move, symbol, location, before, flags: flags);
                    if (outOfUsing)
                    {
                        _events.Add(FlowEventKind.MoveOutOfUsing, symbol, location, before);
                    }
                }

                // Moving out of a 'using' hands over a value that will be disposed anyway: the receiver gets nothing.
                // Own.Escape hands it to an owner Patina cannot see: the result is not owned here either.
                if ((before & OwnState.Live) != 0 && !outOfUsing && action != Action.HandOff)
                {
                    MarkOwnedTemporary(consumer, reference, variable);
                }

                _state[variable] = OwnState.Moved;
                break;

            case Action.Take:
                if ((before & OwnState.Live) != 0)
                {
                    MarkOwnedTemporary(consumer, reference, variable);
                }

                _state[variable] = OwnState.Unassigned;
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
                _state[variable] = OwnState.Escaped;
                break;
        }
    }

    /// <summary>
    /// PAT009 applies only when a moved 'using' value outlives the using scope. Handing it to a wrapper that
    /// is itself a 'using' local (or using resource) in the same scope is fine: the wrapper is disposed first,
    /// and the second dispose does nothing.
    /// </summary>
    private static bool MoveStaysInUsingScope(IOperation? consumer, IOperation child)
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

    /// <summary>Remembers the expression that now carries the moved value, so an assignment of it becomes Live.</summary>
    private void MarkOwnedTemporary(IOperation? consumer, IOperation reference, int source)
    {
        if (consumer is IArgumentOperation { Parent: IInvocationOperation invocation }
            && OwnershipModel.GetOwnHelper(invocation.TargetMethod) != OwnHelper.None)
        {
            _ownedTemporaries[invocation] = source; // Own.Move(x) / Own.Take(ref x)
        }
        else
        {
            _ownedTemporaries[reference] = source; // var b = a;
        }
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
    {
        var variable = _context.ResolveAssignmentTarget(assignment.Target);
        if (variable < 0)
        {
            return;
        }

        var before = _state[variable];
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
                _events.Add(FlowEventKind.Overwrite, symbol, TargetLocation(assignment), before);
            }
        }

        var value = OperationHelpers.Unwrap(assignment.Value);
        var pool = 0;
        var owned = false;
        if (_context.ClassifyProducer(value) != ReturnOwnership.Borrowed)
        {
            owned = true;
            pool = value is IInvocationOperation producer ? _context.GetPoolKey(producer) : FlowState.UnknownPool;
        }
        else if (value is not null && _ownedTemporaries.TryGetValue(value, out var source))
        {
            owned = true;
            pool = source >= 0 ? _state.GetPool(source) : FlowState.UnknownPool;
        }

        _state[variable] = owned ? OwnState.Live : OwnState.Unassigned;
        _state.SetPool(variable, pool);
    }

    // ---------------------------------------------------------------------------------------------
    // Classification of consumers
    // ---------------------------------------------------------------------------------------------

    private static Action RootAction(RootRole role)
        => role switch
        {
            RootRole.Return => Action.Move,
            RootRole.Throw => Action.Escape,
            _ => Action.Use,
        };

    private Action Classify(IOperation consumer, IOperation child, RootRole role, out string? detail)
    {
        detail = null;
        switch (consumer)
        {
            case ISimpleAssignmentOperation assignment:
                if (assignment.Target == child)
                {
                    return Action.None; // a write, handled by OnAssignment
                }

                switch (Storage.Classify(assignment.Target, _context.Model, out var description))
                {
                    case StoreKind.Variable:
                        // 'var b = a;' aliases the owner: a move without Own.Move (PAT010).
                        return _context.ResolveAssignmentTarget(assignment.Target) >= 0 ? Action.ImplicitMove : Action.Escape;
                    case StoreKind.OwnsMember:
                        return Action.Move;
                    case StoreKind.Unowned:
                        detail = description;
                        return Action.StoreEscape;
                    default:
                        return Action.Escape;
                }

            case IInvocationOperation invocation when invocation.Instance == child:
                return _context.Model.GetMethodOwnership(invocation.TargetMethod, _context.Tracking).ReleasesReceiver
                    ? Action.Release
                    : Action.Use;

            case IArgumentOperation argument:
                return ClassifyArgument(argument, role, out detail);

            case IPropertyReferenceOperation property when property.Instance == child:
            case IFieldReferenceOperation field when field.Instance == child:
            case IEventReferenceOperation eventReference when eventReference.Instance == child:
            case IArrayElementReferenceOperation:
            case IAwaitOperation:
            case IUnaryOperation:
            case IInterpolationOperation:
            case IIsTypeOperation:
                return Action.Use;

            case IBinaryOperation binary:
                return binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals
                       && (OperationHelpers.IsNullConstant(binary.LeftOperand) || OperationHelpers.IsNullConstant(binary.RightOperand))
                    ? Action.None
                    : Action.Use;

            case IIsNullOperation:
                return Action.None;

            case IIsPatternOperation pattern:
                // 'x is FileStream fs' creates an alias Patina does not follow.
                return DeclaresSymbols(pattern.Pattern) ? Action.Escape : Action.None;

            case IFlowCaptureOperation capture:
                // A capture of exactly this variable is transparent: its uses are judged where it is read.
                return _context.IsMixedCapture(capture.Id) ? Action.Escape : Action.None;

            case IReturnOperation:
                return Action.Move; // yield return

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
                case OwnHelper.Move:
                case OwnHelper.Claim:
                    return Action.Move; // claiming a value you already own is a plain move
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
                return Action.OutWrite;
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
        switch (parameterOwnership.Kind)
        {
            case ParameterOwnershipKind.Owns:
                return Action.Move; // the [Owns] or manifest declaration already makes the transfer explicit

            case ParameterOwnershipKind.Releases:
            case ParameterOwnershipKind.ReleasesRental:
                return Action.Release;

            case ParameterOwnershipKind.OwnsUnless:
            case ParameterOwnershipKind.OwnsIf:
                var condition = GetConstantBooleanArgument(argument, parameterOwnership.ConditionParameter);
                if (condition is not { } value)
                {
                    return Action.Escape; // not a constant: never a false positive
                }

                var moves = parameterOwnership.Kind == ParameterOwnershipKind.OwnsUnless ? !value : value;
                return moves ? Action.Move : Action.Use;

            default:
                if (_context.Model.IsCollectionStore(parameter))
                {
                    detail = "a collection";
                    return Action.StoreEscape;
                }

                // Any other generic parameter (Task.FromResult, Interlocked.Exchange) stores the value somewhere
                // Patina can't follow.
                return parameter.OriginalDefinition.Type.TypeKind == TypeKind.TypeParameter ? Action.Escape : Action.Use;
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
        foreach (var operation in OperationHelpers.DescendantsAndSelf(pattern))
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
                    case IRecursivePatternOperation { DeclaredSymbol: null, DeconstructionSubpatterns.Length: 0, PropertySubpatterns.Length: 0 }:
                        nullWhenTrue = false; // 'x is {}' / 'x is T'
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

    private static Location TargetLocation(ISimpleAssignmentOperation assignment)
    {
        // Declarations ('var s = ...') are lowered to implicit assignments whose syntax is the declarator.
        return assignment.Target.Syntax is VariableDeclaratorSyntax declarator
            ? declarator.Identifier.GetLocation()
            : assignment.Target.Syntax.GetLocation();
    }
}
