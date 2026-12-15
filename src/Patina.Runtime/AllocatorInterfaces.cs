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
/// Code generic over the backing takes an arena as a struct type parameter, <c>M&lt;TArena&gt;(ref TArena arena) where
/// TArena : struct, IArena</c>: CoreCLR and NativeAOT specialize the method for each arena type, so it runs on either
/// with no interface dispatch and no boxing. The factories Patina generates for <c>[Recyclable]</c> classes
/// (<c>Construct(ref arena, ...)</c>) and <c>[NativeObject]</c> structs take one this way. Each backing implements what it
/// serves: a managed <see cref="Arena"/> recycles objects (<see cref="NewObject{T}"/>), and a <c>NativeArena</c> holds
/// unmanaged structs (<see cref="New{T}"/>).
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
