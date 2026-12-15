using System.ComponentModel;

namespace Patina.Runtime.CompilerServices;

/// <summary>
/// For compilers, not for code: the parameter of the blank constructor behind
/// <see cref="IRecyclable{TSelf}.CreateBlank"/> in the classes the Keen# compiler lowers. It tells that constructor apart
/// from the class's own, so a blank object is created without running any constructor of the source.
/// <see cref="RecyclableAttribute"/>'s generated code doesn't need it: it creates blank objects with
/// <c>RuntimeHelpers.GetUninitializedObject</c>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct RecycleTag
{
}
