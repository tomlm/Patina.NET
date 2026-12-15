using System;

namespace Patina.Runtime;

/// <summary>An arena object was used after its arena was reset or disposed (the debug-build generation check).</summary>
public sealed class StaleArenaObjectException : InvalidOperationException
{
    /// <summary>
    /// Creates the exception for an object of <paramref name="typeName"/> allocated in generation
    /// <paramref name="allocatedIn"/>, whose arena is now at <paramref name="current"/> (null when unknown).
    /// </summary>
    public StaleArenaObjectException(string typeName, int allocatedIn, int? current)
        : base($"This {typeName} came from an arena that has been reset or disposed since"
            + (current is { } now ? $": it was allocated in generation {allocatedIn}, and the arena is at generation {now}. " : " (its memory has been overwritten). ")
            + "An arena object can't be used after its arena drops or is reset; copy what must live longer to the heap (a plain 'new').")
    {
        TypeName = typeName;
    }

    /// <summary>The class of the stale object.</summary>
    public string TypeName { get; }
}
