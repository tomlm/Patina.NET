using System;

namespace Patina;

/// <summary>
/// The instance method takes ownership of its receiver, as Rust's <c>self</c> or Swift's <c>consuming</c> do
/// (<c>Build()</c>, <c>Complete()</c>, <c>Close()</c>). At the call site the receiver must be owned (an owned local, a
/// temporary, or a field taken out with <c>Own.Take</c>); the variable is given away, and using it afterwards is reported
/// (PAT002/PAT003). Inside the method <c>this</c> is owned like an <c>[Owns]</c> parameter: release it, give it away, or
/// take its <c>[Owns]</c> fields out on every path (PAT001).
/// </summary>
/// <remarks>Named <c>[ConsumesThis]</c> before Patina 1.4.1.</remarks>
[AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class ConsumingAttribute : Attribute
{
}
