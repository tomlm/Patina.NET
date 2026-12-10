using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Flow;

/// <summary>
/// Releasing an <c>[Owns]</c> collection means releasing its elements: a <c>foreach</c> over the member (or its
/// <c>.Values</c>, or a <c>ToList()</c>/<c>ToArray()</c> copy) whose body releases the element, or
/// <c>list.ForEach(x =&gt; x.Dispose())</c>. A loop over a local snapshot of the member counts too
/// (<c>open = [.. _items]; _items.Clear(); foreach (var x in open) x.Dispose();</c>), the usual shape when the
/// snapshot is taken under a lock.
/// </summary>
internal static class ElementReleases
{
    /// <summary>
    /// The places under <paramref name="root"/> where the elements of one of this object's <c>[Owns]</c>
    /// collections are released: the syntax of the enumerated expression (the member, or the snapshot local), and the member.
    /// </summary>
    public static IEnumerable<(SyntaxNode Site, ISymbol Member)> Find(IOperation root, OwnershipModel model, DisposableTracking tracking)
    {
        foreach (var operation in OperationHelpers.DescendantsAndSelf(root))
        {
            switch (operation)
            {
                case IForEachLoopOperation loop:
                    if (Enumerated(loop.Collection, root) is { } enumerated
                        && Releases(loop.Body, new HashSet<ISymbol>(loop.Locals, SymbolEqualityComparer.Default), model, tracking))
                    {
                        yield return enumerated;
                    }

                    break;

                case IInvocationOperation { TargetMethod.Name: "ForEach", Arguments.Length: > 0 } call:
                    var source = call.Instance ?? (call.Arguments.Length == 2 ? call.Arguments[0].Value : null);
                    if (Enumerated(source, root) is { } target
                        && OperationHelpers.Unwrap(call.Arguments[call.Arguments.Length - 1].Value) is IDelegateCreationOperation { Target: IAnonymousFunctionOperation callback }
                        && Releases(callback.Body, new HashSet<ISymbol>(callback.Symbol.Parameters, SymbolEqualityComparer.Default), model, tracking))
                    {
                        yield return target;
                    }

                    break;
            }
        }
    }

    /// <summary>The member a loop enumerates, directly or through a local snapshot of it, and the enumerated syntax.</summary>
    private static (SyntaxNode Site, ISymbol Member)? Enumerated(IOperation? collection, IOperation root)
    {
        if (MemberReference(collection) is { } direct)
        {
            return (direct.Syntax, FunctionContext.GetThisMember(direct)!);
        }

        if (OperationHelpers.Unwrap(collection) is ILocalReferenceOperation snapshot && SnapshotOf(snapshot.Local, root) is { } member)
        {
            return (snapshot.Syntax, member);
        }

        return null;
    }

    /// <summary>The <c>[Owns]</c> collection a local was filled from: <c>open = [.. _items.Values]</c>, <c>var open = _items.ToArray()</c>.</summary>
    private static ISymbol? SnapshotOf(ILocalSymbol local, IOperation root)
    {
        foreach (var operation in OperationHelpers.DescendantsAndSelf(root))
        {
            var value = operation switch
            {
                ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assignment
                    when SymbolEqualityComparer.Default.Equals(target.Local, local) => assignment.Value,
                IVariableDeclaratorOperation { Initializer: { } initializer } declarator
                    when SymbolEqualityComparer.Default.Equals(declarator.Symbol, local) => initializer.Value,
                _ => null,
            };

            if (value is null)
            {
                continue;
            }

            foreach (var part in OperationHelpers.DescendantsAndSelf(value))
            {
                if (part is IFieldReferenceOperation or IPropertyReferenceOperation
                    && Storage.GetOwnedCollection(part, out var here) is not null && here && FunctionContext.GetThisMember(part) is { } member)
                {
                    return member;
                }
            }
        }

        return null;
    }

    /// <summary>The reference to an <c>[Owns]</c> collection of this object that <paramref name="collection"/> enumerates.</summary>
    private static IOperation? MemberReference(IOperation? collection)
    {
        for (var depth = 0; depth < 4; depth++)
        {
            collection = OperationHelpers.Unwrap(collection);
            switch (collection)
            {
                case IPropertyReferenceOperation { Property.Name: "Values", Instance: { } dictionary }:
                    collection = dictionary;
                    continue;

                case IInvocationOperation { TargetMethod.Name: "ToList" or "ToArray" } copy:
                    collection = copy.Instance ?? (copy.Arguments.Length == 1 ? copy.Arguments[0].Value : null);
                    continue;
            }

            break;
        }

        return Storage.GetOwnedCollection(collection, out var here) is not null && here && FunctionContext.GetThisMember(collection) is not null
            ? OperationHelpers.Unwrap(collection)
            : null;
    }

    /// <summary>Whether <paramref name="body"/> releases one of <paramref name="elements"/> (or its <c>.Value</c>).</summary>
    private static bool Releases(IOperation body, HashSet<ISymbol> elements, OwnershipModel model, DisposableTracking tracking)
    {
        foreach (var operation in OperationHelpers.DescendantsAndSelf(body))
        {
            switch (operation)
            {
                case IInvocationOperation invocation
                    when IsElement(OperationHelpers.ResolveConditionalInstance(invocation.Instance), elements)
                         && model.GetMethodOwnership(invocation.TargetMethod, tracking).ReleasesReceiver:
                    return true;

                case IArgumentOperation { Parameter: { } parameter, Parent: IInvocationOperation release } argument
                    when IsElement(argument.Value, elements)
                         && model.GetMethodOwnership(release.TargetMethod, tracking).GetParameter(parameter.Ordinal).Kind
                             is ParameterOwnershipKind.Releases or ParameterOwnershipKind.ReleasesRental:
                    return true;
            }
        }

        return false;
    }

    private static bool IsElement(IOperation? operation, HashSet<ISymbol> elements)
        => OperationHelpers.Unwrap(operation) switch
        {
            ILocalReferenceOperation local => elements.Contains(local.Local),
            IParameterReferenceOperation parameter => elements.Contains(parameter.Parameter),
            IPropertyReferenceOperation { Property.Name: "Value", Instance: { } pair } => IsElement(pair, elements),
            _ => false,
        };
}
