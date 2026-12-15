using System;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace Patina.Analyzers.Flow;

/// <summary>What happened to a tracked variable at one location.</summary>
internal enum FlowEventKind : byte
{
    /// <summary>The variable was read (borrowed or passed somewhere Patina stops following).</summary>
    Use,

    /// <summary>The variable was released (disposed, returned, freed).</summary>
    Release,

    /// <summary>The variable was explicitly given away: <c>Own.Give</c>, <c>return</c>, an <c>[Owns]</c> member.</summary>
    Give,

    /// <summary>The variable was given away by aliasing it (<c>var b = a;</c>) without <c>Own.Give</c>.</summary>
    ImplicitGive,

    /// <summary>The variable was given away out of a <c>using</c> scope that will still dispose it.</summary>
    GiveOutOfUsing,

    /// <summary>The variable's value was stored somewhere that does not own it (field, collection, box).</summary>
    StoreEscape,

    /// <summary>The variable was overwritten.</summary>
    Overwrite,

    /// <summary>The variable reached function exit.</summary>
    Exit,

    /// <summary>A lambda-captured variable reached function exit; the location is the capture.</summary>
    CapturedExit,

    /// <summary>An <c>[Owns]</c> member reached the end of a Dispose method (or was overwritten in it).</summary>
    MemberExit,

    /// <summary>A rental is returned to a different pool than it came from; the detail is "rented|returned".</summary>
    PoolMismatch,

    /// <summary>A value marked with <c>Own.Forget</c> is released.</summary>
    ForgottenRelease,

    /// <summary>
    /// A value stored in an owner of this object (an <c>[Owns]</c> member or collection) is released or handed to
    /// another owner; the detail is "owner|what happened".
    /// </summary>
    LentGivenAway,

    /// <summary>A view (span, memory, pointer) is used; the detail names its owner.</summary>
    ViewUse,

    /// <summary>An owner is released while a view into it has escaped; the variable is the owner, the detail the view.</summary>
    ViewOutlivesOwner,

    /// <summary>
    /// An allocator is released while a value allocated from it is still live, or after one escaped (reported where
    /// it escaped); the variable is the allocator, the detail describes the allocation.
    /// </summary>
    AllocationOutlivesAllocator,
}

[Flags]
internal enum FlowEventFlags : byte
{
    None = 0,

    /// <summary>The give repeats in a loop that never reassigns the variable.</summary>
    InLoop = 1,
}

/// <summary>
/// The shared analysis result for one method body: every observation the transfer function made, with the
/// incoming states joined across all paths and finally-region contexts that reach the same location. Rules
/// are thin reporters over these events, so a location is judged once, on its aggregate state.
/// </summary>
internal sealed class FlowEvents
{
    private readonly Dictionary<Key, Entry> _events = new();
    private readonly List<Key> _order = new();

    public void Add(FlowEventKind kind, ISymbol variable, Location location, OwnState state, string? detail = null, FlowEventFlags flags = FlowEventFlags.None)
    {
        var key = new Key(kind, variable, location);
        if (_events.TryGetValue(key, out var existing))
        {
            existing.State |= state;
            existing.Flags |= flags;
        }
        else
        {
            _events.Add(key, new Entry { State = state, Detail = detail, Flags = flags });
            _order.Add(key);
        }
    }

    public IEnumerable<FlowEvent> All
    {
        get
        {
            foreach (var key in _order)
            {
                var entry = _events[key];
                yield return new FlowEvent(key.Kind, key.Variable, key.Location, entry.State, entry.Detail, entry.Flags);
            }
        }
    }

    private sealed class Entry
    {
        public OwnState State { get; set; }

        public string? Detail { get; set; }

        public FlowEventFlags Flags { get; set; }
    }

    private readonly struct Key : IEquatable<Key>
    {
        public Key(FlowEventKind kind, ISymbol variable, Location location)
        {
            Kind = kind;
            Variable = variable;
            Location = location;
        }

        public FlowEventKind Kind { get; }

        public ISymbol Variable { get; }

        public Location Location { get; }

        public bool Equals(Key other)
            => Kind == other.Kind
               && SymbolEqualityComparer.Default.Equals(Variable, other.Variable)
               && Location.Equals(other.Location);

        public override bool Equals(object? obj) => obj is Key other && Equals(other);

        public override int GetHashCode()
            => ((int)Kind * 397) ^ SymbolEqualityComparer.Default.GetHashCode(Variable) ^ Location.GetHashCode();
    }
}

/// <summary>One aggregated observation: the variable's joined state just before <see cref="Kind"/> happened at <see cref="Location"/>.</summary>
internal readonly struct FlowEvent
{
    public FlowEvent(FlowEventKind kind, ISymbol variable, Location location, OwnState state, string? detail, FlowEventFlags flags)
    {
        Kind = kind;
        Variable = variable;
        Location = location;
        State = state;
        Detail = detail;
        Flags = flags;
    }

    public FlowEventKind Kind { get; }

    public ISymbol Variable { get; }

    public Location Location { get; }

    public OwnState State { get; }

    /// <summary>For <see cref="FlowEventKind.StoreEscape"/> and <see cref="FlowEventKind.CapturedExit"/>: where the value went.</summary>
    public string? Detail { get; }

    public FlowEventFlags Flags { get; }
}
