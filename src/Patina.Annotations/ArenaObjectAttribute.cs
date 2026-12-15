using System;

namespace Patina;

/// <summary>
/// On a class or struct: its instances live in an arena's region. They are not owned (nothing releases them one by one;
/// the arena frees them all at once), so they may be copied and shared freely inside the region, but they must not
/// outlive it: storing one somewhere longer-lived, returning it past its region, or letting a lambda that may run later
/// capture it is PAT032. For a struct, the values that live in the region are pointers to it (<c>T*</c>).
/// </summary>
/// <remarks>
/// On a class, in a project that references Patina.Runtime, it implies Patina.Runtime's <c>[Recyclable]</c>: Patina's
/// generator writes the <c>arena.New&lt;T&gt;(args)</c> factories that run the class's constructor on a recycled object.
/// Such a class belongs in arenas, not in an <c>ObjectPool&lt;T&gt;</c> (PAT049).
/// <para/>
/// Where an object's region comes from: an allocator method whose return is <see cref="RegionOfAttribute"/> (an arena's
/// <c>NewObject&lt;T&gt;()</c>). Inside the type's own instance methods, <c>this</c> belongs to its caller's region.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class ArenaObjectAttribute : Attribute
{
}
