namespace Patina.Generation;

/// <summary>One instance field a <c>[Recyclable]</c> type declares, reset to <c>default</c> before each construction.</summary>
/// <param name="Name">The name to assign through (<c>self.Name = default!</c>), escaped; unused when <paramref name="UseAccessor"/>.</param>
/// <param name="MetadataName">The field's name in metadata, for the <c>UnsafeAccessorKind.Field</c> accessor.</param>
/// <param name="UseAccessor">
/// Reset through a <c>ref</c>-returning field accessor: a <c>readonly</c> field, or one C# can't name (an auto-property's
/// backing field, a field-like event's).
/// </param>
internal sealed record RecyclableFieldModel(string Name, string MetadataName, string Type, bool UseAccessor);

/// <summary>One constructor parameter, as the factories and the <c>.ctor</c> accessor declare and pass it.</summary>
/// <param name="Modifiers">What precedes the type in a declaration: <c>scoped</c>, <c>ref</c>, <c>out</c>, <c>in</c>, <c>params</c>.</param>
/// <param name="ArgumentModifier">What precedes the name in a call: <c>ref</c>, <c>out</c>, <c>in</c>, or nothing.</param>
/// <param name="Default">The default value's C# text, or null when the parameter has none.</param>
/// <param name="MayHoldReferences">Not an unmanaged type: an argument may be an arena object the constructor keeps.</param>
/// <param name="Attributes">The constructor parameter's Patina attributes (<c>[Owns]</c>, <c>[Borrowed]</c>, ...), rendered for the factory's.</param>
internal sealed record RecyclableParameterModel(string Name, string Type, string Modifiers, string ArgumentModifier, string? Default, bool MayHoldReferences, string Attributes);

/// <summary>One constructor the factories run: <c>public</c> or <c>internal</c> (the factories' accessibility).</summary>
internal sealed record RecyclableConstructorModel(string Accessibility, EquatableArray<RecyclableParameterModel> Parameters);

/// <summary>Everything the emitter needs for one <c>[Recyclable]</c> type. Strings and arrays only, so it is cache-friendly.</summary>
/// <param name="FullName">The type as code outside it names it: <c>global::Demo.Node&lt;T&gt;</c>.</param>
/// <param name="ShortName">The type's name without type parameters, for messages: <c>Node</c>.</param>
/// <param name="HelperName">The prefix of the top-level classes: <c>Node</c>, or <c>Outer_Node</c> for a nested type (<c>Outer__Node</c> when a top-level <c>Outer_Node</c> exists).</param>
/// <param name="TypeParameters">The type parameters of the type and its containing types, outermost first.</param>
/// <param name="ConstraintClauses">Their <c>where</c> clauses, each starting with a space.</param>
/// <param name="Accessibility">The top-level classes' accessibility: <c>public</c>, or <c>internal</c> for a type not visible outside its assembly.</param>
/// <param name="RecyclingClass">The nested class with the accessors, the reset and the stamp: <c>__PatinaRecycling_Node</c>.</param>
/// <param name="BaseFullName">The nearest <c>[Recyclable]</c> base class, or null when this type is the first.</param>
/// <param name="BaseRecyclingClass">That base's nested class, as this type names it.</param>
/// <param name="ResetDisposedFlag">The type has a generated <c>Dispose</c>, whose flag must be cleared for the next user.</param>
/// <param name="DisposedFlagIsObject">That flag is a record class's flag object: a reused object gets a new one.</param>
/// <param name="ReregisterFinalizer">The generated Dispose suppresses a finalizer (native memory): a reused object that was disposed registers it again.</param>
/// <param name="EmitThrowIfStale">This type is the first <c>[Recyclable]</c> class and declares no <c>ThrowIfStale</c> itself.</param>
/// <param name="IsUnsafe">A field or parameter is a pointer: the generated code needs an unsafe context.</param>
internal sealed record RecyclableTypeModel(
    string HintName,
    string? Namespace,
    EquatableArray<ContainerModel> Containers,
    string Keyword,
    string Name,
    string FullName,
    string ShortName,
    string HelperName,
    EquatableArray<string> TypeParameters,
    string ConstraintClauses,
    string Accessibility,
    bool IsSealed,
    string RecyclingClass,
    string? BaseFullName,
    string? BaseRecyclingClass,
    EquatableArray<RecyclableFieldModel> Fields,
    bool ResetDisposedFlag,
    bool DisposedFlagIsObject,
    bool ReregisterFinalizer,
    bool EmitThrowIfStale,
    EquatableArray<RecyclableConstructorModel> Constructors,
    bool IsUnsafe,
    string Version)
{
    public bool IsGeneric => TypeParameters.Length > 0;
}
