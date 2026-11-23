using OpenIMG.Application.Parsing;
using Xunit;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Unit)]
public class GeminiValidationParserTests
{
    [Fact]
    public void Parse_PassResult_ReturnsPassDecision()
    {
        var json = @"{
          ""geometryChanged"": false,
          ""colorsChanged"": false,
          ""colorDistributionChanged"": false,
          ""materialsChanged"": false,
          ""doorsChanged"": false,
          ""drawersChanged"": false,
          ""shelvesChanged"": false,
          ""handlesChanged"": false,
          ""glassChanged"": false,
          ""panelsChanged"": false,
          ""decorativeElementsChanged"": false,
          ""structuralElementsChanged"": false,
          ""cameraCompositionSignificantlyChanged"": false,
          ""unexpectedChanges"": [],
          ""uncertainChanges"": [],
          ""confidence"": 0.99,
          ""decision"": ""PASS"",
          ""notes"": ""Clean conservative restoration.""
        }";

        var report = GeminiValidationParser.Parse(json);

        Assert.Equal("PASS", report.Decision);
        Assert.False(report.GeometryChanged);
        Assert.Equal(0.99, report.Confidence);
    }

    [Fact]
    public void Parse_PhysicalModificationFlagged_ForcesDecisionToFail()
    {
        // Even if decision says "PASS", if doorsChanged is true, it MUST force to FAIL!
        var json = @"{
          ""geometryChanged"": false,
          ""doorsChanged"": true,
          ""confidence"": 0.95,
          ""decision"": ""PASS"",
          ""notes"": ""Door was altered.""
        }";

        var report = GeminiValidationParser.Parse(json);

        Assert.Equal("FAIL", report.Decision);
        Assert.True(report.DoorsChanged);
    }

    [Fact]
    public void Parse_AmbiguousOrEmpty_ReturnsUncertain()
    {
        var raw = "I am not completely sure if the color of the left drawer changed.";
        var report = GeminiValidationParser.Parse(raw);

        Assert.Equal("UNCERTAIN", report.Decision);
    }
}
