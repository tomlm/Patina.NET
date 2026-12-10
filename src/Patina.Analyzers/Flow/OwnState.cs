using System;

namespace Patina.Analyzers.Flow;

/// <summary>
/// Per-variable ownership state. States combine as flags at control-flow joins, so a value can be
/// "maybe moved" (<c>Live | Moved</c>) or "maybe released" (<c>Live | Released</c>).
/// </summary>
[Flags]
internal enum OwnState : byte
{
    None = 0,

    /// <summary>Declared, no tracked value yet (or holding null or a borrow).</summary>
    Unassigned = 1,

    /// <summary>Owns a tracked value.</summary>
    Live = 2,

    /// <summary>Ownership left this variable.</summary>
    Moved = 4,

    /// <summary>Disposed, returned to its pool, or freed.</summary>
    Released = 8,

    /// <summary>Stored somewhere Patina cannot follow; nothing is reported and ownership is assumed transferred.</summary>
    Escaped = 16,

    /// <summary>Deliberately leaked with <c>Own.Forget</c>: still usable, never released.</summary>
    Forgotten = 32,

    /// <summary>The states that make any further use an error.</summary>
    Dead = Moved | Released,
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

    public FlowState(int count)
    {
        _values = new OwnState[count];
        _pools = new int[count];
    }

    private FlowState(OwnState[] values, int[] pools)
    {
        _values = values;
        _pools = pools;
    }

    /// <summary>The pool key of the rental the variable holds (see <see cref="FunctionContext.GetPoolKey"/>).</summary>
    public int GetPool(int variable) => _pools[variable];

    public void SetPool(int variable, int pool) => _pools[variable] = pool;

    public int Count => _values.Length;

    public OwnState this[int variable]
    {
        get => _values[variable];
        set => _values[variable] = value;
    }

    public FlowState Clone() => new((OwnState[])_values.Clone(), (int[])_pools.Clone());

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
        }

        return changed;
    }

    private static int JoinPool(int left, int right)
        => left == right || right == 0 ? left : left == 0 ? right : UnknownPool;
}
