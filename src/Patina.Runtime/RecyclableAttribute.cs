using System;

namespace Patina.Runtime;

/// <summary>
/// A class whose objects come from an <see cref="Arena"/> or a <see cref="ObjectPool{T}"/> and are built by its real
/// constructors: Patina's generator (in the Patina.NET package) implements <see cref="IRecyclable{TSelf}"/> on the
/// <c>partial</c> class and writes, per constructor, <c>arena.New&lt;T&gt;(args)</c> and <c>pool.New(args)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Each factory takes an object from the allocator (a recycled one, or a new one while the allocator grows), sets every
/// instance field the class declares to <c>default</c> (<c>readonly</c> ones too), and then runs the constructor on it
/// through <c>[UnsafeAccessor]</c>: field initializers, <c>readonly</c> fields and constructor checks work as with
/// <c>new</c>, with no reflection and the cost of an ordinary call. Plain <c>new T(args)</c> still allocates on the GC heap.
/// </para>
/// <para>
/// A class that lives in arenas is better marked <c>[ArenaObject]</c>, which implies <c>[Recyclable]</c> and adds the region
/// checks; <c>[Recyclable]</c> alone is for classes reused through <see cref="ObjectPool{T}"/>.
/// </para>
/// <para>
/// A base class must be <c>[Recyclable]</c> (or an <c>[ArenaObject]</c> class) too (its fields are reset first, and its constructor runs through the
/// derived one), or declare no instance fields. A class that declares <c>IDisposable</c> gets a generated <c>Dispose</c>
/// that releases its <c>[Owns]</c> fields (if any) and then returns the object to the pool it came from; without
/// <c>IDisposable</c> it lives only in arenas, and Patina reports an <c>[Owns]</c> field there (PAT047), since an arena
/// never disposes anything. Patina reports a class it can't generate for (PAT036-PAT038) and a <c>NewObject</c> call
/// that skips the constructor (PAT039).
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class RecyclableAttribute : Attribute
{
}
