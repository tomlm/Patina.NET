using System.Text;
using Patina.Samples;

namespace Patina.Testing.Tests;

/// <summary>The [NoGC] WordStats sample (samples/Patina.Samples/Patina/WordStats.cs) allocates nothing once warmed up.</summary>
public class WordStatsSampleTests
{
    [Fact]
    public void The_Hot_Path_Allocates_Nothing()
    {
        var text = Encoding.UTF8.GetBytes("pooled buffers, checked at build and at run time");
        var log = new StatsLog(capacity: 128);
        void CountOnce()
        {
            log.Clear();
            WordStats.Count(text, log);
        }

        AllocationAssert.None(warmUp: CountOnce, measured: CountOnce);
        Assert.Equal("9 words, the longest 8 characters", log.Text.ToString());
    }
}
