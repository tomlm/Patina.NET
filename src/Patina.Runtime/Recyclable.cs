using System.Threading;

namespace Patina.Runtime;

/// <summary>
/// A class whose objects an allocator can hand out again: an <see cref="Arena"/> (<see cref="Arena.NewObject{T}"/>)
/// or an <see cref="InstancePool{T}"/> (<see cref="InstancePool{T}.NewObject"/>). The Keen# compiler implements it on an
/// owned <c>.ks</c> class allocated with <c>new(arena) C(...)</c> or <c>new(pool) C(...)</c>; C# code implements it by hand.
/// </summary>
/// <remarks>
/// <para>
/// The allocator creates objects with <see cref="CreateBlank"/> only while it grows, and hands each one out again after
/// an arena's <see cref="Arena.Reset"/> or once a pool object is returned. Whoever takes an object sets every field
/// before using it (the Keen# compiler lowers <c>new C(args)</c> from an allocator to "take an object, then run the
/// constructor body on it", resetting the fields the source constructor leaves alone), so a reused object behaves like
/// a new one.
/// </para>
/// <para>
/// <see cref="Home"/> is where a pool object goes back when it drops; only <see cref="InstancePool{T}"/> reads and writes
/// it. A class only ever allocated from an arena can implement it as an auto-property, or as one that stores nothing.
/// </para>
/// </remarks>
/// <typeparam name="TSelf">The class itself.</typeparam>
public interface IRecyclable<TSelf>
    where TSelf : class, IRecyclable<TSelf>
{
    /// <summary>A blank object for the allocator to hold. Its fields are set each time it is handed out.</summary>
    static abstract TSelf CreateBlank();

    /// <summary>
    /// The pool the object goes back to when it drops: set by an <see cref="InstancePool{T}"/> when it hands the object
    /// out, cleared when the object is returned. Null for an object that didn't come from a pool. Only the pool reads it.
    /// </summary>
    object? Home { get; set; }
}

/// <summary>
/// The parameter of the blank constructor behind <see cref="IRecyclable{TSelf}.CreateBlank"/>: it tells that constructor
/// apart from the class's own, so a blank object is created without running any constructor of the source.
/// </summary>
public readonly struct RecycleTag
{
}

/// <summary>The slot each class gets in an arena's table of object lists: one number per class, process-wide.</summary>
internal static class ArenaObjectSlot
{
    private static int s_next = -1;

    public static int Next() => Interlocked.Increment(ref s_next);
}

/// <summary>The slot of <typeparamref name="T"/>'s object list in every arena.</summary>
internal static class ArenaObjectSlot<T>
{
    public static readonly int Index = ArenaObjectSlot.Next();
}
