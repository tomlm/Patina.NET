using Microsoft.CodeAnalysis;

namespace Patina.Analyzers.Model;

/// <summary>Whether a method in this compilation is allocation-free, from its body. Not inferred yet: nothing is known.</summary>
internal sealed class AllocationInference
{
    public AllocationInference(AllocationModel model)
    {
    }

    public CallJudgement Judge(IMethodSymbol method) => new(CallVerdict.Unknown, "it isn't [NoGC]");
}
