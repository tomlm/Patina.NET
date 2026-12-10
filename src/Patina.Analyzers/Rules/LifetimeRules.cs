using System;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Patina.Analyzers.Flow;

namespace Patina.Analyzers.Rules;

/// <summary>PAT001-PAT004: thin reporters over the shared <see cref="FlowEvents"/> of one method body.</summary>
internal static class LifetimeRules
{
    public static void Report(FlowEvents events, Action<Diagnostic> report)
    {
        var reported = new HashSet<(string Id, Location Location)>();

        void Add(DiagnosticDescriptor descriptor, Location location, params object[] arguments)
        {
            if (location != Location.None && reported.Add((descriptor.Id, location)))
            {
                report(Diagnostic.Create(descriptor, location, arguments));
            }
        }

        foreach (var flowEvent in events.All)
        {
            var name = flowEvent.Variable.Name;
            var state = flowEvent.State;
            switch (flowEvent.Kind)
            {
                case FlowEventKind.Exit:
                case FlowEventKind.Overwrite:
                    // PAT001: Live on some path where the value is dropped.
                    if ((state & OwnState.Live) != 0)
                    {
                        Add(Descriptors.PAT001_MayLeak, flowEvent.Location, name);
                    }

                    break;

                case FlowEventKind.Release:
                    // PAT004: released again after a release on some path.
                    if ((state & OwnState.Released) != 0)
                    {
                        Add(Descriptors.PAT004_DoubleRelease, flowEvent.Location, name);
                    }
                    else
                    {
                        ReportUseAfter(state & ~OwnState.Released, flowEvent.Location, name, Add);
                    }

                    break;

                case FlowEventKind.Use:
                    ReportUseAfter(state, flowEvent.Location, name, Add);
                    break;
            }
        }
    }

    /// <summary>PAT002 when the variable is dead on every path to the use, PAT003 when on some.</summary>
    private static void ReportUseAfter(OwnState state, Location location, string name, Action<DiagnosticDescriptor, Location, object[]> add)
    {
        var dead = state & OwnState.Dead;
        if (dead == 0)
        {
            return;
        }

        var what = dead switch
        {
            OwnState.Moved => "moved",
            OwnState.Released => "released",
            _ => "moved or released",
        };

        var definite = (state & ~OwnState.Dead) == 0;
        add(definite ? Descriptors.PAT002_UseAfterMoveOrRelease : Descriptors.PAT003_PossibleUseAfterMoveOrRelease, location, new object[] { name, what });
    }
}
