using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Patina;

namespace Patina.Runtime.Native;

/// <summary>
/// A fixed number of fixed-length slots of <typeparamref name="T"/> in native memory. <see cref="New(int)"/> lends a slot
/// as a <see cref="NativeArray{T}"/>, and disposing it returns the slot. Nothing it does touches the GC heap.
/// </summary>
/// <remarks>
/// <para>
/// The pool is an owned value: <see cref="Dispose"/> frees its memory, so every array must be returned first. Copying
/// the struct would alias that memory; pass it by <c>ref</c> (Patina reports copies, PAT010).
/// </para>
/// <para>
/// Its methods are an <c>ArrayPool&lt;T&gt;</c>'s with Patina's extensions: <see cref="New(int)"/>,
/// <see cref="TryNew(int, out NativeArray{T})"/>, <see cref="WithLimit"/> and <see cref="RentedCount"/>. At the limit
/// (<see cref="Capacity"/>, the slots allocated up front, or less with <see cref="WithLimit"/>) <c>New</c> throws and
/// <c>TryNew</c> returns false.
/// </para>
/// <para>
/// Not thread-safe: create and dispose arrays on one thread, or synchronize around the pool.
/// </para>
/// <para>
/// As an <see cref="INativeAllocator"/> it hands out whole slots as raw blocks: a request must fit in a slot
/// (<see cref="SlotBytes"/> bytes, 16-byte aligned), and <see cref="Free"/> finds the slot from the block's address.
/// Raw blocks and arrays share the same slots, so <see cref="RentedCount"/> counts both.
/// </para>
/// </remarks>
/// <typeparam name="T">The element type of a slot.</typeparam>
[Owned]
public unsafe struct NativeArrayPool<T> : INativeAllocator, IDisposable
    where T : unmanaged
{
    [Owns]
    private PoolState* _state;

    /// <summary>Creates a pool of <paramref name="capacity"/> slots, each <paramref name="slotLength"/> elements long.</summary>
    /// <param name="capacity">The number of slots; the most arrays that can be out at once.</param>
    /// <param name="slotLength">The elements in each slot: 1 for one value, or a buffer size such as 4096.</param>
    public NativeArrayPool(int capacity, int slotLength = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotLength);
        _state = PoolState.Create(capacity, slotLength, sizeof(T));
    }

    /// <summary>Whether the pool holds memory (false for a default or disposed pool).</summary>
    public readonly bool IsAllocated => _state != null;

    /// <summary>The number of slots.</summary>
    public readonly int Capacity => _state == null ? 0 : _state->Capacity;

    /// <summary>The elements in each slot.</summary>
    public readonly int SlotLength => _state == null ? 0 : _state->SlotLength;

    /// <summary>The bytes in each slot: the slot length times the element size, rounded up to 16.</summary>
    public readonly int SlotBytes => _state == null ? 0 : _state->SlotBytes;

    /// <summary>The arrays (and raw blocks) currently out: as <c>ArrayPool&lt;T&gt;.RentedCount()</c> on a pool with a limit.</summary>
    public readonly int RentedCount() => _state == null ? 0 : _state->Capacity - _state->FreeCount;

    /// <summary>The most arrays out at once: <see cref="Capacity"/>, or less after <see cref="WithLimit"/>.</summary>
    public readonly int Limit => _state == null ? 0 : _state->Limit;

    /// <summary>
    /// Limits this pool to <paramref name="maxRented"/> arrays out at once, as <c>ArrayPool&lt;T&gt;.WithLimit(n)</c> does:
    /// <see cref="New(int)"/> throws at the limit and <see cref="TryNew(int, out NativeArray{T})"/> returns false. Returns
    /// this pool (<c>[return: This]</c>), so it chains: <c>using var pool = new NativeArrayPool&lt;byte&gt;(64, 4096).WithLimit(8);</c>.
    /// </summary>
    /// <param name="maxRented">The most arrays out at once, from 1 to <see cref="Capacity"/>: the slots are allocated up front.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRented"/> is not between 1 and <see cref="Capacity"/>.</exception>
    [return: This]
    public readonly NativeArrayPool<T> WithLimit(int maxRented)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRented);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRented, _state->Capacity);
        _state->Limit = maxRented;
        return this;
    }

    /// <summary>Takes a free slot as an array of the whole slot, not cleared (as <c>ArrayPool&lt;T&gt;.Rent</c>). Throws when every slot is in use; use <see cref="TryNew(out NativeArray{T})"/> to handle that.</summary>
    /// <exception cref="InvalidOperationException">Every slot is in use.</exception>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    // AllocatedFrom: the lease is owned, and Patina reports it outliving this pool (PAT025).
    [return: AllocatedFrom]
    public readonly NativeArray<T> New() => New(SlotLength);

    /// <summary>
    /// Takes a free slot and lends its first <paramref name="length"/> elements, not cleared, as an array. Throws when every
    /// slot is in use (the pool's limit is its <see cref="Capacity"/>); use <see cref="TryNew(int, out NativeArray{T})"/>
    /// to handle that.
    /// </summary>
    /// <param name="length">The elements the array exposes, from 0 to <see cref="SlotLength"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative or longer than a slot.</exception>
    /// <exception cref="InvalidOperationException">Every slot is in use.</exception>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    [return: AllocatedFrom]
    public readonly NativeArray<T> New(int length)
    {
        if (!TryNew(length, out var lease))
        {
            ThrowExhausted(Limit);
        }

        return lease;
    }

    /// <summary>Takes a free slot as an array of the whole slot, not cleared, or returns false when every slot is in use.</summary>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    public readonly bool TryNew([Owned] out NativeArray<T> lease) => TryNew(SlotLength, out lease);

    /// <summary>
    /// Takes a free slot and lends its first <paramref name="length"/> elements, not cleared, as an array, or returns false when
    /// every slot is in use.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative or longer than a slot.</exception>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    public readonly bool TryNew(int length, [Owned] out NativeArray<T> lease) => TryTake(length, out lease, clear: false);

    /// <summary>Takes a free slot as an array of the whole slot, every element cleared to <c>default</c>. Throws when every slot is in use.</summary>
    /// <exception cref="InvalidOperationException">Every slot is in use.</exception>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    [return: AllocatedFrom]
    public readonly NativeArray<T> NewZeroed() => NewZeroed(SlotLength);

    /// <summary>
    /// Takes a free slot and lends its first <paramref name="length"/> elements, cleared to <c>default</c>, as an array.
    /// Throws when every slot is in use; use <see cref="TryNewZeroed(int, out NativeArray{T})"/> to handle that.
    /// </summary>
    /// <param name="length">The elements the array exposes, from 0 to <see cref="SlotLength"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative or longer than a slot.</exception>
    /// <exception cref="InvalidOperationException">Every slot is in use.</exception>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    [return: AllocatedFrom]
    public readonly NativeArray<T> NewZeroed(int length)
    {
        if (!TryTake(length, out var lease, clear: true))
        {
            ThrowExhausted(Limit);
        }

        return lease;
    }

    /// <summary>Takes a free slot as an array of the whole slot, every element cleared, or returns false when every slot is in use.</summary>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    public readonly bool TryNewZeroed([Owned] out NativeArray<T> lease) => TryTake(SlotLength, out lease, clear: true);

    /// <summary>
    /// Takes a free slot and lends its first <paramref name="length"/> elements, cleared to <c>default</c>, as an array, or
    /// returns false when every slot is in use.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative or longer than a slot.</exception>
    /// <exception cref="ObjectDisposedException">The pool is disposed.</exception>
    public readonly bool TryNewZeroed(int length, [Owned] out NativeArray<T> lease) => TryTake(length, out lease, clear: true);

    private readonly bool TryTake(int length, [Owned] out NativeArray<T> lease, bool clear)
    {
        ThrowIfDisposed();
        var state = _state;
        if ((uint)length > (uint)state->SlotLength)
        {
            ThrowLengthOutOfRange(length, state->SlotLength);
        }

        var slot = PoolState.Take(state);
        if (slot < 0)
        {
            lease = default;
            return false;
        }

        // New doesn't clear, as ArrayPool<T>.Rent: T is unmanaged and the array doesn't dispose its elements, so leftovers
        // are only stale data. NewZeroed does. Raw blocks (Allocate) stay zeroed: INativeAllocator promises that.
        var data = (T*)PoolState.SlotAddress(state, slot);
        if (clear)
        {
            new Span<T>(data, length).Clear();
        }

        lease = new NativeArray<T>(state, slot, data, length);
        return true;
    }

    /// <summary>Always true: a block's slot goes back to the pool when it is freed.</summary>
    public readonly bool FreesIndividually => true;

    /// <summary>
    /// Takes a free slot, zeroed, as a raw block. The request must fit a slot: <paramref name="size"/> at most
    /// <see cref="SlotBytes"/> and <paramref name="alignment"/> at most 16. Give it back with <see cref="Free"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The alignment is not a power of two, or the request doesn't fit a slot.</exception>
    /// <exception cref="InvalidOperationException">Every slot is in use.</exception>
    public readonly void* Allocate(nuint size, nuint alignment)
    {
        ThrowIfDisposed();
        NativeAllocator.ThrowIfNotPowerOfTwo(alignment);
        var state = _state;
        if (size > (nuint)state->SlotBytes || alignment > PoolState.SlotAlignment)
        {
            ThrowDoesNotFit(size, alignment, state->SlotBytes);
        }

        var slot = PoolState.Take(state);
        if (slot < 0)
        {
            ThrowExhausted(state->Limit);
        }

        var block = PoolState.SlotAddress(state, slot);
        NativeMemory.Clear(block, (nuint)state->SlotBytes);
        return block;
    }

    /// <summary>Returns a block from <see cref="Allocate"/> to its slot. Null is ignored.</summary>
    /// <exception cref="ArgumentException">The block is not the start of a slot of this pool.</exception>
    /// <exception cref="InvalidOperationException">The slot was already returned.</exception>
    public readonly void Free(void* block)
    {
        if (block == null)
        {
            return;
        }

        ThrowIfDisposed();
        PoolState.Return(_state, PoolState.SlotOf(_state, (byte*)block));
    }

    /// <summary>
    /// Frees the pool's memory. Every array must already be returned: with debug guards on, disposing a pool with
    /// arrays out throws, and without them those arrays point at freed memory. Safe to call twice.
    /// </summary>
    /// <exception cref="InvalidOperationException">Debug guards are on and arrays are still out.</exception>
    public void Dispose()
    {
        if (_state == null)
        {
            return;
        }

        var outstanding = _state->Capacity - _state->FreeCount;
        PoolState.Free(_state);
        _state = null;
        if (outstanding != 0 && DebugGuards.IsEnabled)
        {
            ThrowLeasesOutstanding(outstanding);
        }
    }

    private readonly void ThrowIfDisposed()
    {
        if (_state == null)
        {
            ThrowDisposed();
        }
    }

    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(NativeArrayPool<T>));

    // Panics: formatting the message allocates, which is fine on the way out.
    private static void ThrowExhausted(int capacity)
        => throw new InvalidOperationException($"The NativeArrayPool<{typeof(T).Name}> has its limit of {capacity} arrays out. Return one first, or use TryNew to handle the limit.");

    private static void ThrowLengthOutOfRange(int length, int slotLength)
        => throw new ArgumentOutOfRangeException(
            nameof(length), length, $"A NativeArrayPool<{typeof(T).Name}> hands out buffers of up to {slotLength} elements.");

    private static void ThrowDoesNotFit(nuint size, nuint alignment, int slotBytes)
        => throw new ArgumentException(
            $"A block of {size} bytes aligned to {alignment} doesn't fit a {slotBytes}-byte, 16-aligned slot of the NativeArrayPool<{typeof(T).Name}>.",
            nameof(size));

    private static void ThrowLeasesOutstanding(int outstanding)
        => throw new InvalidOperationException(
            $"A NativeArrayPool<{typeof(T).Name}> was disposed with {outstanding} lease(s) still out. Return every lease before disposing its pool.");
}

/// <summary>
/// An array in a slot of a <see cref="NativeArrayPool{T}"/>, from <see cref="NativeArrayPool{T}.New(int)"/>. It remembers
/// its pool, so disposing it returns the slot wherever it has been given. Returning a slot twice throws.
/// </summary>
/// <remarks>
/// An owned value: dispose it exactly once, and give it with <c>Own.Give</c> rather than copying it.
/// It must not outlive its pool.
/// </remarks>
/// <typeparam name="T">The element type of the slot.</typeparam>
[Owned]
public unsafe struct NativeArray<T> : IDisposable
    where T : unmanaged
{
    // Borrowed: the pool owns its state, a lease only points back at it to return its slot.
    private PoolState* _pool;
    private T* _data;
    private int _slot;
    private int _length;

    internal NativeArray(PoolState* pool, int slot, T* data, int length)
    {
        _pool = pool;
        _slot = slot;
        _data = data;
        _length = length;
    }

    /// <summary>Whether the array holds a slot (false for a default or returned array).</summary>
    public readonly bool IsAllocated => _pool != null;

    /// <summary>The elements it exposes: the length it was rented with, at most the slot's.</summary>
    public readonly int Length => _pool == null ? 0 : _length;

    /// <summary>Whether the array has no elements (including a default or returned array).</summary>
    public readonly bool IsEmpty => Length == 0;

    /// <summary>The slot's first element, or null for a default or returned array.</summary>
    internal readonly T* Pointer => _pool == null ? null : _data;

    /// <summary>The slot's elements, borrowed for as long as the array is held.</summary>
    public readonly Span<T> Span => _pool == null ? default : new Span<T>(_data, _length);

    /// <summary>The slot's first element: the value, for a pool of single values.</summary>
    public readonly ref T Value
    {
        get
        {
            if (_pool == null)
            {
                ThrowNotAllocated();
            }

            return ref *_data;
        }
    }

    /// <summary>An element of the slot.</summary>
    public readonly ref T this[int index] => ref Span[index];

    /// <summary>The elements, as a span.</summary>
    public readonly Span<T> AsSpan() => Span;

    /// <summary>The elements from <paramref name="start"/> on.</summary>
    public readonly Span<T> AsSpan(int start) => Span[start..];

    /// <summary><paramref name="length"/> elements from <paramref name="start"/>.</summary>
    public readonly Span<T> AsSpan(int start, int length) => Span.Slice(start, length);

    /// <summary><paramref name="length"/> elements from <paramref name="start"/>; what a range (<c>a[1..3]</c>) calls.</summary>
    public readonly Span<T> Slice(int start, int length) => Span.Slice(start, length);

    /// <summary>Enumerates the elements, by reference, with no allocation.</summary>
    public readonly Span<T>.Enumerator GetEnumerator() => Span.GetEnumerator();

    /// <summary>Returns the slot to its pool. Safe to call twice on the same array; a copy returning it again throws.</summary>
    /// <exception cref="InvalidOperationException">The slot was already returned through a copy of this array.</exception>
    public void Dispose()
    {
        var pool = _pool;
        if (pool == null)
        {
            return;
        }

        _pool = null;
        _data = null;
        _length = 0;
        PoolState.Return(pool, _slot);
    }

    private static void ThrowNotAllocated() => throw new InvalidOperationException("The lease holds no slot.");
}

/// <summary>
/// A pool's bookkeeping, in the same native block as its slots: a stack of free slot numbers and a rented flag per
/// slot, so a double return is caught however it happens.
/// </summary>
internal unsafe struct PoolState
{
    public int Capacity;
    public int Limit;
    public int SlotLength;
    public int SlotBytes;
    public int FreeCount;
    public int* FreeStack;
    public byte* Rented;
    public byte* Slots;

    public const int SlotAlignment = 16;

    [return: Owned]
    public static PoolState* Create(int capacity, int slotLength, int elementSize)
    {
        var slotBytes = checked(AlignUp(checked(slotLength * elementSize), SlotAlignment));
        var headerBytes = AlignUp(sizeof(PoolState), SlotAlignment);
        var freeBytes = AlignUp(checked(capacity * sizeof(int)), SlotAlignment);
        var rentedBytes = AlignUp(capacity, SlotAlignment);
        var total = checked((nuint)headerBytes + (nuint)freeBytes + (nuint)rentedBytes + ((nuint)capacity * (nuint)slotBytes));

        // One block: the header, then the free stack, the rented flags and the slots.
        var state = (PoolState*)NativeMemory.AlignedAlloc(total, SlotAlignment);
        state->Capacity = capacity;
        state->Limit = capacity;
        state->SlotLength = slotLength;
        state->SlotBytes = slotBytes;
        state->FreeCount = capacity;
        state->FreeStack = (int*)((byte*)state + headerBytes);
        state->Rented = (byte*)state + headerBytes + freeBytes;
        state->Slots = (byte*)state + headerBytes + freeBytes + rentedBytes;
        new Span<byte>(state->Rented, capacity).Clear();

        // Lowest slot on top, so slots are handed out in address order.
        for (var i = 0; i < capacity; i++)
        {
            state->FreeStack[i] = capacity - 1 - i;
        }

        return state;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* SlotAddress(PoolState* state, int slot) => state->Slots + ((nint)slot * state->SlotBytes);

    /// <summary>The slot that starts at <paramref name="block"/>; throws if no slot of this pool does.</summary>
    public static int SlotOf(PoolState* state, byte* block)
    {
        var offset = (nuint)block - (nuint)state->Slots;
        var slotBytes = (nuint)state->SlotBytes;
        if ((nuint)block < (nuint)state->Slots || offset >= (nuint)state->Capacity * slotBytes || offset % slotBytes != 0)
        {
            ThrowNotASlot();
        }

        return (int)(offset / slotBytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Take(PoolState* state)
    {
        if (state->FreeCount == 0 || state->Capacity - state->FreeCount >= state->Limit)
        {
            return -1;
        }

        var slot = state->FreeStack[--state->FreeCount];
        state->Rented[slot] = 1;
        return slot;
    }

    public static void Return(PoolState* state, int slot)
    {
        if (state->Rented[slot] == 0)
        {
            ThrowDoubleReturn();
        }

        state->Rented[slot] = 0;
        if (DebugGuards.IsEnabled)
        {
            new Span<byte>(SlotAddress(state, slot), state->SlotBytes).Fill(DebugGuards.PoisonByte);
        }

        state->FreeStack[state->FreeCount++] = slot;
    }

    [Releases(nameof(state))]
    public static void Free(PoolState* state) => NativeMemory.AlignedFree(state);

    private static int AlignUp(int value, int alignment) => checked(value + alignment - 1) & ~(alignment - 1);

    private static void ThrowNotASlot()
        => throw new ArgumentException("The block is not the start of a slot of this pool.", "block");

    private static void ThrowDoubleReturn()
        => throw new InvalidOperationException(
            "A pool slot was returned twice. A copy of a lease was disposed after the original (see Patina rule PAT010).");
}
