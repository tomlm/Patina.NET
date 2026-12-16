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
                var name = Plain(instance.ElementType);
                var tick = name.LastIndexOf('`');
                if (tick > name.LastIndexOf('.'))
                {
                    name = name.Substring(0, tick);
                }

                return name + "{" + string.Join(",", instance.GenericArguments.Select(TypeName)) + "}";
            default:
                return Plain(type);
        }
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
