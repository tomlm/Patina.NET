using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Patina;
using Patina.Runtime.CompilerServices;

namespace Patina.Runtime.Native;

/// <summary>
/// <see cref="ObjectPool{T}"/> in native memory: a pool of <c>[NativeObject]</c> structs, each individually owned.
/// <c>pool.New(args)</c> (generated per constructor) takes a slot, zeroes it, runs the constructor in place and returns
/// the object's handle; disposing the handle returns the slot. Nothing it does touches the GC heap.
/// </summary>
/// <remarks>
/// <para>
/// A <c>[NativeObject]</c> struct that declares <c>IDisposable</c> is poolable, as a <c>[Recyclable]</c> class that declares
/// it is: its handle gets a <c>Dispose</c> that returns the object to the pool it came from (and does nothing for one from
/// a <see cref="NativeArena"/>, which frees it with everything else). Disposing the same handle twice does nothing: the
/// handle clears itself. Its objects are owned values, not region-bound: Patina reports a leak (PAT001), a use after
/// <c>Dispose</c> (PAT002) and a double dispose (PAT004), as for any owned value.
/// </para>
/// <para>
/// A pool created with <c>new NativeObjectPool&lt;T&gt;(capacity)</c> allocates its slots up front, in one block, and is
/// single-threaded; at its limit (<see cref="Capacity"/>, or less with <see cref="WithLimit"/>) <c>New</c> throws and
/// <c>TryNew</c> returns false. <see cref="Shared"/> is one thread-safe pool per type, designed like
/// <see cref="ObjectPool{T}.Shared"/>: each thread keeps a few slots of its own in front of a bounded store behind a lock,
/// it allocates a slot when both are empty, and an object may be disposed on a different thread from the one that took it.
/// </para>
/// <para>
/// With <see cref="DebugGuards"/> on, a returned slot is poisoned, returning one twice (through a copy of the handle)
/// throws, and disposing a pool with objects still out throws.
/// </para>
/// </remarks>
/// <typeparam name="T">A <c>[NativeObject]</c> struct that declares <c>IDisposable</c>.</typeparam>
[Owned]
public unsafe struct NativeObjectPool<T> : IDisposable
    where T : unmanaged
{
    [Owns]
    private static NativeObjectPool<T> s_shared = new(SharedSlots<T>.State);

    [Owns]
    private NativeObjectPoolState* _state;

    /// <summary>Creates a pool of <paramref name="capacity"/> slots, allocated now.</summary>
    /// <param name="capacity">The most objects out at once.</param>
    public NativeObjectPool(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _state = NativeObjectPoolState.Create(capacity, PoolSlot<T>.Bytes);
    }

    private NativeObjectPool(NativeObjectPoolState* shared) => _state = shared;

    /// <summary>One thread-safe pool per type, which lives for the whole process.</summary>
    /// <remarks>
    /// Returned by reference so it can be passed to <c>ref NativeObjectPool&lt;T&gt;</c> parameters. Never assign it
    /// (<c>NativeObjectPool&lt;T&gt;.Shared = ...</c>): that replaces the pool for the whole process.
    /// </remarks>
    public static ref NativeObjectPool<T> Shared => ref s_shared;

    /// <summary>Whether the pool holds memory (false for a default or disposed pool).</summary>
    public readonly bool IsAllocated => _state != null;

    /// <summary>The slots allocated up front (0 for <see cref="Shared"/>, which allocates as it goes).</summary>
    public readonly int Capacity => _state == null || _state->IsShared ? 0 : _state->Capacity;

    /// <summary>The most objects out at once: <see cref="Capacity"/>, or less after <see cref="WithLimit"/>.</summary>
    public readonly int Limit => _state == null || _state->IsShared ? 0 : _state->Limit;

    /// <summary>The objects currently out.</summary>
    public readonly int RentedCount() => _state == null ? 0 : Volatile.Read(ref _state->Rented);

    /// <summary>
    /// Limits this pool to <paramref name="maxRented"/> objects out at once: <c>New</c> throws at the limit and
    /// <c>TryNew</c> returns false. Returns this pool (<c>[return: This]</c>), so it chains:
    /// <c>using var pool = new NativeObjectPool&lt;Node&gt;(64).WithLimit(8);</c>.
    /// </summary>
    /// <param name="maxRented">The most objects out at once, from 1 to <see cref="Capacity"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRented"/> is not between 1 and <see cref="Capacity"/>.</exception>
    /// <exception cref="InvalidOperationException">This is <see cref="Shared"/>, which has no limit.</exception>
    [return: This]
    public readonly NativeObjectPool<T> WithLimit(int maxRented)
    {
        ThrowIfDisposed();
        if (_state->IsShared)
        {
            throw new InvalidOperationException($"NativeObjectPool<{typeof(T).Name}>.Shared has no limit; create a pool with new NativeObjectPool<{typeof(T).Name}>(capacity).");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRented);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRented, _state->Capacity);
        _state->Limit = maxRented;
        return this;
    }

    /// <summary>
    /// For the generated <c>New</c> and <c>TryNew</c>: a zeroed slot, or null at the limit. The caller runs a constructor
    /// on it and wraps it in the type's handle, whose <c>Dispose</c> gives it back.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public readonly T* Take()
    {
        ThrowIfDisposed();
        var slot = _state->IsShared ? SharedSlots<T>.Take() : NativeObjectPoolState.Take(_state);
        if (slot == null)
        {
            return null;
        }

        var value = (T*)(slot + NativeObjectPool.HeaderBytes);
        *value = default;
        return value;
    }

    /// <summary>
    /// Frees the pool's slots. Every object should be disposed first: with debug guards on, disposing a pool with objects
    /// out throws, and without them their handles point at freed memory. Safe to call twice; does nothing for
    /// <see cref="Shared"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Debug guards are on and objects are still out.</exception>
    public void Dispose()
    {
        if (_state == null)
        {
            return;
        }

        var shared = _state->IsShared;
        var outstanding = shared ? 0 : _state->Rented;
        NativeObjectPoolState.Free(_state);   // nothing for Shared, which lives for the whole process
        if (!shared)
        {
            _state = null;
        }
        if (outstanding != 0 && DebugGuards.IsEnabled)
        {
            throw new InvalidOperationException(
                $"A NativeObjectPool<{typeof(T).Name}> was disposed with {outstanding} object(s) still out. Dispose every object before its pool.");
        }
    }

    private readonly void ThrowIfDisposed()
    {
        if (_state == null)
        {
            throw new ObjectDisposedException($"NativeObjectPool<{typeof(T).Name}>");
        }
    }
}

/// <summary>
/// The non-generic side of <see cref="NativeObjectPool{T}"/>, for the code Patina generates for <c>[NativeObject]</c>
/// structs: giving a slot back, allocating a poolable struct in an arena, and the Debug checks.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static unsafe class NativeObjectPool
{
    /// <summary>The header before every poolable object: the pool it goes back to, and whether it is out.</summary>
    internal const int HeaderBytes = 16;

    /// <summary>
    /// Gives a poolable object back to the pool it came from: what its handle's <c>Dispose</c> calls. An object from an
    /// arena goes nowhere. With debug guards on, giving one back twice throws.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Return(void* value)
    {
        var header = Header(value);
        if (header->Magic != SlotHeader.Allocated)
        {
            if (SlotHeader.IsPoisoned(header->Magic))
            {
                return;   // an arena object whose arena was reset (debug guards poisoned it): it goes nowhere anyway
            }

            ThrowNotAllocated("native object");   // its "header" is someone else's memory: following Home would corrupt it
        }

        if (header->Home != null)
        {
            ReturnToHome(header);
        }
    }

    /// <summary>
    /// A poolable <typeparamref name="T"/> in <paramref name="arena"/>: the same header a pool's slot has, with no pool, so
    /// the handle's <c>Dispose</c> does nothing; it is freed with the arena. Its arena generation follows it, for
    /// <see cref="ThrowIfStale{T}"/>.
    /// </summary>
    [return: Patina.RegionOf(nameof(arena))]
    public static T* NewInArena<T, TArena>(ref TArena arena)
        where T : unmanaged
        where TArena : struct, IArena
    {
        NativeAllocator.ThrowIfMovable<TArena>();
        ref var slot = ref arena.New<PoolSlot<T>>();
        slot.Header.Magic = SlotHeader.Allocated;
        slot.Generation = arena.Generation;
        return (T*)((byte*)Unsafe.AsPointer(ref slot) + HeaderBytes);
    }

    /// <summary>
    /// The Debug check behind every member access through a poolable handle: an object given back to its pool, or one
    /// whose arena was reset or disposed since, throws.
    /// </summary>
    public static void ThrowIfStale<T>(T* value, string typeName)
        where T : unmanaged
    {
        var header = Header(value);
        if (header->Magic != SlotHeader.Allocated)
        {
            if (!SlotHeader.IsPoisoned(header->Magic))
            {
                ThrowNotAllocated(typeName);
            }

            // Poisoned by a reset with debug guards on: an arena object, and its generation says it is stale.
            ((PoolSlot<T>*)header)->Generation.ThrowIfStale(typeName);
            return;
        }

        if (header->Home != null)
        {
            if (header->Out == 0)
            {
                throw new ObjectDisposedException(typeName, $"This {typeName} was disposed: it went back to its pool, which may have handed it out again.");
            }

            return;
        }

        ((PoolSlot<T>*)header)->Generation.ThrowIfStale(typeName);
    }

    /// <summary>Thrown by a generated <c>New</c> when the pool is at its limit.</summary>
    [DoesNotReturn]
    public static void ThrowAtLimit(string typeName, int limit)
        => throw new InvalidOperationException(
            $"The NativeObjectPool<{typeName}> has its limit of {limit} objects out. Dispose one first, or use TryNew to handle the limit.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SlotHeader* Header(void* value) => (SlotHeader*)((byte*)value - HeaderBytes);

    /// <summary>A handle made from a pointer the generated factories didn't hand out: there is no header to read.</summary>
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowNotAllocated(string typeName)
        => throw new InvalidOperationException(
            $"This {typeName} handle points at memory that didn't come from a pool or a native arena. Make handles with the generated factories (New, Construct), not from a pointer.");

    private static void ReturnToHome(SlotHeader* header)
    {
        if (header->Out == 0)
        {
            if (DebugGuards.IsEnabled)
            {
                throw new InvalidOperationException(
                    "A native object was given back to its pool twice. A copy of its handle was disposed after the original (see Patina rule PAT010).");
            }

            return;
        }

        var home = header->Home;
        header->Out = 0;
        if (DebugGuards.IsEnabled)
        {
            new Span<byte>((byte*)header + HeaderBytes, home->SlotBytes - HeaderBytes).Fill(DebugGuards.PoisonByte);
        }

        if (home->IsShared)
        {
            home->ReturnShared((byte*)header);
        }
        else
        {
            NativeObjectPoolState.Return(home, (byte*)header);
        }
    }
}

/// <summary>The 16 bytes before a poolable object.</summary>
[StructLayout(LayoutKind.Explicit, Size = NativeObjectPool.HeaderBytes)]
internal unsafe struct SlotHeader
{
    /// <summary>The pool the object goes back to; null for one allocated in an arena.</summary>
    [FieldOffset(0)]
    public NativeObjectPoolState* Home;

    /// <summary>1 while the object is out of its pool.</summary>
    [FieldOffset(8)]
    public int Out;

    /// <summary><see cref="Allocated"/> in every header Patina wrote; anything else is not a header.</summary>
    [FieldOffset(12)]
    public uint Magic;

    /// <summary>The marker every pool slot and arena-allocated poolable object carries ("PAT1").</summary>
    public const uint Allocated = 0x31544150;

    /// <summary>
    /// Whether a marker was overwritten by debug guards' poison: the memory came from an arena that was reset or disposed
    /// since, so it is stale rather than foreign.
    /// </summary>
    public static bool IsPoisoned(uint magic) => magic == 0x01010101u * DebugGuards.PoisonByte;
}

/// <summary>A poolable object with its header, and (in an arena) the generation it was allocated in.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PoolSlot<T>
    where T : unmanaged
{
    public SlotHeader Header;
    public T Value;
    public ArenaGeneration Generation;

    /// <summary>A slot's size, rounded up to 16 so every slot stays 16-aligned.</summary>
    public static unsafe int Bytes => (sizeof(PoolSlot<T>) + 15) & ~15;
}

/// <summary>A pool's bookkeeping: the free stack, the counts, and (for an instance pool) the slots, in one block.</summary>
internal unsafe struct NativeObjectPoolState
{
    public int Capacity;
    public int Limit;
    public int Rented;
    public int FreeCount;
    public int SlotBytes;
    public bool IsShared;
    public byte** FreeStack;
    public byte* Slots;

    /// <summary>For <c>Shared</c>: where a returned slot goes (the per-type thread caches and store).</summary>
    public delegate* managed<byte*, void> ReturnShared;

    [return: Owned]
    public static NativeObjectPoolState* Create(int capacity, int slotBytes)
    {
        // In nuint and checked: 'capacity * sizeof(byte*)' in int wraps at 2^28 slots, and the stack would overlap the slots.
        var headerBytes = (nuint)((sizeof(NativeObjectPoolState) + 15) & ~15);
        var stackBytes = checked(((nuint)capacity * (nuint)sizeof(byte*) + 15) & ~(nuint)15);
        var total = checked(headerBytes + stackBytes + ((nuint)capacity * (nuint)slotBytes));
        var state = (NativeObjectPoolState*)NativeMemory.AlignedAlloc(total, 16);
        *state = default;
        state->Capacity = capacity;
        state->Limit = capacity;
        state->SlotBytes = slotBytes;
        state->FreeStack = (byte**)((byte*)state + headerBytes);
        state->Slots = (byte*)state + headerBytes + stackBytes;
        state->FreeCount = capacity;

        // Lowest slot on top, so slots are handed out in address order.
        for (var i = 0; i < capacity; i++)
        {
            var slot = state->Slots + ((nint)(capacity - 1 - i) * slotBytes);
            ((SlotHeader*)slot)->Home = state;
            ((SlotHeader*)slot)->Out = 0;
            ((SlotHeader*)slot)->Magic = SlotHeader.Allocated;
            state->FreeStack[i] = slot;
        }

        return state;
    }

    public static byte* Take(NativeObjectPoolState* state)
    {
        if (state->FreeCount == 0 || state->Rented >= state->Limit)
        {
            return null;
        }

        var slot = state->FreeStack[--state->FreeCount];
        ((SlotHeader*)slot)->Out = 1;
        state->Rented++;
        return slot;
    }

    public static void Return(NativeObjectPoolState* state, byte* slot)
    {
        state->Rented--;
        state->FreeStack[state->FreeCount++] = slot;
    }

    [Releases(nameof(state))]
    public static void Free(NativeObjectPoolState* state)
    {
        if (!state->IsShared)
        {
            NativeMemory.AlignedFree(state);
        }
    }
}

/// <summary>
/// <see cref="NativeObjectPool{T}.Shared"/>'s slots: a few per thread in front of a bounded store behind a lock, each slot
/// allocated on its own the first time it is needed. A slot returned to a full store is freed, and so is a slot a thread
/// still cached when it ended, if the store has no room for it.
/// </summary>
internal static unsafe class SharedSlots<T>
    where T : unmanaged
{
    private const int ThreadCacheSize = 8;

    /// <summary>
    /// A thread's cached slots. An object, not a bare array: when the thread ends nothing references it, and its finalizer
    /// hands the slots on instead of leaking their native memory.
    /// </summary>
    private sealed class ThreadCache
    {
        public readonly nint[] Slots = new nint[ThreadCacheSize];
        public int Count;

        ~ThreadCache()
        {
            for (var i = 0; i < Count; i++)
            {
                Store((byte*)Slots[i]);
            }
        }
    }

    [ThreadStatic]
    private static ThreadCache? t_cache;

    private static readonly object s_lock = new();
    private static readonly nint[] s_store = new nint[Math.Max(64, Environment.ProcessorCount * 16)];
    private static int s_stored;
    private static int s_live;

    public static readonly NativeObjectPoolState* State = CreateState();

    /// <summary>The slots allocated and not yet freed: out, cached by a thread, or in the store. For tests and diagnostics.</summary>
    internal static int Live => Volatile.Read(ref s_live);

    private static NativeObjectPoolState* CreateState()
    {
        var state = (NativeObjectPoolState*)NativeMemory.AlignedAlloc((nuint)sizeof(NativeObjectPoolState), 16);
        *state = default;
        state->IsShared = true;
        state->SlotBytes = PoolSlot<T>.Bytes;
        state->ReturnShared = &Return;
        return state;
    }

    public static byte* Take()
    {
        byte* slot;
        var cache = t_cache;
        if (cache is not null && cache.Count > 0)
        {
            slot = (byte*)cache.Slots[--cache.Count];
        }
        else
        {
            slot = null;
            lock (s_lock)
            {
                if (s_stored > 0)
                {
                    slot = (byte*)s_store[--s_stored];
                }
            }

            if (slot == null)
            {
                slot = (byte*)NativeMemory.AlignedAlloc((nuint)PoolSlot<T>.Bytes, 16);
                Interlocked.Increment(ref s_live);
                ((SlotHeader*)slot)->Home = State;
                ((SlotHeader*)slot)->Magic = SlotHeader.Allocated;
            }
        }

        ((SlotHeader*)slot)->Out = 1;
        Interlocked.Increment(ref State->Rented);
        return slot;
    }

    private static void Return(byte* slot)
    {
        Interlocked.Decrement(ref State->Rented);
        var cache = t_cache ??= new ThreadCache();
        if (cache.Count < cache.Slots.Length)
        {
            cache.Slots[cache.Count++] = (nint)slot;
            return;
        }

        Store(slot);
    }

    /// <summary>Puts a slot in the shared store, or frees it when the store is full.</summary>
    private static void Store(byte* slot)
    {
        lock (s_lock)
        {
            if (s_stored < s_store.Length)
            {
                s_store[s_stored++] = (nint)slot;
                return;
            }
        }

        NativeMemory.AlignedFree(slot);
        Interlocked.Decrement(ref s_live);
    }
}
