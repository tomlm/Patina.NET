using System;

namespace Patina;

/// <summary>
/// On the return value of an instance method (<c>[return: AllocatedFrom]</c>): the caller owns the returned value,
/// and it was allocated from the instance the method is called on, its allocator (a pool's <c>New()</c>). The value
/// must be released before that instance is released, and must not escape anywhere that could outlive it (PAT025).
/// Implies <c>[return: Owned]</c>.
/// </summary>
[AttributeUsage(AttributeTargets.ReturnValue, Inherited = true, AllowMultiple = false)]
public sealed class AllocatedFromAttribute : Attribute
{
}
