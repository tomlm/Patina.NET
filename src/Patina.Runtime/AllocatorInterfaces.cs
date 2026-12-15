using System;
using Patina;
using Patina.Runtime.CompilerServices;

namespace Patina.Runtime;

/// <summary>
/// An arena: memory for values and objects that die together, freed all at once by <see cref="Reset"/> or when the
/// arena drops. Objects from it are shared freely inside it and can't leave it (Patina's region rules, PAT032 and PAT035).
/// Patina.Runtime's <see cref="Arena"/> (managed) and Patina.Runtime.Native's <c>NativeArena</c> implement it.
/// </summary>
/// <remarks>
/// <para>
/// Keen# code takes an arena as a generic struct parameter, <c>M&lt;TArena&gt;(ref TArena arena) where TArena : struct,
/// IArena</c>, and allocates from it with <c>new(arena) C(...)</c>. CoreCLR and NativeAOT specialize the method for each
/// arena type, so the same <c>.ks</c> code runs on either backing with no interface dispatch and no boxing.
/// </para>
/// <para>
/// A <c>.ks</c> class allocated from a managed arena is an object the arena recycles (<see cref="NewObject{T}"/>); one
/// allocated from a native arena is an unmanaged struct in native memory (<see cref="New{T}"/>). A class has one
/// representation per compilation, so each backing implements the member it serves: <c>NativeArena</c> doesn't hand
/// out managed objects, and <see cref="Arena"/>'s values are <c>ref</c>s into chunks the GC may move.
/// </para>
/// </remarks>
public interface IArena
{
    /// <summary>Allocates one <typeparamref name="T"/>, zeroed, and returns a reference to it. Freed with the arena.</summary>
    ref T New<T>()
        where T : unmanaged;

    /// <summary>Allocates <paramref name="count"/> zeroed elements of <typeparamref name="T"/>. Freed with the arena.</summary>
    Span<T> NewArray<T>(int count)
        where T : unmanaged;

    /// <summary>
    /// Hands out an object of the class <typeparamref name="T"/> that the arena holds: reused (as its last user left it)
    /// or newly created. The caller sets every field before using it. It is released with everything else the arena
    /// holds, never on its own: it lives in the arena's region (Patina's <c>[return: RegionOf]</c>, PAT032).
    /// </summary>
    [return: RegionOf]
    T NewObject<[MoveSafe] T>()
        where T : class, IRecyclable<T>;

    /// <summary>
    /// Frees everything the arena handed out, keeping its memory for reuse. Nothing allocated before may be used
    /// afterwards: Patina reports a span (PAT002/PAT003) or an arena object (PAT035) used after it.
    /// </summary>
    [InvalidatesBorrows]
    void Reset();

    /// <summary>
    /// The arena's current generation, which moves on at every <see cref="Reset"/> and at disposal: the debug-build
    /// check on arena objects (<see cref="ArenaGeneration"/>) records it in each object.
    /// </summary>
    ArenaGeneration Generation { get; }
}

/// <summary>
/// A pool of objects of one class, each individually owned and returned when its owner drops it:
/// <see cref="RecyclePool{T}"/>. Keen#'s <c>new(pool) C(args)</c> takes an object from it and runs the constructor on it.
/// </summary>
/// <typeparam name="T">The class: a <c>.ks</c> class the compiler made poolable (<see cref="IRecyclable{TSelf}"/>).</typeparam>
public interface IRecyclePool<[MoveSafe] T>
    where T : class, IRecyclable<T>
{
    /// <summary>
    /// Hands out an object: a returned one, as its last user left it, or a new one. The caller owns it and sets every
    /// field before using it; dropping it returns it here (<see cref="RecyclePool{T}.ReturnToPool"/>).
    /// </summary>
    T NewObject();
}

