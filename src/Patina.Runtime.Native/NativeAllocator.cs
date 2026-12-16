using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Patina.Runtime.CompilerServices;

namespace Patina.Runtime.Native;

/// <summary>
/// Typed allocation: over any <see cref="INativeAllocator"/> (raw native memory, freed one block at a time or all at once), and
/// over any <see cref="IArena"/> for <c>[NativeObject]</c> structs (<see cref="NewObject{T, TArena}"/>, which their
/// generated factories call).
/// </summary>
/// <remarks>
/// <code>
/// var heap = new NativeHeap();
/// Point* p = NativeAllocator.New&lt;Point, NativeHeap&gt;(ref heap);   // a zeroed Point from the native heap
/// p->X = 3;
/// NativeAllocator.Free(ref heap, p);                                  // end of p's scope
/// </code>
/// The allocator is passed by <c>ref</c> and constrained by generic, so a struct allocator is neither copied nor
/// boxed and the calls are specialized per allocator type. Assign through the pointer; a <c>[NativeObject]</c> struct's
/// generated factory runs its constructor on the zeroed struct <see cref="NewObject{T, TArena}"/> returns.
/// </remarks>
public static unsafe class NativeAllocator
{
    /// <summary>
    /// Allocates one <typeparamref name="T"/>, zeroed and aligned for <typeparamref name="T"/>, from
    /// <paramref name="allocator"/>. Free it with <see cref="Free{T, TAlloc}"/> on the same allocator; it must not
    /// outlive the allocator: for an <c>[ArenaObject]</c> struct, Patina reports a pointer that
    /// leaves the allocator's region (PAT032).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [return: Patina.RegionOf(nameof(allocator))]
    public static T* New<T, TAlloc>(ref TAlloc allocator)
        where T : unmanaged
        where TAlloc : INativeAllocator
        => (T*)allocator.Allocate((nuint)sizeof(T), AlignOf<T>());

    /// <summary>
    /// A zeroed struct from an arena (<see cref="IArena"/>): what a <c>[NativeObject]</c> struct's generated factory takes
    /// before running the constructor on it. It must not outlive the arena's region (Patina's PAT032; the struct is
    /// <c>[ArenaObject]</c>).
    /// </summary>
    /// <remarks>
    /// Only a <see cref="NativeArena"/> really serves native objects: a managed <see cref="Arena"/>'s chunks can move, and
    /// a pointer into one would go stale. Patina reports it at compile time (PAT046), and this throws
    /// <see cref="NotSupportedException"/> for it at run time.
    /// </remarks>
    /// <exception cref="NotSupportedException"><typeparamref name="TArena"/> is a managed <see cref="Arena"/>.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [return: Patina.RegionOf(nameof(arena))]
    public static T* NewObject<T, TArena>(ref TArena arena)
        where T : unmanaged
        where TArena : struct, IArena
    {
        ThrowIfMovable<TArena>();
        return (T*)Unsafe.AsPointer(ref arena.New<T>());
    }

    /// <summary>
    /// Refuses a managed <see cref="Arena"/> as the home of a native object. <typeparamref name="TArena"/> is a struct type
    /// argument, so each instantiation is compiled on its own and the test is a constant: free for a <see cref="NativeArena"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfMovable<TArena>()
        where TArena : struct, IArena
    {
        if (typeof(TArena) == typeof(Arena))
        {
            ThrowMovableArena();
        }
    }

    [DoesNotReturn]
    private static void ThrowMovableArena()
        => throw new NotSupportedException(
            "A native object can't live in a managed Arena: its chunks are GC arrays the collector may move, so a pointer into one "
            + "would go stale (Patina reports this as PAT046). Allocate it from a NativeArena.");

    /// <summary>
    /// <see cref="NewObject{T, TArena}"/> for the debug-build arena check: the struct is followed by the arena's
    /// <see cref="ArenaGeneration"/>, which <see cref="GenerationOf{T}"/> reads back. The factories generated for
    /// <c>[NativeObject]</c> structs allocate this way in Debug builds.
    /// </summary>
    [return: Patina.RegionOf(nameof(arena))]
    public static T* NewObjectWithGeneration<T, TArena>(ref TArena arena)
        where T : unmanaged
        where TArena : struct, IArena
    {
        ThrowIfMovable<TArena>();
        ref var block = ref arena.New<WithGeneration<T>>();
        block.Generation = arena.Generation;
        block.Magic = SlotHeader.Allocated;
        return (T*)Unsafe.AsPointer(ref block.Value);
    }

    /// <summary>
    /// The debug-build check for a struct from <see cref="NewObjectWithGeneration{T, TArena}"/>: throws when its arena was
    /// reset or disposed since, or when it didn't come from there at all (a handle made from some other pointer, whose
    /// "generation" would be whatever follows it in memory).
    /// </summary>
    public static void ThrowIfStale<T>([Patina.Borrowed] T* value, string typeName)
        where T : unmanaged
    {
        var block = (WithGeneration<T>*)value;
        if (block->Magic != SlotHeader.Allocated && !SlotHeader.IsPoisoned(block->Magic))
        {
            NativeObjectPool.ThrowNotAllocated(typeName);   // poisoned means a reset arena: the generation check says so
        }

        block->Generation.ThrowIfStale(typeName);
    }

    /// <summary>The generation a struct from <see cref="NewObjectWithGeneration{T, TArena}"/> was allocated in.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ArenaGeneration GenerationOf<T>([Patina.Borrowed] T* value)
        where T : unmanaged
        => ((WithGeneration<T>*)value)->Generation;

    /// <summary>
    /// Frees a value from <see cref="New{T, TAlloc}"/>. Null is ignored; for an allocator that doesn't free
    /// individually (an <see cref="NativeArena"/>) this does nothing and the memory goes back with the allocator.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Free<T, TAlloc>(ref TAlloc allocator, T* value)
        where T : unmanaged
        where TAlloc : INativeAllocator
        => allocator.Free(value);

    /// <summary>
    /// The alignment the runtime gives a <typeparamref name="T"/> field: its offset after a single byte. A constant
    /// once the JIT specializes it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static nuint AlignOf<T>()
        where T : unmanaged
        => (nuint)(sizeof(AlignmentProbe<T>) - sizeof(T));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ThrowIfNotPowerOfTwo(nuint alignment)
    {
        if (alignment == 0 || (alignment & (alignment - 1)) != 0)
        {
            ThrowBadAlignment();
        }
    }

    private static void ThrowBadAlignment()
        => throw new ArgumentException("The alignment must be a power of two.", "alignment");

    /// <summary>A struct and, after it, the generation it was allocated in: the value comes first, so a pointer to it is a pointer to the block.</summary>
    private struct WithGeneration<T>
        where T : unmanaged
    {
        public T Value;
        public ArenaGeneration Generation;
        public uint Magic;
    }

    private struct AlignmentProbe<T>
        where T : unmanaged
    {
#pragma warning disable CS0649 // Never assigned: only its layout is used.
        public byte Pad;
        public T Value;
#pragma warning restore CS0649
    }
}
