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
        Take,
        Escape,
        OutWrite,
    }

    private readonly FunctionContext _context;
    private readonly HashSet<IOperation> _ownedTemporaries = new();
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
    public void ApplyExit(FlowState state, FlowEvents events)
    {
        for (var i = 0; i < _context.VariableCount; i++)
        {
            var variable = _context.GetVariable(i);
            events.Add(FlowEventKind.Exit, variable, DeclarationLocation(variable), state[i]);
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
            // Analyzed as its own graph. Captured locals are excluded from tracking up front.
            return;
        }

        foreach (var child in operation.ChildOperations)
        {
            Visit(child, role);
        }

        switch (operation)
        {
            case ILocalReferenceOperation or IParameterReferenceOperation or IFlowCaptureReferenceOperation:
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
        var action = consumer is null ? RootAction(role) : Classify(consumer, child);
        if (action == Action.None)
        {
            return;
        }

        var before = _state[variable];

        // Compiler-generated disposal (using, await using) is never reported: a 'using' local that was
        // moved or released explicitly is handled by the dedicated rules, not as a double release.
        var report = _events is not null && !(reference.IsImplicit && (consumer?.IsImplicit ?? true));
        var symbol = _context.GetVariable(variable);

        switch (action)
        {
            case Action.Use:
                if (report)
                {
                    _events!.Add(FlowEventKind.Use, symbol, reference.Syntax.GetLocation(), before);
                }

                break;

            case Action.Release:
                if (report)
                {
                    _events!.Add(FlowEventKind.Release, symbol, reference.Syntax.GetLocation(), before);
                }

                _state[variable] = OwnState.Released;
                break;

            case Action.Move:
                if (report)
                {
                    _events!.Add(FlowEventKind.Use, symbol, reference.Syntax.GetLocation(), before);
                }

                if ((before & OwnState.Live) != 0 && consumer is not null)
                {
                    MarkOwnedTemporary(consumer);
                }

                _state[variable] = OwnState.Moved;
                break;

            case Action.Take:
                if ((before & OwnState.Live) != 0 && consumer is not null)
                {
                    MarkOwnedTemporary(consumer);
                }

                _state[variable] = OwnState.Unassigned;
                break;

            case Action.Escape:
                if (report)
                {
                    _events!.Add(FlowEventKind.Use, symbol, reference.Syntax.GetLocation(), before);
                }

                _state[variable] = OwnState.Escaped;
                break;

            case Action.OutWrite:
                _state[variable] = OwnState.Escaped;
                break;
        }
    }

    private void MarkOwnedTemporary(IOperation consumer)
    {
        // The consumer is the IArgumentOperation of Own.Move/Own.Take; the owned value is the invocation.
        _ownedTemporaries.Add(consumer is IArgumentOperation { Parent: { } invocation } ? invocation : consumer);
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
            _events.Add(FlowEventKind.Overwrite, _context.GetVariable(variable), TargetLocation(assignment), before);
        }

        var value = OperationHelpers.Unwrap(assignment.Value);
        var owned = _context.ClassifyProducer(value) != ReturnOwnership.Borrowed
                    || (value is not null && _ownedTemporaries.Contains(value));
        _state[variable] = owned ? OwnState.Live : OwnState.Unassigned;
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

    private Action Classify(IOperation consumer, IOperation child)
    {
        switch (consumer)
        {
            case ISimpleAssignmentOperation assignment:
                if (assignment.Target == child)
                {
                    return Action.None; // a write, handled by OnAssignment
                }

                // Stored: into an [Owns] member it moves; anywhere else (another local, a field, an element) it escapes.
                return OperationHelpers.Unwrap(assignment.Target) switch
                {
                    IFieldReferenceOperation field when OwnershipModel.IsOwnsMember(field.Field) => Action.Move,
                    IPropertyReferenceOperation property when OwnershipModel.IsOwnsMember(property.Property) => Action.Move,
                    _ => Action.Escape,
                };

            case IInvocationOperation invocation when invocation.Instance == child:
                return _context.Model.GetMethodOwnership(invocation.TargetMethod, _context.TrackAllDisposables).ReleasesReceiver
                    ? Action.Release
                    : Action.Use;

            case IArgumentOperation argument:
                return ClassifyArgument(argument);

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

    private Action ClassifyArgument(IArgumentOperation argument)
    {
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
                    return Action.Move;
                case OwnHelper.Take:
                    return Action.Take;
                case OwnHelper.Escape:
                case OwnHelper.Forget:
                    return Action.Escape;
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

        var ownership = _context.Model.GetMethodOwnership(method, _context.TrackAllDisposables);
        if (ownership.TransferredIf.HasValue && ownership.GetParameter(parameter.Ordinal).Kind == ParameterOwnershipKind.Owns)
        {
            // Ownership depends on the call's result; stay silent rather than guess.
            return Action.Escape;
        }

        var parameterOwnership = ownership.GetParameter(parameter.Ordinal);
        switch (parameterOwnership.Kind)
        {
            case ParameterOwnershipKind.Owns:
                return Action.Move;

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
                // A generic parameter (List<T>.Add, Task.FromResult) stores the value: Patina can't follow it.
                return parameter.OriginalDefinition.Type.TypeKind == TypeKind.TypeParameter ? Action.Escape : Action.Use;
        }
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
