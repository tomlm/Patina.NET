using System;

namespace Patina;

/// <summary>
/// The instance method returns its own receiver on every path (<c>return this;</c>), as a fluent builder's
/// <c>Url(...)</c> does. The result has the receiver's ownership: called on an owned temporary
/// (<c>new Builder().Url("x")</c>) it is that owned value, so the obligation to release it moves to the result;
/// called on a variable or a borrow (<c>b.Url("x")</c>) it is a borrow of the same object, not a new owner.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class ReturnsThisAttribute : Attribute
{
}
