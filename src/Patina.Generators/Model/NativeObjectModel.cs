using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace Patina.Generation;

/// <summary>A member of a native object that its handle forwards, already rendered as C#.</summary>
/// <param name="Kind">"field", "property" or "method".</param>
/// <param name="Accessibility">"public" or "internal".</param>
/// <param name="Name">The member's name, escaped.</param>
/// <param name="Type">The field's or property's type, or the method's return type.</param>
/// <param name="IsReadOnly">A readonly field (forwarded as <c>ref readonly</c>).</param>
/// <param name="CanRead">A property with a getter the handle can call.</param>
/// <param name="CanWrite">A property with a setter the handle can call.</param>
/// <param name="Parameters">A method's parameter list, with modifiers and defaults.</param>
/// <param name="Arguments">A method's argument list, with ref/out/in.</param>
/// <param name="ReturnsVoid">A method that returns nothing.</param>
internal sealed record NativeMemberModel(
    string Kind,
    string Accessibility,
    string Name,
    string Type,
    bool IsReadOnly,
    bool CanRead,
    bool CanWrite,
    string Parameters,
    string Arguments,
    bool ReturnsVoid,
    int FixedSize = 0,
    string Attributes = "");

/// <summary>A constructor the factories run: its parameters as the factory declares them, and the arguments it passes on.</summary>
internal sealed record NativeConstructorModel(string Accessibility, string ArenaName, string Parameters, string Arguments, string AccessorParameters,
    string PoolName = "pool", string PoolParameters = "", bool IsImplicit = false);

/// <summary>Everything the generator writes for one <c>[NativeObject]</c> struct.</summary>
internal sealed record NativeObjectModel(
    string HintName,
    string? Namespace,
    string Accessibility,
    string Name,
    string FullName,
    string HandleName,
    bool IsReadOnly,
    bool IsRecord,
    bool DeclaresArenaObject,
    bool IsPoolable,
    EquatableArray<NativeMemberModel> Members,
    EquatableArray<NativeConstructorModel> Constructors,
    string Version);

/// <summary>
/// Turns a <c>[NativeObject]</c> struct into a <see cref="NativeObjectModel"/>. Shared by the generator and the
/// analyzer (PAT043-PAT045), so both agree on what gets generated.
/// </summary>
internal static class NativeObjectModelBuilder
{
    public const string AttributeMetadataName = "Patina.Runtime.Native.NativeObjectAttribute";

    /// <summary>The handle's own members: a forwarded member of the same name is left out.</summary>
    private static readonly HashSet<string> Reserved = new()
    {
        "IsNull", "Null", "Pointer", "Value", "Equals", "GetHashCode", "ToString", "GetType", "ThrowIfStale", "Dispose",
    };

    /// <summary>Whether <paramref name="type"/> carries <c>[NativeObject]</c>.</summary>
    public static bool IsNativeObject(ITypeSymbol? type)
        => type is INamedTypeSymbol named
           && named.OriginalDefinition.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == AttributeMetadataName);

    /// <summary>The handle type's name: <c>TreeNode</c> → <c>TreeNodeRef</c>.</summary>
    public static string HandleName(INamedTypeSymbol type) => type.Name + "Ref";

    public static NativeObjectModel? Build(INamedTypeSymbol type, Compilation compilation, List<GenerationProblem>? problems, CancellationToken cancellationToken)
    {
        if (!IsNativeObject(type))
        {
            return null;
        }

        var location = type.Locations.Length > 0 ? type.Locations[0] : Location.None;
        var reason = InvalidReason(type, compilation, out var notPartial);
        if (reason is not null)
        {
            var problem = new GenerationProblem(GenerationProblemKind.NativeObjectInvalidType, location, type.Name, reason);
            problems?.Add(notPartial ? problem.WithReason(GenerationProblem.NotPartial) : problem);
            return null;
        }

        var valid = true;
        var members = new List<NativeMemberModel>();
        foreach (var member in type.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (member.IsStatic || member.IsImplicitlyDeclared && member is not IFieldSymbol)
            {
                continue;
            }

            if (member is IFieldSymbol field)
            {
                // A field's type must be unmanaged. Before generation, another native object's handle is an error type,
                // which is fine: the generator writes it as a pointer-sized struct.
                if (field.Type.TypeKind != TypeKind.Error && !field.Type.IsUnmanagedType)
                {
                    var fieldName = field.AssociatedSymbol?.Name ?? field.Name;
                    problems?.Add(new GenerationProblem(GenerationProblemKind.NativeObjectManagedField, FieldLocation(field, location),
                        type.Name, fieldName, field.Type.ToDisplayString()));
                    valid = false;
                    continue;
                }

                if (IsNativeObject(field.Type) && !SymbolEqualityComparer.Default.Equals(field.Type, type))
                {
                    problems?.Add(new GenerationProblem(GenerationProblemKind.NativeObjectFieldByValue, FieldLocation(field, location),
                        field.AssociatedSymbol?.Name ?? field.Name, field.Type.Name, HandleName((INamedTypeSymbol)field.Type)));
                }

                if (field.IsImplicitlyDeclared || !Forwarded(field) || Reserved.Contains(field.Name))
                {
                    continue;
                }

                // A fixed-size buffer has no ref to hand out: the handle lends it as a span of its length.
                if (field.IsFixedSizeBuffer && field.Type is IPointerTypeSymbol buffer)
                {
                    members.Add(new NativeMemberModel("fixed", Accessibility(field), RecyclableModelBuilder.Escape(field.Name), TypeName(buffer.PointedAtType, compilation),
                        field.IsReadOnly || type.IsReadOnly, true, false, "", "", false, field.FixedSize));
                    continue;
                }

                members.Add(new NativeMemberModel("field", Accessibility(field), RecyclableModelBuilder.Escape(field.Name), TypeName(field.Type, compilation),
                    field.IsReadOnly || type.IsReadOnly, true, false, "", "", false));
                continue;
            }

            if (!Forwarded(member) || Reserved.Contains(member.Name))
            {
                continue;
            }

            switch (member)
            {
                case IPropertySymbol { IsIndexer: false, ReturnsByRef: false, ReturnsByRefReadonly: false } property:
                    var canRead = property.GetMethod is { } getter && Forwarded(getter);
                    var canWrite = property.SetMethod is { IsInitOnly: false } setter && Forwarded(setter);
                    if (canRead || canWrite)
                    {
                        members.Add(new NativeMemberModel("property", Accessibility(property), RecyclableModelBuilder.Escape(property.Name),
                            TypeName(property.Type, compilation), false, canRead, canWrite, "", "", false));
                    }

                    break;

                case IMethodSymbol { MethodKind: MethodKind.Ordinary, IsGenericMethod: false, ReturnsByRef: false, ReturnsByRefReadonly: false } method:
                    // The forwarder carries the method's ownership attributes ([Consuming], [NoGC], [return: Owned], and its
                    // parameters'), so callers through the handle, in this assembly or another, see them.
                    members.Add(new NativeMemberModel("method", Accessibility(method), RecyclableModelBuilder.Escape(method.Name),
                        method.ReturnsVoid ? "void" : TypeName(method.ReturnType, compilation), false, false, false,
                        string.Join(", ", method.Parameters.Select(p => PatinaAttributes(p.GetAttributes(), "") + ParameterDeclaration(p, compilation))),
                        string.Join(", ", method.Parameters.Select(Argument)),
                        method.ReturnsVoid,
                        Attributes: (PatinaAttributes(method.GetAttributes(), "") + PatinaAttributes(method.GetReturnTypeAttributes(), "return: ")).TrimEnd()));
                    break;
            }
        }

        if (!valid)
        {
            return null;
        }

        var handle = HandleName(type);
        var constructors = new List<NativeConstructorModel>();
        // A parameterless constructor gets Construct and the pool's New, but no arena.New<T>() extension: that is the
        // arena's own method. The implicit one gets factories only when there is no other constructor, so a struct
        // written with only fields still has a handle.
        var others = type.InstanceConstructors.Any(c => c.Parameters.Length > 0 && !c.IsImplicitlyDeclared);
        foreach (var constructor in type.InstanceConstructors)
        {
            if (constructor.DeclaredAccessibility is not (Microsoft.CodeAnalysis.Accessibility.Public or Microsoft.CodeAnalysis.Accessibility.Internal)
                || (constructor.IsImplicitlyDeclared && others))
            {
                continue;
            }

            // The factories' own parameter, named so it can't collide with the constructor's.
            var arenaName = "arena";
            while (constructor.Parameters.Any(p => p.Name == arenaName))
            {
                arenaName = "_" + arenaName;
            }

            var poolName = "pool";
            while (constructor.Parameters.Any(p => p.Name == poolName))
            {
                poolName = "_" + poolName;
            }

            var parameters = constructor.Parameters.Select(p =>
            {
                // The constructor's own Patina attributes come along ([Owns]: the factory takes ownership as it does). Without
                // any, a handle the constructor may keep lives in the arena too: it must outlive the new object.
                var own = ConstructorParameterAttributes(p);
                var keeps = p.RefKind == RefKind.None && (p.Type.Name == handle || IsHandleOfNativeObject(p.Type));
                return (own.Length > 0 ? own : keeps ? "[global::Patina.StoredIn(\"" + arenaName + "\")] " : "") + ParameterDeclaration(p, compilation);
            });
            constructors.Add(new NativeConstructorModel(
                constructor.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public ? "public" : "internal",
                arenaName,
                string.Join(", ", parameters),
                string.Join(", ", constructor.Parameters.Select(Argument)),
                string.Join(", ", constructor.Parameters.Select(p => RecyclableModelBuilder.Modifiers(p) + TypeName(p.Type, compilation) + " " + RecyclableModelBuilder.Escape(p.Name))),
                poolName,
                string.Join(", ", constructor.Parameters.Select(p => ConstructorParameterAttributes(p) + ParameterDeclaration(p, compilation))),
                constructor.IsImplicitlyDeclared));
        }

        var ns = type.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() : null;
        return new NativeObjectModel(
            HintName: (ns is null ? "" : ns + ".") + type.Name + ".NativeObject.g.cs",
            Namespace: ns,
            Accessibility: type.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public ? "public" : "internal",
            Name: type.Name,
            FullName: type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            HandleName: handle,
            IsReadOnly: type.IsReadOnly,
            IsRecord: type.IsRecord,
            DeclaresArenaObject: type.GetAttributes().Any(a => a.AttributeClass is { Name: "ArenaObjectAttribute", ContainingNamespace: { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true } }),
            // ': IDisposable' in its own declaration: poolable, as a [Recyclable] class that declares it is.
            IsPoolable: type.Interfaces.Any(i => i is { Name: "IDisposable", Arity: 0, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }),
            Members: new EquatableArray<NativeMemberModel>(members.ToArray()),
            Constructors: new EquatableArray<NativeConstructorModel>(constructors.ToArray()),
            Version: typeof(NativeObjectModelBuilder).Assembly.GetName().Version?.ToString() ?? "0.0.0.0");
    }

    /// <param name="notPartial">Set when the reason is that the struct isn't partial: a code fix can add it.</param>
    private static string? InvalidReason(INamedTypeSymbol type, Compilation compilation, out bool notPartial)
    {
        notPartial = false;
        if (type.TypeKind != TypeKind.Struct)
        {
            return "it isn't a struct; a native object is a struct in native memory, used through its handle";
        }

        if (!DisposeModelBuilder.IsPartial(type))
        {
            notPartial = true;
            return "it isn't partial; the generator adds the 'Self' property and the INativeObject marker to it";
        }

        if (type.ContainingType is not null)
        {
            return "it is nested in another type; declare it at namespace level";
        }

        if (type.IsGenericType)
        {
            return "it is generic, which the generator doesn't support yet";
        }

        if (type.IsRefLikeType)
        {
            return "it is a ref struct, which can't live in native memory";
        }

        if (compilation.Options is Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions { AllowUnsafe: false })
        {
            return "the generated handle holds a pointer: set <AllowUnsafeBlocks>true</AllowUnsafeBlocks> in the project";
        }

        var handle = HandleName(type);
        var existing = type.ContainingNamespace.GetTypeMembers(handle).FirstOrDefault(t => !DisposeModelBuilder.IsPatinaGenerated(t));
        if (existing is not null)
        {
            return $"'{handle}', the name of its handle, is already declared";
        }

        return null;
    }

    private static bool IsHandleOfNativeObject(ITypeSymbol type)
        => type is INamedTypeSymbol { Name.Length: > 3 } named && named.Name.EndsWith("Ref", System.StringComparison.Ordinal)
           && named.ContainingNamespace?.GetTypeMembers(named.Name.Substring(0, named.Name.Length - 3)).Any(IsNativeObject) == true;

    /// <summary>A public or internal member: what the handle, in the same assembly, can forward.</summary>
    private static bool Forwarded(ISymbol member)
        => member.DeclaredAccessibility is Microsoft.CodeAnalysis.Accessibility.Public or Microsoft.CodeAnalysis.Accessibility.Internal
                                       or Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal;

    private static string Accessibility(ISymbol member)
        => member.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public ? "public" : "internal";

    /// <summary>
    /// A type as the generated file names it, fully qualified. A handle that isn't generated yet ('H1Ref', an error type
    /// here) is named by the one [NativeObject] struct it belongs to, since the generated file has none of the source's usings.
    /// </summary>
    private static string TypeName(ITypeSymbol type, Compilation compilation)
    {
        if (type.TypeKind != TypeKind.Error)
        {
            return type.ToDisplayString(RecyclableModelBuilder.TypeFormat);
        }

        if (type.Name.Length > 3 && type.Name.EndsWith("Ref", System.StringComparison.Ordinal))
        {
            var target = type.Name.Substring(0, type.Name.Length - 3);
            var owners = compilation.GetSymbolsWithName(target, SymbolFilter.Type).OfType<INamedTypeSymbol>().Where(IsNativeObject).Take(2).ToList();
            if (owners.Count == 1 && owners[0] is { ContainingType: null } owner)
            {
                return owner.ContainingNamespace is { IsGlobalNamespace: false } ns ? $"global::{ns.ToDisplayString()}.{type.Name}" : $"global::{type.Name}";
            }
        }

        return type.Name;
    }

    private static string ParameterDeclaration(IParameterSymbol parameter, Compilation compilation)
    {
        var text = RecyclableModelBuilder.Modifiers(parameter) + TypeName(parameter.Type, compilation) + " " + RecyclableModelBuilder.Escape(parameter.Name);
        return RecyclableModelBuilder.DefaultValue(parameter) is { } value ? text + " = " + value : text;
    }

    private static string Argument(IParameterSymbol parameter)
        => parameter.RefKind switch
           {
               RefKind.Ref => "ref ",
               RefKind.Out => "out ",
               RefKind.In or RefKind.RefReadOnlyParameter => "in ",
               _ => "",
           } + RecyclableModelBuilder.Escape(parameter.Name);

    /// <summary>The Patina attributes in <paramref name="attributes"/>, rendered for a declaration (with an optional target).</summary>
    /// <summary>
    /// A constructor parameter's Patina attributes as a factory restates them. A bare <c>[StoredIn]</c> says the new object
    /// keeps the argument; on a factory that is the allocator's region, which the factory states itself.
    /// </summary>
    internal static string ConstructorParameterAttributes(IParameterSymbol parameter)
        => PatinaAttributes(
            parameter.GetAttributes().Where(a => !(a.AttributeClass?.Name == "StoredInAttribute" && a.ConstructorArguments.IsEmpty)),
            "");

    internal static string PatinaAttributes(IEnumerable<AttributeData> attributes, string target)
    {
        var rendered = new List<string>();
        foreach (var attribute in attributes)
        {
            if (attribute.AttributeClass is not { ContainingNamespace: { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true } } attributeClass)
            {
                continue;
            }

            var name = attributeClass.Name.EndsWith("Attribute", System.StringComparison.Ordinal)
                ? attributeClass.Name.Substring(0, attributeClass.Name.Length - "Attribute".Length)
                : attributeClass.Name;
            var arguments = attribute.ConstructorArguments.Select(Literal)
                .Concat(attribute.NamedArguments.Select(a => a.Key + " = " + Literal(a.Value)))
                .ToArray();
            rendered.Add("[" + target + "global::Patina." + name + (arguments.Length == 0 ? "" : "(" + string.Join(", ", arguments) + ")") + "] ");
        }

        return string.Concat(rendered);

        static string Literal(TypedConstant constant)
            => constant.Value switch
            {
                null => "null",
                string text => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text, quote: true),
                bool flag => flag ? "true" : "false",
                _ => Microsoft.CodeAnalysis.CSharp.TypedConstantExtensions.ToCSharpString(constant),
            };
    }

    private static Location FieldLocation(IFieldSymbol field, Location fallback)
        => (field.AssociatedSymbol ?? field).Locations.FirstOrDefault(l => l.IsInSource) ?? fallback;
}
