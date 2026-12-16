using System;
using System.Reflection;
using System.Runtime.Loader;

namespace Patina.Runtime.Tests;

/// <summary>
/// <see cref="Arena"/> with the debug guards on. Its allocations come back as spans and refs, which reflection can't
/// return, so the scenarios are ordinary code in <see cref="ArenaGuardScenarios"/>, and this assembly is loaded a second
/// time into a context where Patina.Runtime is the guarded copy.
/// </summary>
public class ArenaGuardTests
{
    private static readonly Lazy<Type> s_scenarios = new(() =>
    {
        AppContext.SetSwitch(DebugGuards.SwitchName, true);
        var context = new GuardedContext();
        return context.LoadFromAssemblyPath(typeof(ArenaGuardScenarios).Assembly.Location)
            .GetType(typeof(ArenaGuardScenarios).FullName!, throwOnError: true)!;
    });

    private static T Run<T>(string scenario)
    {
        try
        {
            return (T)s_scenarios.Value.GetMethod(scenario)!.Invoke(null, null)!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }
    }

    [Fact]
    public void The_Scenarios_Run_With_The_Guards_On()
    {
        Assert.False(DebugGuards.IsEnabled);
        Assert.True(Run<bool>(nameof(ArenaGuardScenarios.GuardsEnabled)));
    }

    [Fact]
    public void Reset_After_An_Oversized_Second_Chunk_Leaves_The_Arena_Usable()
    {
        Assert.Equal(42, Run<int>(nameof(ArenaGuardScenarios.ResetAfterOversizedChunk)));
    }

    [Fact]
    public void Reset_Poisons_Every_Used_Byte_Of_The_First_Chunk()
    {
        Assert.Equal(ArenaGuardScenarios.FirstChunkFill, Run<int>(nameof(ArenaGuardScenarios.PoisonedInFirstChunk)));
    }

    [Fact]
    public void Reset_Poisons_The_Chunks_It_Gives_Back()
    {
        Assert.Equal(ArenaGuardScenarios.ReturnedChunkFill, Run<int>(nameof(ArenaGuardScenarios.PoisonedInReturnedChunk)));
    }

    /// <summary>A context holding the guarded Patina.Runtime, which this assembly's second copy binds to.</summary>
    private sealed class GuardedContext : AssemblyLoadContext
    {
        private readonly Assembly _runtime;

        public GuardedContext()
            : base("guarded-arena", isCollectible: true)
        {
            _runtime = LoadFromAssemblyPath(typeof(DebugGuards).Assembly.Location);
        }

        protected override Assembly? Load(AssemblyName name)
            => name.Name == _runtime.GetName().Name ? _runtime : null;
    }
}

/// <summary>
/// Arena scenarios that run inside <see cref="ArenaGuardTests"/>'s guarded context: they take and return only
/// primitives, so they can be called across load contexts.
/// </summary>
public static class ArenaGuardScenarios
{
    public const int FirstChunkFill = 60_000;
    public const int SecondChunkFill = 10_000;

    // An oversized chunk in a pool bucket (4 MiB) no other test rents from.
    public const int ReturnedChunkFill = 3_000_000;

    public static bool GuardsEnabled() => DebugGuards.IsEnabled;

    /// <summary>A reset taken while a chunk bigger than the first is current, then an allocation after it.</summary>
    public static int ResetAfterOversizedChunk()
    {
        using var arena = new Arena();
        arena.New<int>();
        arena.NewArray<byte>(100_000);   // its own chunk, larger than the first
        arena.Reset();
        ref var value = ref arena.New<int>();
        value = 42;
        return value;
    }

    /// <summary>The first chunk filled, then an allocation that spills into a second: how much of the first is poisoned.</summary>
    public static int PoisonedInFirstChunk()
    {
        using var arena = new Arena();
        var first = arena.NewArray<byte>(FirstChunkFill);
        first.Fill(1);
        arena.NewArray<byte>(SecondChunkFill);   // doesn't fit what is left of the first chunk
        arena.Reset();
        return Count(first, DebugGuards.PoisonByte);
    }

    /// <summary>The bytes of a chunk past the first that are poisoned when the reset gives it back.</summary>
    public static int PoisonedInReturnedChunk()
    {
        using var arena = new Arena();
        arena.New<int>();
        var second = arena.NewArray<byte>(ReturnedChunkFill);   // a chunk of its own, after the first
        second.Fill(1);

        // The span still points at the chunk (the GC keeps it alive). The reset poisons it and gives it back to
        // ArrayPool<byte>.Shared; it comes from a bucket no other test uses, so nothing rents it before it is counted.
        arena.Reset();
        return Count(second, DebugGuards.PoisonByte);
    }

    private static int Count(Span<byte> bytes, byte value)
    {
        var count = 0;
        foreach (var b in bytes)
        {
            if (b == value)
            {
                count++;
            }
        }

        return count;
    }
}
