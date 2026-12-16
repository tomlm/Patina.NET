using System.Linq;
using Microsoft.CodeAnalysis;

namespace Patina.Analyzers.Model;

/// <summary>
/// What a user manifest's member ID names: PAT900 when its type is there but the member isn't (a typo, a renamed member,
/// an overload that doesn't exist). An ID whose type isn't referenced at all says nothing: a manifest may describe more
/// than one project uses.
/// </summary>
internal static class ManifestValidation
{
    public static string? UnresolvedMember(string id, Compilation compilation)
    {
        if (id.Length <= 2 || !(id.StartsWith("M:", System.StringComparison.Ordinal) || id.StartsWith("P:", System.StringComparison.Ordinal)))
        {
            return null;
        }

        var body = id.Substring(2);
        var parameterless = body.EndsWith("()", System.StringComparison.Ordinal);
        if (parameterless)
        {
            body = body.Substring(0, body.Length - 2);
        }

        var parenthesis = body.IndexOf('(');
        var head = parenthesis < 0 ? body : body.Substring(0, parenthesis);
        var dot = head.LastIndexOf('.');
        if (dot <= 0 || dot == head.Length - 1)
        {
            return null;
        }

        if (DocumentationCommentId.GetFirstSymbolForDeclarationId("T:" + head.Substring(0, dot), compilation) is not INamedTypeSymbol type)
        {
            return null;
        }

        // 'M``1' is a generic method's name with its arity; '#ctor' is a constructor's.
        var memberName = head.Substring(dot + 1);
        var tick = memberName.IndexOf('`');
        if (tick > 0)
        {
            memberName = memberName.Substring(0, tick);
        }

        memberName = memberName == "#ctor" ? WellKnownMemberNames.InstanceConstructorName
            : memberName == "#cctor" ? WellKnownMemberNames.StaticConstructorName
            : memberName.Replace('#', '.');
        var members = type.GetMembers(memberName);
        var typeName = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        if (members.IsEmpty)
        {
            return $"'{id}' names no member of '{typeName}': '{memberName}' isn't one";
        }

        if (parameterless && !members.OfType<IMethodSymbol>().Any(m => m.Parameters.IsEmpty))
        {
            return $"'{id}' names the parameterless overload of '{typeName}.{memberName}', which has none";
        }

        if (parenthesis >= 0 && DocumentationCommentId.GetFirstSymbolForDeclarationId(id, compilation) is null)
        {
            return $"'{id}' matches no overload of '{typeName}.{memberName}'; check the parameter types";
        }

        return null;
    }
}
