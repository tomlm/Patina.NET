using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Patina;

internal enum OriginKind
{
    Unknown,
    This,
    Argument,
    Field,
    FieldAddress,
    Constant,
    New,
    Call,
}

/// <summary>
/// Where a value on the IL evaluation stack came from. <see cref="Index"/> is the parameter index (Argument), the
/// value (Constant), or 1 when a Call's receiver was <c>this</c>. <see cref="Negated"/> marks <c>!x</c> of a boolean.
/// </summary>
internal readonly record struct Origin(OriginKind Kind, int Index = 0, FieldReference? Field = null, MethodReference? Method = null, bool Negated = false, int Site = -1)
{
    public static readonly Origin Unknown = new(OriginKind.Unknown);
}

internal sealed record StoreEvent(FieldReference Field, Origin Instance, Origin Value, int Index);

internal sealed record CallEvent(MethodReference Method, Origin? Receiver, Origin[] Arguments, int Index);

internal sealed record BranchEvent(Origin Condition, bool OnTrue, int Index, int Target);

/// <summary>
/// A small abstract interpreter over one method's IL: it follows where each stack value came from (an argument,
/// a field of <c>this</c>, a constant, a <c>new</c>, a call) and records field stores, calls, returns, and
/// conditional branches. Branches are followed only far enough to keep the stack right at their targets
/// (<c>x?.M()</c>, <c>?? throw</c>); values are not merged across paths.
/// </summary>
internal sealed class MethodFlow
{
    private MethodFlow()
    {
    }

    public List<StoreEvent> Stores { get; } = new();

    public List<CallEvent> Calls { get; } = new();

    public List<Origin> Returns { get; } = new();

    public List<BranchEvent> Branches { get; } = new();

    /// <summary>Control-flow successors of each instruction (by index), with edges into exception handlers.</summary>
    private List<int>[] _successors = System.Array.Empty<List<int>>();

    /// <summary>The instructions inside a catch or filter: what runs only when something threw.</summary>
    private readonly HashSet<int> _onException = new();

    /// <summary>
    /// Whether the instruction runs only on an exception (inside a catch or a filter). A release there is cleanup after a
    /// failure, not what the method does: <c>try { return new Reader(s); } catch { s.Dispose(); throw; }</c> doesn't release.
    /// </summary>
    public bool OnException(int index) => _onException.Contains(index);

    /// <summary>Whether <paramref name="target"/> is reachable from the method entry without the edge <paramref name="from"/>→<paramref name="to"/>.</summary>
    public bool Reaches(int target, int from, int to)
    {
        var seen = new bool[_successors.Length];
        var pending = new Stack<int>();
        pending.Push(0);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current < 0 || current >= seen.Length || seen[current])
            {
                continue;
            }

            if (current == target)
            {
                return true;
            }

            seen[current] = true;
            foreach (var next in _successors[current])
            {
                if (!(current == from && next == to))
                {
                    pending.Push(next);
                }
            }
        }

        return false;
    }

    public static MethodFlow? Analyze(MethodDefinition method)
    {
        if (!method.HasBody)
        {
            return null;
        }

        var flow = new MethodFlow();
        var instructions = method.Body.Instructions;
        var indexOf = new Dictionary<Instruction, int>();
        for (var i = 0; i < instructions.Count; i++)
        {
            indexOf[instructions[i]] = i;
        }

        flow._successors = new List<int>[instructions.Count];
        for (var i = 0; i < instructions.Count; i++)
        {
            var successors = flow._successors[i] = new List<int>();
            var instruction = instructions[i];
            switch (instruction.OpCode.FlowControl)
            {
                case FlowControl.Branch:
                    successors.Add(indexOf[(Instruction)instruction.Operand]);
                    break;
                case FlowControl.Cond_Branch:
                    successors.Add(i + 1);
                    if (instruction.Operand is Instruction single)
                    {
                        successors.Add(indexOf[single]);
                    }
                    else if (instruction.Operand is Instruction[] many)
                    {
                        foreach (var target in many)
                        {
                            successors.Add(indexOf[target]);
                        }
                    }

                    break;
                case FlowControl.Return:
                case FlowControl.Throw:
                    break;
                default:
                    if (instruction.OpCode.Code is not (Code.Endfinally or Code.Endfilter))
                    {
                        successors.Add(i + 1);
                    }

                    break;
            }
        }

        foreach (var handler in method.Body.ExceptionHandlers)
        {
            if (handler.TryStart is { } tryStart && indexOf.TryGetValue(tryStart, out var from))
            {
                if (handler.HandlerStart is { } handlerStart && indexOf.TryGetValue(handlerStart, out var to))
                {
                    flow._successors[from].Add(to);
                }

                if (handler.FilterStart is { } filterStart && indexOf.TryGetValue(filterStart, out var filterTo))
                {
                    flow._successors[from].Add(filterTo);
                }
            }
        }

        foreach (var handler in method.Body.ExceptionHandlers)
        {
            if (handler.HandlerType is not (ExceptionHandlerType.Catch or ExceptionHandlerType.Filter))
            {
                continue;
            }

            var first = handler.FilterStart ?? handler.HandlerStart;
            if (first is not null && indexOf.TryGetValue(first, out var begin))
            {
                var end = handler.HandlerEnd is { } after && indexOf.TryGetValue(after, out var stop) ? stop : instructions.Count;
                for (var i = begin; i < end; i++)
                {
                    flow._onException.Add(i);
                }
            }
        }

        var saved = new Dictionary<int, List<Origin>>();
        foreach (var handler in method.Body.ExceptionHandlers)
        {
            if (handler.HandlerStart is { } start && indexOf.TryGetValue(start, out var at))
            {
                saved[at] = handler.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter
                    ? new List<Origin> { Origin.Unknown }
                    : new List<Origin>();
            }

            if (handler.FilterStart is { } filter && indexOf.TryGetValue(filter, out var filterAt))
            {
                saved[filterAt] = new List<Origin> { Origin.Unknown };
            }
        }

        var stack = new List<Origin>();
        var locals = new Dictionary<int, Origin>();
        var reachable = true;
        for (var i = 0; i < instructions.Count; i++)
        {
            if (!reachable)
            {
                stack = saved.TryGetValue(i, out var restored) ? new List<Origin>(restored) : new List<Origin>();
                reachable = true;
            }

            var instruction = instructions[i];
            reachable = flow.Step(method, instruction, i, stack, locals, saved, indexOf);
        }

        return flow;
    }

    private bool Step(
        MethodDefinition method,
        Instruction instruction,
        int index,
        List<Origin> stack,
        Dictionary<int, Origin> locals,
        Dictionary<int, List<Origin>> saved,
        Dictionary<Instruction, int> indexOf)
    {
        Origin Pop()
        {
            if (stack.Count == 0)
            {
                return Origin.Unknown;
            }

            var top = stack[stack.Count - 1];
            stack.RemoveAt(stack.Count - 1);
            return top;
        }

        void Push(Origin origin) => stack.Add(origin);

        void Save(Instruction target)
        {
            if (indexOf.TryGetValue(target, out var at) && !saved.ContainsKey(at))
            {
                saved[at] = new List<Origin>(stack);
            }
        }

        Origin Argument(int slot)
        {
            if (method.HasThis)
            {
                return slot == 0 ? new Origin(OriginKind.This) : new Origin(OriginKind.Argument, slot - 1);
            }

            return new Origin(OriginKind.Argument, slot);
        }

        var code = instruction.OpCode.Code;
        switch (code)
        {
            case Code.Nop:
            case Code.Volatile:
            case Code.Constrained:
            case Code.Readonly:
            case Code.Tail:
            case Code.Unaligned:
                return true;

            case Code.Ldarg_0: Push(Argument(0)); return true;
            case Code.Ldarg_1: Push(Argument(1)); return true;
            case Code.Ldarg_2: Push(Argument(2)); return true;
            case Code.Ldarg_3: Push(Argument(3)); return true;
            case Code.Ldarg_S:
            case Code.Ldarg:
                var parameter = (ParameterDefinition)instruction.Operand;
                Push(method.HasThis ? (parameter.Index < 0 ? new Origin(OriginKind.This) : new Origin(OriginKind.Argument, parameter.Index)) : new Origin(OriginKind.Argument, parameter.Index));
                return true;

            case Code.Ldloc_0: Push(Local(locals, 0)); return true;
            case Code.Ldloc_1: Push(Local(locals, 1)); return true;
            case Code.Ldloc_2: Push(Local(locals, 2)); return true;
            case Code.Ldloc_3: Push(Local(locals, 3)); return true;
            case Code.Ldloc_S:
            case Code.Ldloc:
                Push(Local(locals, ((VariableDefinition)instruction.Operand).Index));
                return true;

            case Code.Stloc_0: locals[0] = Pop(); return true;
            case Code.Stloc_1: locals[1] = Pop(); return true;
            case Code.Stloc_2: locals[2] = Pop(); return true;
            case Code.Stloc_3: locals[3] = Pop(); return true;
            case Code.Stloc_S:
            case Code.Stloc:
                locals[((VariableDefinition)instruction.Operand).Index] = Pop();
                return true;

            case Code.Ldloca_S:
            case Code.Ldloca:
                locals[((VariableDefinition)instruction.Operand).Index] = Origin.Unknown; // may be written through the address
                Push(Origin.Unknown);
                return true;

            case Code.Ldfld:
            {
                var instance = Pop();
                Push(instance.Kind == OriginKind.This ? new Origin(OriginKind.Field, Field: (FieldReference)instruction.Operand) : Origin.Unknown);
                return true;
            }

            case Code.Ldflda:
            {
                var instance = Pop();
                Push(instance.Kind == OriginKind.This ? new Origin(OriginKind.FieldAddress, Field: (FieldReference)instruction.Operand) : Origin.Unknown);
                return true;
            }

            case Code.Stfld:
            {
                var value = Pop();
                var instance = Pop();
                Stores.Add(new StoreEvent((FieldReference)instruction.Operand, instance, value, index));
                return true;
            }

            case Code.Ldc_I4_M1: Push(new Origin(OriginKind.Constant, -1)); return true;
            case Code.Ldc_I4_0: Push(new Origin(OriginKind.Constant, 0)); return true;
            case Code.Ldc_I4_1: Push(new Origin(OriginKind.Constant, 1)); return true;
            case Code.Ldc_I4_2: Push(new Origin(OriginKind.Constant, 2)); return true;
            case Code.Ldc_I4_3: Push(new Origin(OriginKind.Constant, 3)); return true;
            case Code.Ldc_I4_4: Push(new Origin(OriginKind.Constant, 4)); return true;
            case Code.Ldc_I4_5: Push(new Origin(OriginKind.Constant, 5)); return true;
            case Code.Ldc_I4_6: Push(new Origin(OriginKind.Constant, 6)); return true;
            case Code.Ldc_I4_7: Push(new Origin(OriginKind.Constant, 7)); return true;
            case Code.Ldc_I4_8: Push(new Origin(OriginKind.Constant, 8)); return true;
            case Code.Ldc_I4_S: Push(new Origin(OriginKind.Constant, (sbyte)instruction.Operand)); return true;
            case Code.Ldc_I4: Push(new Origin(OriginKind.Constant, (int)instruction.Operand)); return true;
            case Code.Ldnull: Push(new Origin(OriginKind.Constant, 0)); return true;

            case Code.Dup:
            {
                var top = Pop();
                Push(top);
                Push(top);
                return true;
            }

            case Code.Pop:
                Pop();
                return true;

            case Code.Castclass:
            case Code.Isinst:
            case Code.Box:
            case Code.Conv_I:
            case Code.Conv_I1:
            case Code.Conv_I2:
            case Code.Conv_I4:
            case Code.Conv_I8:
            case Code.Conv_U:
            case Code.Conv_U1:
            case Code.Conv_U2:
            case Code.Conv_U4:
            case Code.Conv_U8:
                return true; // the value keeps its origin

            case Code.Newobj:
            {
                var constructor = (MethodReference)instruction.Operand;
                var arguments = PopArguments(constructor.Parameters.Count, Pop);
                Calls.Add(new CallEvent(constructor, null, arguments, index));
                Push(new Origin(OriginKind.New, Method: constructor));
                return true;
            }

            case Code.Call:
            case Code.Callvirt:
            {
                var callee = (MethodReference)instruction.Operand;
                var arguments = PopArguments(callee.Parameters.Count, Pop);
                Origin? receiver = callee.HasThis ? Pop() : null;
                Calls.Add(new CallEvent(callee, receiver, arguments, index));
                if (callee.ReturnType.MetadataType != MetadataType.Void)
                {
                    // Interlocked.Exchange(ref _field, null) returns what the field held.
                    if (callee.Name is "Exchange" or "CompareExchange" && callee.DeclaringType.FullName == "System.Threading.Interlocked"
                        && arguments.Length > 0 && arguments[0].Kind == OriginKind.FieldAddress)
                    {
                        Push(new Origin(OriginKind.Field, Field: arguments[0].Field));
                    }
                    else
                    {
                        Push(new Origin(OriginKind.Call, receiver is { Kind: OriginKind.This } ? 1 : 0, Method: callee, Site: index));
                    }
                }

                return true;
            }

            case Code.Calli:
            {
                var site = (CallSite)instruction.Operand;
                PopArguments(site.Parameters.Count + 1, Pop);
                if (site.HasThis)
                {
                    Pop();
                }

                if (site.ReturnType.MetadataType != MetadataType.Void)
                {
                    Push(Origin.Unknown);
                }

                return true;
            }

            case Code.Ret:
                if (method.ReturnType.MetadataType != MetadataType.Void)
                {
                    Returns.Add(Pop());
                }

                return false;

            case Code.Throw:
                Pop();
                return false;

            case Code.Rethrow:
                return false;

            case Code.Endfinally:
                return false;

            case Code.Endfilter:
                Pop();
                return false;

            case Code.Br:
            case Code.Br_S:
                Save((Instruction)instruction.Operand);
                return false;

            case Code.Leave:
            case Code.Leave_S:
                stack.Clear();
                Save((Instruction)instruction.Operand);
                return false;

            case Code.Brtrue:
            case Code.Brtrue_S:
            case Code.Brfalse:
            case Code.Brfalse_S:
            {
                var condition = Pop();
                var target = (Instruction)instruction.Operand;
                Branches.Add(new BranchEvent(condition, code is Code.Brtrue or Code.Brtrue_S, index, indexOf.TryGetValue(target, out var to) ? to : -1));
                Save(target);
                return true;
            }

            case Code.Ceq:
            {
                // x == false (how C# compiles !x into a value): the same origin, negated.
                var right = Pop();
                var left = Pop();
                if (right is { Kind: OriginKind.Constant, Index: 0 } && left.Kind is OriginKind.Field or OriginKind.Argument or OriginKind.Call)
                {
                    Push(left with { Negated = !left.Negated });
                }
                else
                {
                    Push(Origin.Unknown);
                }

                return true;
            }

            case Code.Switch:
                Pop();
                foreach (var target in (Instruction[])instruction.Operand)
                {
                    Save(target);
                }

                return true;
        }

        // Everything else: pop and push unknowns by the opcode's stack behavior.
        for (var count = PopCount(instruction.OpCode.StackBehaviourPop); count > 0; count--)
        {
            Pop();
        }

        for (var count = PushCount(instruction.OpCode.StackBehaviourPush); count > 0; count--)
        {
            Push(Origin.Unknown);
        }

        if (instruction.OpCode.FlowControl == FlowControl.Cond_Branch && instruction.Operand is Instruction conditional)
        {
            Save(conditional);
        }

        return true;
    }

    private static Origin Local(Dictionary<int, Origin> locals, int index)
        => locals.TryGetValue(index, out var value) ? value : Origin.Unknown;

    private static Origin[] PopArguments(int count, System.Func<Origin> pop)
    {
        var arguments = new Origin[count];
        for (var i = count - 1; i >= 0; i--)
        {
            arguments[i] = pop();
        }

        return arguments;
    }

    private static int PopCount(StackBehaviour behaviour)
        => behaviour switch
        {
            StackBehaviour.Pop0 => 0,
            StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
            StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8
                or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
            StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8
                or StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref => 3,
            _ => 0,
        };

    private static int PushCount(StackBehaviour behaviour)
        => behaviour switch
        {
            StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8 or StackBehaviour.Pushr4
                or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
            StackBehaviour.Push1_push1 => 2,
            _ => 0,
        };
}
