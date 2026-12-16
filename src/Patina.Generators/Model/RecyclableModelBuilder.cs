using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Patina.Generation;

/// <summary>
/// Turns a <c>[Recyclable]</c> class into a <see cref="RecyclableTypeModel"/>. Shared by the generator (which uses the
/// model) and the analyzer (which reports the problems, PAT036-PAT038), so both agree on what gets generated.
/// </summary>
internal static class RecyclableModelBuilder
{
    public const string AttributeMetadataName = "Patina.Runtime.RecyclableAttribute";

    /// <summary><c>[ArenaObject]</c>, which on a class implies <c>[Recyclable]</c>.</summary>
    public const string ArenaObjectMetadataName = "Patina.ArenaObjectAttribute";

    internal static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>
    /// Whether <paramref name="type"/> gets the recycling plumbing: it carries <c>[Recyclable]</c>, or it is a class
    /// marked <c>[ArenaObject]</c> (see <see cref="IsArenaObjectClass"/>).
    /// </summary>
    public static bool IsRecyclable(ITypeSymbol? type)
        => type is INamedTypeSymbol named && (HasRecyclableAttribute(named) || IsArenaObjectClass(named));

    /// <summary>Whether <paramref name="type"/> carries <c>[Recyclable]</c> itself.</summary>
    public static bool HasRecyclableAttribute(INamedTypeSymbol type)
        => FindRecyclableAttribute(type) is not null;

    /// <summary>The <c>[Recyclable]</c> on <paramref name="type"/>, if it has one.</summary>
    public static AttributeData? FindRecyclableAttribute(INamedTypeSymbol type)
    {
        foreach (var attribute in type.OriginalDefinition.GetAttributes())
        {
            if (attribute.AttributeClass is { Name: "RecyclableAttribute", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true } } })
            {
                return attribute;
            }
        }

        return null;
    }

    /// <summary>
    /// A class marked <c>[ArenaObject]</c>, in an assembly that references Patina.Runtime (the plumbing is built on
    /// it): it lives in arenas, so it is recyclable as if it were also marked <c>[Recyclable]</c>. An <c>[ArenaObject]</c>
    /// struct (a native arena object) is not.
    /// </summary>
    public static bool IsArenaObjectClass(INamedTypeSymbol type)
    {
        var definition = type.OriginalDefinition;
        if (definition.TypeKind != TypeKind.Class)
        {
            return false;
        }

        foreach (var attribute in definition.GetAttributes())
        {
            if (attribute.AttributeClass is { Name: "ArenaObjectAttribute", ContainingNamespace: { Name: "Patina", ContainingNamespace.IsGlobalNamespace: true } })
            {
                return ReferencesRuntime(definition.ContainingAssembly);
            }
        }

        return false;
    }

    private static bool ReferencesRuntime(IAssemblySymbol? assembly)
    {
        if (assembly is null)
        {
            return false;
        }

        if (assembly.Name == "Patina.Runtime")
        {
            return true;
        }

        foreach (var module in assembly.Modules)
        {
            foreach (var reference in module.ReferencedAssemblies)
            {
                if (reference.Name == "Patina.Runtime")
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The constructors the generated factories run: public, internal and protected internal ones, plus the implicit
    /// parameterless one, but not a record's copy constructor.
    /// </summary>
    public static IEnumerable<IMethodSymbol> FactoryConstructors(INamedTypeSymbol type)
        => type.InstanceConstructors.Where(c =>
            c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal
            && !(c.IsImplicitlyDeclared && type.IsRecord && c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, type)));

    public static RecyclableTypeModel? Build(INamedTypeSymbol type, Compilation compilation, List<GenerationProblem>? problems, CancellationToken cancellationToken)
    {
        if (!IsRecyclable(type))
        {
            return null;
        }

        var location = type.Locations.FirstOrDefault() ?? Location.None;
        var asked = HasRecyclableAttribute(type) ? "[Recyclable]" : "[ArenaObject]";   // what the messages name
        if (InvalidReason(type, compilation, out var notPartial) is { } reason)
        {
            var problem = new GenerationProblem(GenerationProblemKind.RecyclableInvalidType, location, asked, type.Name, reason);
            problems?.Add(notPartial ? problem.WithReason(GenerationProblem.NotPartial) : problem);
            return null;
        }

        // The base: the nearest [Recyclable] ancestor resets its own fields; every class in between (or every ancestor,
        // when there is none) must declare none, or a recycled object would keep the last user's values in them.
        INamedTypeSymbol? recyclableBase = null;
        for (var current = type.BaseType; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            if (IsRecyclable(current))
            {
                recyclableBase = current;
                break;
            }

            if (current.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(IsResettable) is not null)
            {
                problems?.Add(new GenerationProblem(GenerationProblemKind.RecyclableBaseHasFields, location, asked, type.Name, current.Name));
                return null;
            }
        }

        var constructors = FactoryConstructors(type).ToList();
        if (constructors.Count == 0)
        {
            problems?.Add(new GenerationProblem(GenerationProblemKind.RecyclableNoConstructor, location, asked, type.Name));
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var isUnsafe = false;
        var fields = new List<RecyclableFieldModel>();
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (!IsResettable(field))
            {
                continue;
            }

            isUnsafe |= IsPointer(field.Type);
            var useAccessor = field.IsReadOnly || field.AssociatedSymbol is not null || !field.CanBeReferencedByName;
            fields.Add(new RecyclableFieldModel(Escape(field.Name), field.MetadataName, field.Type.ToDisplayString(TypeFormat), useAccessor));
        }

        var constructorModels = new List<RecyclableConstructorModel>();
        foreach (var constructor in constructors)
        {
            var parameters = new List<RecyclableParameterModel>();
            foreach (var parameter in constructor.Parameters)
            {
                isUnsafe |= IsPointer(parameter.Type);
                parameters.Add(new RecyclableParameterModel(
                    Escape(parameter.Name),
                    parameter.Type.ToDisplayString(TypeFormat),
                    Modifiers(parameter),
                    parameter.RefKind switch
                    {
                        RefKind.Ref => "ref ",
                        RefKind.Out => "out ",
                        RefKind.None => "",
                        _ => "in ",
                    },
                    DefaultValue(parameter),
                    !parameter.Type.IsUnmanagedType,
                    NativeObjectModelBuilder.ConstructorParameterAttributes(parameter)));
            }

            constructorModels.Add(new RecyclableConstructorModel(
                constructor.DeclaredAccessibility == Accessibility.Public ? "public" : "internal",
                new EquatableArray<RecyclableParameterModel>(parameters.ToArray())));
        }

        var containers = new List<ContainerModel>();
        var typeParameters = new List<ITypeParameterSymbol>();
        var names = new List<string>();
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (!SymbolEqualityComparer.Default.Equals(current, type))
            {
                containers.Insert(0, new ContainerModel(DisposeModelBuilder.Keyword(current), DisposeModelBuilder.NameWithTypeParameters(current)));
            }

            typeParameters.InsertRange(0, current.TypeParameters);
            names.Insert(0, current.Name);
        }

        var isPublic = true;
        for (var current = type; current is not null; current = current.ContainingType)
        {
            isPublic &= current.DeclaredAccessibility == Accessibility.Public;
        }

        var dispose = DisposeModelBuilder.Build(type, compilation, problems: null, cancellationToken);
        return new RecyclableTypeModel(
            HintName: DisposeModelBuilder.HintName(type, ".Recyclable.g.cs"),
            Namespace: type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null,
            Containers: new EquatableArray<ContainerModel>(containers.ToArray()),
            Keyword: DisposeModelBuilder.Keyword(type),
            Name: DisposeModelBuilder.NameWithTypeParameters(type),
            FullName: type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ShortName: type.Name,
            HelperName: HelperName(type, names),
            TypeParameters: new EquatableArray<string>(typeParameters.Select(t => t.Name).ToArray()),
            ConstraintClauses: string.Concat(typeParameters.Select(Constraints)),
            Accessibility: isPublic ? "public" : "internal",
            IsSealed: type.IsSealed,
            RecyclingClass: RecyclingClassName(type),
            BaseFullName: recyclableBase?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            BaseRecyclingClass: recyclableBase is null ? null : recyclableBase.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "." + RecyclingClassName(recyclableBase),
            Fields: new EquatableArray<RecyclableFieldModel>(fields.ToArray()),
            ResetDisposedFlag: dispose is { HasFlag: true },
            DisposedFlagIsObject: dispose is { HasFlag: true, IsRecordClass: true },
            ReregisterFinalizer: dispose is { HasFlag: true, HasFinalizer: true },
            EmitThrowIfStale: recyclableBase is null && !type.GetMembers("ThrowIfStale").Any(m => !DisposeModelBuilder.IsPatinaGenerated(m)),
            Constructors: new EquatableArray<RecyclableConstructorModel>(constructorModels.ToArray()),
            IsUnsafe: isUnsafe,
            Version: typeof(RecyclableModelBuilder).Assembly.GetName().Version?.ToString() ?? "0.0.0.0");
    }

    /// <summary>
    /// The prefix of the top-level classes: the type's name, its containing types' names before it joined by '_'
    /// (<c>Outer_Node</c>). Code names these classes (<c>NodeRecycling.Construct</c>), so they keep that form; only when
    /// a top-level type of the joined name exists, which would get the same classes, does a nested type use '__'.
    /// </summary>
    private static string HelperName(INamedTypeSymbol type, List<string> names)
    {
        var joined = string.Join("_", names);
        return names.Count > 1 && type.ContainingNamespace.GetTypeMembers(joined).Length > 0
            ? string.Join("__", names)
            : joined;
    }

    /// <summary>Why the generator can't take <paramref name="type"/> (PAT036), or null when it can.</summary>
    /// <param name="notPartial">Set when the reason is that the type, or a type it is nested in, isn't partial: a code fix can add it.</param>
    private static string? InvalidReason(INamedTypeSymbol type, Compilation compilation, out bool notPartial)
    {
        notPartial = false;
        if (type.TypeKind == TypeKind.Struct)
        {
            return type.IsRefLikeType
                ? "is a ref struct; only classes are recycled (a ref struct can't live in an arena or a pool)"
                : "is a struct; only classes are recycled (a struct is copied, never handed out again)";
        }

        if (type.TypeKind != TypeKind.Class)
        {
            return "is not a class";
        }

        if (type.IsStatic)
        {
            return "is static";
        }

        if (type.IsAbstract)
        {
            return "is abstract; an allocator can't create an object of it (mark the concrete classes [Recyclable])";
        }

        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (!DisposeModelBuilder.IsPartial(current))
            {
                notPartial = true;
                return SymbolEqualityComparer.Default.Equals(current, type)
                    ? "is not partial; declare it 'partial' so the generator can add the factories"
                    : $"is nested in '{current.Name}', which is not partial; declare it 'partial'";
            }

            if (current.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal)
            {
                return SymbolEqualityComparer.Default.Equals(current, type)
                    ? "is private or protected; the generated factories are top-level classes, so it must be public or internal"
                    : $"is nested in '{current.Name}', which is private or protected; the generated factories are top-level classes";
            }

            if (current.IsFileLocal)
            {
                return "is a file-local type; the generated factories are in another file";
            }
        }

        var unsafeAccessor = compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.UnsafeAccessorAttribute");
        if (unsafeAccessor is null)
        {
            return "needs .NET 8 or later: the generated code runs the constructor through [UnsafeAccessor]";
        }

        var isGeneric = false;
        for (var current = type; current is not null; current = current.ContainingType)
        {
            isGeneric |= current.IsGenericType;
        }

        if (isGeneric && unsafeAccessor.ContainingAssembly.Identity.Version.Major < 9)
        {
            return "is generic, and before .NET 9 [UnsafeAccessor] can't reach a generic class's constructor; target .NET 9 or later, or make it non-generic";
        }

        if (compilation.GetTypeByMetadataName("Patina.Runtime.IRecyclable`1") is null)
        {
            return "needs Patina.Runtime (IRecyclable<T>, Arena, ObjectPool<T>)";
        }

        // A factory runs a constructor, never an object initializer: a required member is set only by a constructor that says so.
        var required = type.GetMembers().FirstOrDefault(m => m is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true });
        if (required is not null
            && FactoryConstructors(type).Any(c => !c.GetAttributes().Any(a => a.AttributeClass is { Name: "SetsRequiredMembersAttribute" })))
        {
            return $"has a member that the generated factories can't set: '{required.Name}' is required, and a factory runs a constructor, never an object initializer; set it in the constructors and mark them [SetsRequiredMembers], or drop 'required'";
        }

        return null;
    }

    /// <summary>An instance field the type declares, not one Patina generated (the analyzer sees generated code).</summary>
    private static bool IsResettable(IFieldSymbol field)
        => !field.IsStatic && !field.IsConst
           && !DisposeModelBuilder.IsPatinaGenerated(field)
           && !(field.AssociatedSymbol is { } associated && DisposeModelBuilder.IsPatinaGenerated(associated));

    /// <summary>The nested class a type's generated code lives in, named after the type so a derived class's doesn't hide it.</summary>
    private static string RecyclingClassName(INamedTypeSymbol type) => "__PatinaRecycling_" + type.Name;

    internal static string Escape(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static bool IsPointer(ITypeSymbol type)
        => type switch
        {
            IPointerTypeSymbol or IFunctionPointerTypeSymbol => true,
            IArrayTypeSymbol array => IsPointer(array.ElementType),
            _ => false,
        };

    internal static string Modifiers(IParameterSymbol parameter)
    {
        var scoped = parameter.ScopedKind != ScopedKind.None && !(parameter.RefKind == RefKind.Out) ? "scoped " : "";
        var refKind = parameter.RefKind switch
        {
            RefKind.Ref => "ref ",
            RefKind.Out => "out ",
            RefKind.In => "in ",
            RefKind.None => "",
            _ => "ref readonly ",
        };

        return scoped + refKind + (parameter.IsParams ? "params " : "");
    }

    /// <summary>The <c>where</c> clause of a type parameter (with a leading space), or nothing when it has no constraints.</summary>
    private static string Constraints(ITypeParameterSymbol parameter)
    {
        var parts = new List<string>();
        if (parameter.HasReferenceTypeConstraint)
        {
            parts.Add(parameter.ReferenceTypeConstraintNullableAnnotation == NullableAnnotation.Annotated ? "class?" : "class");
        }
        else if (parameter.HasUnmanagedTypeConstraint)
        {
            parts.Add("unmanaged");
        }
        else if (parameter.HasValueTypeConstraint)
        {
            parts.Add("struct");
        }
        else if (parameter.HasNotNullConstraint)
        {
            parts.Add("notnull");
        }

        parts.AddRange(parameter.ConstraintTypes.Select(t => t.ToDisplayString(TypeFormat)));
        if (parameter.HasConstructorConstraint)
        {
            parts.Add("new()");
        }

        return parts.Count == 0 ? "" : $" where {parameter.Name} : {string.Join(", ", parts)}";
    }

    /// <summary>A parameter's default value as C# text, or null when it has none.</summary>
    internal static string? DefaultValue(IParameterSymbol parameter)
    {
        if (!parameter.HasExplicitDefaultValue)
        {
            return null;
        }

        var type = parameter.Type;
        var value = parameter.ExplicitDefaultValue;
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            if (value is null)
            {
                return "null";
            }

            type = nullable.TypeArguments[0];
        }

        if (value is null)
        {
            return type.IsReferenceType ? "null" : "default";
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            return $"({type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({Literal(value)})";
        }

        return Literal(value);
    }

    private static string Literal(object value)
        => value switch
        {
            string text => SymbolDisplay.FormatLiteral(text, quote: true),
            char c => SymbolDisplay.FormatLiteral(c, quote: true),
            bool b => b ? "true" : "false",
            float f when float.IsNaN(f) => "global::System.Single.NaN",
            float f when float.IsPositiveInfinity(f) => "global::System.Single.PositiveInfinity",
            float f when float.IsNegativeInfinity(f) => "global::System.Single.NegativeInfinity",
            float f => f.ToString("R", CultureInfo.InvariantCulture) + "F",
            double d when double.IsNaN(d) => "global::System.Double.NaN",
            double d when double.IsPositiveInfinity(d) => "global::System.Double.PositiveInfinity",
            double d when double.IsNegativeInfinity(d) => "global::System.Double.NegativeInfinity",
            double d => d.ToString("R", CultureInfo.InvariantCulture) + "D",
            decimal m => m.ToString(CultureInfo.InvariantCulture) + "M",
            long l => l.ToString(CultureInfo.InvariantCulture) + "L",
            ulong u => u.ToString(CultureInfo.InvariantCulture) + "UL",
            uint u => u.ToString(CultureInfo.InvariantCulture) + "U",
            int i => i.ToString(CultureInfo.InvariantCulture),
            byte or sbyte or short or ushort => $"({TypeKeyword(value)})({Convert.ToString(value, CultureInfo.InvariantCulture)})",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "default",
        };

    private static string TypeKeyword(object value)
        => value switch
        {
            byte => "byte",
            sbyte => "sbyte",
            short => "short",
            _ => "ushort",
        };
}
