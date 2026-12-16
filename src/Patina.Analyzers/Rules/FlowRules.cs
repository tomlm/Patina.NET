using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Patina.Analyzers.Flow;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT001-PAT005, PAT009-PAT012, PAT017, PAT021, PAT023, PAT025: thin reporters over the shared <see cref="FlowEvents"/> of one
/// method body. Each event's state is the union over every path that reaches its location.
/// </summary>
internal static class FlowRules
{
    public static void Report(FlowEvents events, Action<Diagnostic> report)
    {
        var reported = new HashSet<(string Id, Location Location)>();

        void Add(DiagnosticDescriptor descriptor, Location location, params object[] arguments)
            => AddWithProperties(descriptor, location, null, arguments);

        void AddWithProperties(DiagnosticDescriptor descriptor, Location location, ImmutableDictionary<string, string?>? properties, params object[] arguments)
        {
            if (location != Location.None && reported.Add((descriptor.Id, location)))
            {
                report(Diagnostic.Create(descriptor, location, properties, arguments));
            }
        }

        foreach (var flowEvent in events.All)
        {
            var name = FunctionContext.DisplayName(flowEvent.Variable);
            var state = flowEvent.State;
            var live = (state & OwnState.Live) != 0;
            switch (flowEvent.Kind)
            {
                case FlowEventKind.Exit:
                case FlowEventKind.Overwrite:
                    // PAT001: Live on some path where the value is dropped.
                    if (live)
                    {
                        var properties = ImmutableDictionary<string, string?>.Empty;
                        if (flowEvent.Kind == FlowEventKind.Exit)
                        {
                            properties = properties.Add(Descriptors.ExitProperty, "true");
                        }

                        if ((state & (OwnState.Given | OwnState.Vacated | OwnState.Escaped | OwnState.Forgotten | OwnState.Lent)) != 0)
                        {
                            properties = properties.Add(Descriptors.GivenProperty, "true");
                        }

                        AddWithProperties(Descriptors.PAT001_MayLeak, flowEvent.Location, properties, name);
                    }

                    break;

                case FlowEventKind.CapturedExit:
                case FlowEventKind.StoreEscape:
                    // PAT005: still owned when it went somewhere that will not release it.
                    if (live)
                    {
                        Add(Descriptors.PAT005_EscapesToUnownedStorage, flowEvent.Location, name, flowEvent.Detail ?? "unowned storage");
                    }

                    break;

                case FlowEventKind.Release:
                    // Dropping what Own.Give(ref x) left behind (a default struct; a null class is only reached through
                    // x?.Dispose(), which the null check filters) does nothing: not a use after give.
                    if ((state & OwnState.Vacated) != 0 && OwnershipTransfer.VariableType(flowEvent.Variable) is { IsValueType: true })
                    {
                        state &= ~OwnState.Vacated;
                    }

                    // PAT004: released again after a release on some path.
                    if ((state & OwnState.Released) != 0)
                    {
                        AddWithProperties(
                            Descriptors.PAT004_DoubleRelease,
                            flowEvent.Location,
                            (state & ~OwnState.Released) == 0 ? ImmutableDictionary<string, string?>.Empty.Add(Descriptors.DefiniteProperty, "true") : null,
                            name);
                    }
                    else
                    {
                        ReportUseAfter(state & ~OwnState.Released, flowEvent.Location, name, flowEvent.Detail, Add);
                    }

                    break;

                case FlowEventKind.Use:
                    ReportUseAfter(state, flowEvent.Location, name, flowEvent.Detail, Add);
                    break;

                case FlowEventKind.Give:
                case FlowEventKind.ImplicitGive:
                    if ((state & OwnState.Dead) != 0 && (flowEvent.Flags & FlowEventFlags.InLoop) != 0)
                    {
                        // PAT012: the loop's back edge brings a value already given away back to this give.
                        Add(Descriptors.PAT012_GiveInLoop, flowEvent.Location, name);
                    }
                    else
                    {
                        ReportUseAfter(state, flowEvent.Location, name, flowEvent.Detail, Add);
                    }

                    // PAT010: a real give that was not written as Own.Give.
                    if (flowEvent.Kind == FlowEventKind.ImplicitGive && live)
                    {
                        Add(Descriptors.PAT010_ImplicitCopy, flowEvent.Location, name, $"gives ownership away implicitly; write Own.Give({name}) to make it explicit");
                    }

                    break;

                case FlowEventKind.ViewUse:
                    // Invalidated: the owner was reset by an [InvalidatesBorrows] method, which does not release it.
                    var dead = state & (OwnState.Dead | OwnState.Invalidated);
                    if (dead != 0)
                    {
                        var how = DescribeInvalidation(dead);
                        var definiteView = (state & ~(OwnState.Dead | OwnState.Invalidated)) == 0;
                        Add(
                            definiteView ? Descriptors.PAT002_UseAfterGiveOrRelease : Descriptors.PAT003_PossibleUseAfterGiveOrRelease,
                            flowEvent.Location,
                            name,
                            $"invalidated: it points into '{flowEvent.Detail}', which was {how}");
                    }

                    break;

                case FlowEventKind.ViewOutlivesOwner:
                    Add(Descriptors.PAT021_ViewOutlivesOwner, flowEvent.Location, name, flowEvent.Detail ?? "a view into it");
                    break;

                case FlowEventKind.AllocationOutlivesAllocator:
                    Add(Descriptors.PAT025_AllocationOutlivesAllocator, flowEvent.Location, name, flowEvent.Detail ?? "a value allocated from it is still live");
                    break;

                case FlowEventKind.ForgottenRelease:
                    AddWithProperties(
                        Descriptors.PAT017_ForgottenReleased,
                        flowEvent.Location,
                        (state & ~OwnState.Forgotten) == 0 ? ImmutableDictionary<string, string?>.Empty.Add(Descriptors.DefiniteProperty, "true") : null,
                        name);
                    break;

                case FlowEventKind.LentGivenAway:
                    var lent = flowEvent.Detail!.Split('|');
                    Add(Descriptors.PAT023_StoredValueGivenAway, flowEvent.Location, name, "'" + lent[0] + "'", lent[1]);
                    break;

                case FlowEventKind.PoolMismatch:
                    var pools = flowEvent.Detail!.Split('|');
                    AddWithProperties(Descriptors.PAT011_WrongPool, flowEvent.Location, ImmutableDictionary<string, string?>.Empty.Add(Descriptors.PoolProperty, pools[0]), name, pools[0], pools[1]);
                    break;

                case FlowEventKind.GiveOutOfUsing:
                    if (live)
                    {
                        Add(Descriptors.PAT009_GiveAwayUsing, flowEvent.Location, name);
                    }

                    break;
            }
        }
    }

    /// <summary>"given away", "released", "reset", or a combination of them, for a view's owner.</summary>
    private static string DescribeInvalidation(OwnState dead)
    {
        var parts = new List<string>(3);
        if ((dead & (OwnState.Given | OwnState.Vacated)) != 0)
        {
            parts.Add("given away");
        }

        if ((dead & OwnState.Released) != 0)
        {
            parts.Add("released");
        }

        if ((dead & OwnState.Invalidated) != 0)
        {
            parts.Add("reset");
        }

        return string.Join(" or ", parts);
    }

    /// <summary>
    /// PAT002 when the variable is dead on every path to the use, PAT003 when on some. <paramref name="consumed"/> describes
    /// a give to a <c>[Consuming]</c> call ("consumed by 'Build()'").
    /// </summary>
    private static void ReportUseAfter(OwnState state, Location location, string name, string? consumed, Action<DiagnosticDescriptor, Location, object[]> add)
    {
        var dead = state & OwnState.Dead;
        if (dead == 0)
        {
            return;
        }

        if ((dead & OwnState.Vacated) != 0)
        {
            dead = (dead & ~OwnState.Vacated) | OwnState.Given; // Own.Give(x) is a give like any other
        }

        var what = dead switch
        {
            OwnState.Given => consumed ?? "given away",
            OwnState.Released => "released",
            _ => "given away or released",
        };

        var definite = (state & ~OwnState.Dead) == 0;
        add(definite ? Descriptors.PAT002_UseAfterGiveOrRelease : Descriptors.PAT003_PossibleUseAfterGiveOrRelease, location, new object[] { name, what });
    }
}
