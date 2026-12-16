using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Patina.Runtime.Native.Tests;

/// <summary>
/// The guards are fixed per process at first use, so these tests turn the switch on and load fresh copies of
/// Patina.Runtime.Native and Patina.Runtime (which holds the switch) into their own load context, which reads it anew.
/// </summary>
public class DebugGuardTests
{
    private static readonly Lazy<Assembly> s_guarded = new(() =>
    {
        AppContext.SetSwitch(DebugGuards.SwitchName, true);
        return new GuardedContext().Native;
    });

    [Fact]
    public void Disposing_A_Pool_With_Leases_Out_Throws()
    {
        // Through reflection on the guarded copy: the pool and lease are boxed, so calls mutate the boxes.
        var poolType = s_guarded.Value.GetType("Patina.Runtime.Native.NativeArrayPool`1", throwOnError: true)!.MakeGenericType(typeof(int));
        var pool = Activator.CreateInstance(poolType, 2, 1)!;
        var lease = poolType.GetMethod("New", Type.EmptyTypes)!.Invoke(pool, null)!;
        Assert.NotNull(lease);

        var error = Assert.Throws<TargetInvocationException>(() => poolType.GetMethod("Dispose")!.Invoke(pool, null));
        var inner = Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Contains("1 lease(s) still out", inner.Message);
    }

    /// <summary>
    /// Fresh copies of Patina.Runtime and Patina.Runtime.Native, loaded up front; everything else from the default context.
    /// Loading them on demand from Load raced with the rest of the test run: the first use of Patina.Runtime came in the
    /// middle of a pool's Dispose, and now and then failed with a FileLoadException (#38's Release leg).
    /// </summary>
    private sealed class GuardedContext : AssemblyLoadContext
    {
        private readonly Assembly _runtime;

        public GuardedContext()
            : base("guarded", isCollectible: true)
        {
            _runtime = LoadFromAssemblyPath(typeof(DebugGuards).Assembly.Location);
            Native = LoadFromAssemblyPath(typeof(NativeArrayPool<>).Assembly.Location);
        }

        public Assembly Native { get; }

        protected override Assembly? Load(AssemblyName name)
            => name.Name == _runtime.GetName().Name ? _runtime
                : name.Name == Native.GetName().Name ? Native
                : null;
    }
}

internal static class GuardsOff
{
    /// <summary>
    /// The guards are fixed at first use. Read them before any test runs, so this assembly's copy of Patina.Runtime
    /// runs with them off even after <see cref="DebugGuardTests"/> turns the process-wide switch on.
    /// </summary>
    [ModuleInitializer]
    internal static void Initialize() => _ = DebugGuards.IsEnabled;
}
