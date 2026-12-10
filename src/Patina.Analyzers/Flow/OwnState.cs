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

    /// <summary>The states that make any further use an error.</summary>
    Dead = Moved | Released,
}

/// <summary>The dataflow domain: one <see cref="OwnState"/> per tracked variable of a function.</summary>
internal sealed class FlowState
{
    private readonly OwnState[] _values;

    public FlowState(int count)
    {
        _values = new OwnState[count];
    }

    private FlowState(OwnState[] values)
    {
        _values = values;
    }

    public int Count => _values.Length;

    public OwnState this[int variable]
    {
        get => _values[variable];
        set => _values[variable] = value;
    }

    public FlowState Clone() => new((OwnState[])_values.Clone());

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
        }

        return changed;
    }
}
