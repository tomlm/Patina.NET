using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mono.Cecil;

namespace Patina;

/// <summary>Documentation comment IDs, the key format of ownership manifests, for Cecil types and methods.</summary>
internal static class DocIds
{
    public static string Type(TypeReference type) => "T:" + Plain(type.GetElementType());

    public static string Method(MethodReference method)
    {
        var builder = new StringBuilder("M:");
        builder.Append(Plain(method.DeclaringType.GetElementType())).Append('.');
        builder.Append(method.Name.Replace('.', '#')); // .ctor -> #ctor; explicit implementations: System#IDisposable#Dispose
        if (method.HasGenericParameters)
        {
            builder.Append("``").Append(method.GenericParameters.Count);
        }

        // A parameterless method's documentation ID has no parameter list, which a manifest reads as "every overload";
        // '()' names just this one (the analyzer tries it first).
        builder.Append('(');
        if (method.HasParameters)
        {
            builder.Append(string.Join(",", method.Parameters.Select(p => TypeName(p.ParameterType))));
        }

        builder.Append(')');

        if (method.Name is "op_Implicit" or "op_Explicit")
        {
            builder.Append('~').Append(TypeName(method.ReturnType));
        }

        return builder.ToString();
    }

    /// <summary>The ID of the type that declares a method: <c>M:System.IO.Stream.Close</c> → <c>System.IO.Stream</c>.</summary>
    public static string DeclaringTypeOf(string memberId)
    {
        var body = memberId.Substring(2);
        var parenthesis = body.IndexOf('(');
        if (parenthesis >= 0)
        {
            body = body.Substring(0, parenthesis);
        }

        var dot = body.LastIndexOf('.');
        return dot < 0 ? body : body.Substring(0, dot);
    }

    private static string TypeName(TypeReference type)
    {
        switch (type)
        {
            case GenericParameter parameter:
                return (parameter.Type == GenericParameterType.Method ? "``" : "`") + parameter.Position;
            case ByReferenceType reference:
                return TypeName(reference.ElementType) + "@";
            case PointerType pointer:
                return TypeName(pointer.ElementType) + "*";
            case ArrayType array:
                return TypeName(array.ElementType) + (array.Rank == 1 ? "[]" : "[" + string.Join(",", Enumerable.Repeat("0:", array.Rank)) + "]");
            case RequiredModifierType required:
                return TypeName(required.ElementType);
            case OptionalModifierType optional:
                return TypeName(optional.ElementType);
            case PinnedType pinned:
                return TypeName(pinned.ElementType);
            case GenericInstanceType instance:
                return Constructed(instance.ElementType, instance.GenericArguments.Select(TypeName).ToList());
            default:
                return Plain(type);
        }
    }

    /// <summary>
    /// Whether every parameter's type has a documentation ID. A function pointer's doesn't here, so a method taking one
    /// gets no manifest line rather than one no symbol matches.
    /// </summary>
    public static bool IsExpressible(MethodReference method)
        => method.Parameters.All(p => IsExpressible(p.ParameterType)) && IsExpressible(method.ReturnType);

    private static bool IsExpressible(TypeReference type)
        => type switch
        {
            FunctionPointerType => false,
            TypeSpecification specification => IsExpressible(specification.ElementType)
                                               && (specification is not GenericInstanceType instance || instance.GenericArguments.All(IsExpressible)),
            _ => true,
        };

    /// <summary>
    /// A constructed generic type: each type in the nesting chain takes its own type arguments, in order, as Roslyn writes
    /// them (<c>Dictionary{`0,`1}.Enumerator</c>, not <c>Dictionary`2.Enumerator{`0,`1}</c>). IL repeats an outer type's
    /// parameters on a nested type, so each one's own count is its name's arity (<c>`2</c>), or none.
    /// </summary>
    private static string Constructed(TypeReference definition, List<string> arguments)
    {
        var chain = new List<TypeReference>();
        for (var current = definition; current is not null; current = current.DeclaringType)
        {
            chain.Insert(0, current);
        }

        var builder = new StringBuilder();
        var next = 0;
        foreach (var segment in chain)
        {
            if (builder.Length == 0)
            {
                if (!string.IsNullOrEmpty(segment.Namespace))
                {
                    builder.Append(segment.Namespace).Append('.');
                }
            }
            else
            {
                builder.Append('.');
            }

            var name = segment.Name;
            var tick = name.LastIndexOf('`');
            var own = tick > 0 && int.TryParse(name.Substring(tick + 1), out var arity) ? arity : 0;
            builder.Append(own > 0 ? name.Substring(0, tick) : name);
            if (own > 0 && next + own <= arguments.Count)
            {
                builder.Append('{').Append(string.Join(",", arguments.Skip(next).Take(own))).Append('}');
                next += own;
            }
        }

        return builder.ToString();
    }

    private static string Plain(TypeReference type)
    {
        if (type.DeclaringType is { } outer)
        {
            return Plain(outer) + "." + type.Name;
        }

        return string.IsNullOrEmpty(type.Namespace) ? type.Name : type.Namespace + "." + type.Name;
    }
}
