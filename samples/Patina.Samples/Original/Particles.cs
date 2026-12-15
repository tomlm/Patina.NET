using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Patina.Samples.Original;

/// <summary>
/// Short-lived objects in native memory as C# is written today: a block of structs, a free list of slot numbers, and
/// pointers. Giving a slot back is a line you write in the right place, once; nothing checks that a particle isn't used
/// after its slot went back, or given back twice. Compare Patina/Particles.cs.
/// </summary>
internal static unsafe class Particles
{
    public const int Capacity = 16;

    private struct Particle
    {
        public int X;
        public int Velocity;
        public int Life;
    }

    public static void Run(TextWriter output)
    {
        var block = (Particle*)NativeMemory.Alloc((nuint)(Capacity * sizeof(Particle)));
        var free = new int[Capacity];
        var freeCount = Capacity;
        for (int i = 0; i < Capacity; i++)
        {
            free[i] = Capacity - 1 - i;
        }

        var live = new Particle*[Capacity];
        int spawned = 0, peak = 0, distance = 0;
        try
        {
            for (int tick = 0; tick < 10; tick++)
            {
                for (int n = 0; n < 3; n++)
                {
                    int slot = FirstEmpty(live);
                    if (slot >= 0 && freeCount > 0)
                    {
                        var p = block + free[--freeCount];
                        *p = new Particle { X = tick, Velocity = n + 1, Life = 2 + (tick + n) % 4 };
                        live[slot] = p;
                        spawned++;
                    }
                }

                int alive = 0;
                for (int i = 0; i < Capacity; i++)
                {
                    var p = live[i];
                    if (p == null)
                    {
                        continue;
                    }

                    alive++;
                    p->X += p->Velocity;
                    if (--p->Life <= 0)
                    {
                        distance += p->X;
                        free[freeCount++] = (int)(p - block);   // forget this and the pool runs dry
                        live[i] = null;                         // forget this and the slot is used after it went back
                    }
                }

                peak = Math.Max(peak, alive);
            }

            output.WriteLine($"particles: {spawned} spawned, at most {peak} alive, {distance} distance burned out, {CountLive(live)} still alive");
        }
        finally
        {
            NativeMemory.Free(block);
        }
    }

    private static int FirstEmpty(Particle*[] live)
    {
        for (int i = 0; i < live.Length; i++)
        {
            if (live[i] == null)
            {
                return i;
            }
        }

        return -1;
    }

    // Particles still alive at the end go back with the block.
    private static int CountLive(Particle*[] live)
    {
        int count = 0;
        foreach (var p in live)
        {
            if (p != null)
            {
                count++;
            }
        }

        return count;
    }
}
