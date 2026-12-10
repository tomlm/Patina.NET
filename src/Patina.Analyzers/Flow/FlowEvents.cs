using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace Patina.Analyzers.Flow;

/// <summary>What happened to a tracked variable at one location.</summary>
internal enum FlowEventKind : byte
{
    /// <summary>The variable was read (borrowed, moved, or stored).</summary>
    Use,

    /// <summary>The variable was released (disposed, returned, freed).</summary>
    Release,

    /// <summary>The variable was overwritten.</summary>
    Overwrite,

    /// <summary>The variable reached function exit.</summary>
    Exit,
}

/// <summary>
/// The shared analysis result for one method body: every observation the transfer function made, with the
/// incoming states joined across all paths and finally-region contexts that reach the same location. Rules
/// are thin reporters over these events, so a location is judged once, on its aggregate state.
/// </summary>
internal sealed class FlowEvents
{
    private readonly Dictionary<Key, OwnState> _events = new();
    private readonly List<Key> _order = new();

    public void Add(FlowEventKind kind, ISymbol variable, Location location, OwnState state)
    {
        var key = new Key(kind, variable, location);
        if (_events.TryGetValue(key, out var existing))
        {
            _events[key] = existing | state;
        }
        else
        {
            _events.Add(key, state);
            _order.Add(key);
        }
    }

    public IEnumerable<FlowEvent> All
    {
        get
        {
            foreach (var key in _order)
            {
                yield return new FlowEvent(key.Kind, key.Variable, key.Location, _events[key]);
            }
        }
    }

    private readonly struct Key : System.IEquatable<Key>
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
    public FlowEvent(FlowEventKind kind, ISymbol variable, Location location, OwnState state)
    {
        Kind = kind;
        Variable = variable;
        Location = location;
        State = state;
    }

    public FlowEventKind Kind { get; }

    public ISymbol Variable { get; }

    public Location Location { get; }

    public OwnState State { get; }
}
