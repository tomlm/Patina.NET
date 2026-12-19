using System;

namespace Patina.Analyzers.Flow;

/// <summary>
/// Per-variable ownership state. States combine as flags at control-flow joins, so a value can be
/// "maybe given away" (<c>Live | Given</c>) or "maybe released" (<c>Live | Released</c>).
/// </summary>
[Flags]
internal enum OwnState : ushort
{
    None = 0,

    /// <summary>Declared, no tracked value yet (or holding null or a borrow).</summary>
    Unassigned = 1,

    /// <summary>Owns a tracked value.</summary>
    Live = 2,

    /// <summary>Ownership left this variable.</summary>
    Given = 4,

    /// <summary>Disposed, returned to its pool, or freed.</summary>
    Released = 8,

    /// <summary>Stored somewhere Patina cannot follow; nothing is reported and ownership is assumed transferred.</summary>
    Escaped = 16,

    /// <summary>Deliberately leaked with <c>Own.Forget</c>: still usable, never released.</summary>
    Forgotten = 32,

    /// <summary>On an owner: a view into it (<c>owner.Memory</c>, <c>buf.AsMemory()</c>) was returned, stored, or handed off.</summary>
    ViewEscaped = 64,

    /// <summary>
    /// Stored in an <c>[Owns]</c> member or collection of this object, which owns it now: the variable is a
    /// borrow, usable but not to be released or handed to another owner.
    /// </summary>
    Lent = 128,

    /// <summary>
    /// On a view: its owner was reset by an <c>[InvalidatesBorrows]</c> method (an arena's <c>Reset()</c>). The owner
    /// lives on, but the memory the view points into does not.
    /// </summary>
    Invalidated = 256,

    /// <summary>
    /// On an allocator: a value allocated from it (<c>[return: AllocatedFrom]</c>) was returned, stored, or handed to
    /// another owner, so it may outlive the allocator (PAT025 when the allocator is then released).
    /// </summary>
    AllocationEscaped = 512,

    /// <summary>
    /// Given away with <c>Own.Give(x)</c>: ownership left and the variable was reset to its default. Any
    /// use is an error, as after an implicit give (<see cref="Given"/>), except a drop of what is left: <c>x?.Dispose()</c>, or
    /// <c>x.Dispose()</c> on a struct, does nothing at run time, so it is not reported and discharges any path where
    /// the variable is still Live.
    /// </summary>
    Vacated = 1024,

    /// <summary>The states that make any further use an error.</summary>
    Dead = Given | Released | Vacated,
}

/// <summary>
/// The dataflow domain: one <see cref="OwnState"/> per tracked variable of a function, plus the pool each
/// rental came from. Pool keys form a flat lattice: 0 (none) below every key, <see cref="UnknownPool"/> on top.
/// </summary>
internal sealed class FlowState
{
    /// <summary>The pool is unknown, or differs between paths: never reported.</summary>
    public const int UnknownPool = -1;

    private readonly OwnState[] _values;
    private readonly int[] _pools;
    private readonly int[] _links;
    private readonly int[] _hooks;

    public FlowState(int count)
    {
        _values = new OwnState[count];
        _pools = new int[count];
        _links = new int[count];
        _hooks = new int[count];
    }

    private FlowState(OwnState[] values, int[] pools, int[] links, int[] hooks)
    {
        _values = values;
        _pools = pools;
        _links = links;
        _hooks = hooks;
    }

    /// <summary>
    /// For a view variable (a span or memory into an owned buffer): the owner's index plus one; 0 when it views
    /// nothing tracked, <see cref="UnknownPool"/> when paths disagree. Same flat lattice as pool keys. For an owned
    /// variable holding a value allocated from another (<c>[return: AllocatedFrom]</c>): the allocator's index plus one.
    /// </summary>
    public int GetLink(int variable) => _links[variable];

    public void SetLink(int variable, int link) => _links[variable] = link;

    /// <summary>
    /// For an owner whose <see cref="OwnState.ViewEscaped"/> comes only from lambdas stored in one restorable slot (a
    /// hook put back in a <c>finally</c>): that slot's key; 0 when none, <see cref="UnknownPool"/> when the escape can't be
    /// undone (run later, returned, another slot) or paths disagree. Same flat lattice as pool keys. Overwriting the slot
    /// ends the escape.
    /// </summary>
    public int GetHook(int variable) => _hooks[variable];

    public void SetHook(int variable, int hook) => _hooks[variable] = hook;

    /// <summary>The pool key of the rental the variable holds (see <see cref="FunctionContext.GetPoolKey"/>).</summary>
    public int GetPool(int variable) => _pools[variable];

    public void SetPool(int variable, int pool) => _pools[variable] = pool;

    public int Count => _values.Length;

    public OwnState this[int variable]
    {
        get => _values[variable];
        set => _values[variable] = value;
    }

    public FlowState Clone() => new((OwnState[])_values.Clone(), (int[])_pools.Clone(), (int[])_links.Clone(), (int[])_hooks.Clone());

    /// <summary>Joins <paramref name="other"/> into this state (bitwise OR per variable). Returns whether anything changed.</summary>
    public bool JoinFrom(FlowState other)
    {
        var changed = false;
        for (var i = 0; i < _values.Length; i++)
        {
            var joined = _values[i] | other._values[i];
            if (joined != _values[i])
            {
                _values[i] = joined;
                changed = true;
            }

            var pool = JoinPool(_pools[i], other._pools[i]);
            if (pool != _pools[i])
            {
                _pools[i] = pool;
                changed = true;
            }

            var link = JoinPool(_links[i], other._links[i]);
            if (link != _links[i])
            {
                _links[i] = link;
                changed = true;
            }

            var hook = JoinPool(_hooks[i], other._hooks[i]);
            if (hook != _hooks[i])
            {
                _hooks[i] = hook;
                changed = true;
            }
        }

        return changed;
    }

    private static int JoinPool(int left, int right)
        => left == right || right == 0 ? left : left == 0 ? right : UnknownPool;
}
