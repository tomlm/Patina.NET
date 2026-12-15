using System;
using System.Buffers;
using System.IO;
using Patina.Runtime;
using Patina.Runtime.Native;

namespace Patina.Samples;

/// <summary>
/// Short-lived objects in native memory, reused through a pool: a particle is a [NativeObject] struct that declares
/// IDisposable, so pool.New(...) builds one in a pool slot and disposing its handle gives the slot back. The handles
/// live in a RentedArray, which disposes any still alive when it goes. No pointers, no free list, nothing on the GC
/// heap per particle. Compare Original/Particles.cs.
/// </summary>
[NativeObject]
public partial struct Particle : IDisposable
{
    public int X;
    public int Velocity;
    public int Life;

    public Particle(int x, int velocity, int life)
    {
        X = x;
        Velocity = velocity;
        Life = life;
    }

    /// <summary>Moves one step; false once the particle has burned out.</summary>
    public bool Step()
    {
        X += Velocity;
        return --Life > 0;
    }
}

internal static class Particles
{
    public const int Capacity = 16;

    public static void Run(TextWriter output)
    {
        using var pool = new NativeObjectPool<Particle>(Capacity);
        using var live = ArrayPool<ParticleRef>.Shared.New(Capacity);   // owns the handles in it
        int spawned = 0, peak = 0, distance = 0;
        for (int tick = 0; tick < 10; tick++)
        {
            for (int n = 0; n < 3; n++)
            {
                int free = live.Span.IndexOf(ParticleRef.Null);
                if (free >= 0 && pool.TryNew(tick, n + 1, 2 + (tick + n) % 4, out var particle))
                {
                    Own.Replace(ref live[free], particle);
                    spawned++;
                }
            }

            int alive = 0;
            for (int i = 0; i < live.Length; i++)
            {
                ref var particle = ref live[i];
                if (particle.IsNull)
                {
                    continue;
                }

                alive++;
                if (!particle.Step())
                {
                    distance += particle.X;
                    particle.Dispose();                          // back to the pool; the slot in 'live' is empty again
                }
            }

            peak = Math.Max(peak, alive);
        }

        output.WriteLine($"particles: {spawned} spawned, at most {peak} alive, {distance} distance burned out, {pool.RentedCount()} still alive");
    }
}
