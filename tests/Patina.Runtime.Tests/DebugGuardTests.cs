using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace Patina.Runtime.Tests;

/// <summary>
/// The guards are fixed per process at first use, so these tests turn the switch on and load a fresh copy of
/// Patina.Runtime into its own load context, which reads the switch anew.
/// </summary>
public class DebugGuardTests
{
    private static readonly Lazy<Assembly> s_guarded = new(() =>
    {
        AppContext.SetSwitch(DebugGuards.SwitchName, true);
        var context = new AssemblyLoadContext("guarded", isCollectible: true);
        return context.LoadFromAssemblyPath(typeof(DebugGuards).Assembly.Location);
    });

    private static Type Rental(Type element) => s_guarded.Value.GetType("Patina.Runtime.Rental`1", throwOnError: true)!.MakeGenericType(element);

    private static Array Rent(Type element, int length)
        => (Array)Rental(element).GetMethod("Rent")!.Invoke(null, new object[] { length })!;

    private static void Return(Array array, bool clear = false)
    {
        try
        {
            Rental(array.GetType().GetElementType()!).GetMethod("Return")!.Invoke(null, new object[] { array, array.Length, clear });
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }
    }

    [Fact]
    public void Guards_Are_Off_Unless_Switched_On()
    {
        Assert.False(DebugGuards.IsEnabled);
        var guarded = s_guarded.Value.GetType("Patina.Runtime.DebugGuards")!.GetProperty("IsEnabled")!;
        Assert.True((bool)guarded.GetValue(null)!);
    }

    [Fact]
    public void Returned_Arrays_Of_Unmanaged_Elements_Are_Poisoned()
    {
        var array = (int[])Rent(typeof(int), 5003);
        array.AsSpan().Fill(1);
        Return(array);
        Assert.All(array, value => Assert.Equal(unchecked((int)0xDDDDDDDD), value));
    }

    [Fact]
    public void Returned_Arrays_Of_References_Are_Cleared()
    {
        var array = (string[])Rent(typeof(string), 5003);
        array.AsSpan().Fill("x");
        Return(array);
        Assert.All(array, value => Assert.Null(value));
    }

    [Fact]
    public void Returning_An_Array_Twice_Throws()
    {
        var array = Rent(typeof(byte), 7001);
        Return(array);
        var error = Assert.Throws<InvalidOperationException>(() => Return(array));
        Assert.Contains("returned to the pool twice", error.Message);
    }

    [Fact]
    public void Renting_An_Array_Again_Clears_Its_Returned_Mark()
    {
        var first = Rent(typeof(long), 9001);
        Return(first);
        var again = Enumerable.Range(0, 64).Select(_ => Rent(typeof(long), 9001)).ToList();
        foreach (var array in again)
        {
            Return(array); // no false double-return, whether or not the pool handed 'first' back
        }
    }

    [Fact]
    public void Disposing_A_Pool_With_Leases_Out_Throws()
    {
        // Through reflection on the guarded copy: the pool and lease are boxed, so calls mutate the boxes.
        var poolType = s_guarded.Value.GetType("Patina.Runtime.BufferPool`1", throwOnError: true)!.MakeGenericType(typeof(int));
        var pool = Activator.CreateInstance(poolType, 2, 1)!;
        var lease = poolType.GetMethod("New", Type.EmptyTypes)!.Invoke(pool, null)!;
        Assert.NotNull(lease);

        var error = Assert.Throws<TargetInvocationException>(() => poolType.GetMethod("Dispose")!.Invoke(pool, null));
        var inner = Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Contains("1 lease(s) still out", inner.Message);
    }

    [Fact]
    public void Returned_Buffers_Are_Poisoned()
    {
        var poolType = s_guarded.Value.GetType("Patina.Runtime.BufferPool`1", throwOnError: true)!.MakeGenericType(typeof(byte));
        var leaseType = s_guarded.Value.GetType("Patina.Runtime.PooledArray`1", throwOnError: true)!.MakeGenericType(typeof(byte));
        var pool = Activator.CreateInstance(poolType, 1, 4)!;
        var lease = poolType.GetMethod("New", Type.EmptyTypes)!.Invoke(pool, null)!;
        var memory = (Memory<byte>)leaseType.GetProperty("Memory")!.GetValue(lease)!;
        leaseType.GetMethod("Dispose")!.Invoke(lease, null);
        Assert.All(memory.ToArray(), value => Assert.Equal(DebugGuards.PoisonByte, value));
    }

    [Fact]
    public void A_Copy_Of_A_Rented_Buffer_Returning_It_Again_Throws()
    {
        // Boxed through reflection: each box is a copy of the buffer, as 'var copy = buffer;' would make.
        var bufferType = s_guarded.Value.GetType("Patina.Runtime.PooledArray`1", throwOnError: true)!.MakeGenericType(typeof(byte));
        var original = bufferType.GetMethod("Rent")!.Invoke(null, new object[] { 6007, false })!;
        var copy = Activator.CreateInstance(bufferType)!;
        foreach (var field in bufferType.GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
        {
            field.SetValue(copy, field.GetValue(original));
        }

        bufferType.GetMethod("Dispose")!.Invoke(original, null);
        var error = Assert.Throws<TargetInvocationException>(() => bufferType.GetMethod("Dispose")!.Invoke(copy, null));
        Assert.Contains("returned to the pool twice", Assert.IsType<InvalidOperationException>(error.InnerException).Message);
    }
}
