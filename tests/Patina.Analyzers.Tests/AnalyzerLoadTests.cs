using System.Linq;
using Patina.Analyzers;

namespace Patina.Analyzers.Tests;

public class AnalyzerLoadTests
{
    [Fact]
    public void Analyzer_Loads_And_Declares_Rules()
    {
        var analyzer = new OwnershipAnalyzer();
        var ids = analyzer.SupportedDiagnostics.Select(d => d.Id).ToArray();
        Assert.Contains("PAT001", ids);
        Assert.All(analyzer.SupportedDiagnostics, d => Assert.Equal("Ownership", d.Category));
    }
}
