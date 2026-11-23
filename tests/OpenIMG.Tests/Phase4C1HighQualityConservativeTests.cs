using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Parsing;
using OpenIMG.Application.Prompts;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase4C1HighQualityConservativeTests
{
    private static string FindRepoRoot()
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "OpenIMG.slnx")))
                return current;
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }

        current = Directory.GetCurrentDirectory();
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "OpenIMG.slnx")))
                return current;
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }

        return Directory.GetCurrentDirectory();
    }

    [Fact]
    public void Test1_HighQualityConservative_GeneratesStrongEnhancementAndStrictStructuralDirectives()
    {
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "kitchen cabinet",
            GeometryDescription = "rectangular upper cabinet with three white doors",
            MainColors = new List<string> { "white" },
            AccentColors = new List<string> { "aluminum profile" }
        };

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative"
        };

        var prompt = PromptCompiler.BuildRestorationPrompt(
            analysis,
            attemptNumber: 1,
            failureFeedback: null,
            options: options,
            analysisSource: AnalysisSource.Local);

        // Profile confirmation
        Assert.Contains("RESTORATION PROFILE: HighQualityConservative", prompt);
        Assert.Contains("OPERATING PRINCIPLE: Aggressive photographic restoration. Conservative physical interpretation. Zero furniture redesign.", prompt);

        // Strong photographic enhancements
        Assert.Contains("Sharpening & Clarity", prompt);
        Assert.Contains("Exposure & Dynamic Range", prompt);
        Assert.Contains("Cleanliness & Artifact Removal", prompt);
        Assert.Contains("White Balance & Color Restoration", prompt);

        // Color policy & illumination separation
        Assert.Contains("Surface Color Correction", prompt);
        Assert.Contains("Designed Color Preservation", prompt);
        Assert.Contains("Illumination Color Separation", prompt);
        Assert.Contains("warm LED strips", prompt);

        // Perspective policy
        Assert.Contains("SAFE GLOBAL PERSPECTIVE & STRAIGHTENING POLICY", prompt);
        Assert.Contains("single global photographic transformation", prompt);

        // Absolute structural fidelity
        Assert.Contains("ABSOLUTE STRUCTURAL FIDELITY (ZERO FURNITURE REDESIGN)", prompt);
        Assert.Contains("Do NOT add furniture components", prompt);
        Assert.Contains("Do NOT remove furniture components", prompt);
        Assert.Contains("Same furniture, much better photograph", prompt);

        // Local safety directives
        Assert.Contains("LOCAL-FIRST RESTORATION SAFETY DIRECTIVES", prompt);
    }

    [Fact]
    public void Test2_PromptConstraintAuditor_CoversAllThirteenCategoriesAndSpecificityCounts()
    {
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "kitchen cabinet",
            GeometryDescription = "rectangular structure",
            MainColors = new List<string> { "white" },
            AccentColors = new List<string> { "blue" },
            Components = new List<FurnitureComponent>
            {
                new() { Id = "c1", Type = "door", Description = "white door" },
                new() { Id = "c2", Type = "handle_candidate", Description = "metal handle with uncertainty" }
            }
        };

        var localContract = new LocalFurnitureContract
        {
            SourceFileName = "test.jpg",
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Id = "s1", RegionType = StructuralRegionType.StructuralPanelCandidate, Confidence = 0.75 }
            },
            HardwareCandidates = new List<HardwareCandidate>
            {
                new() { Id = "h1" }
            }
        };

        var options = new OpenImgOptions { RestorationProfile = "HighQualityConservative" };
        var localPrompt = PromptCompiler.BuildRestorationPrompt(analysis, 1, null, options: options, analysisSource: AnalysisSource.Local);
        var geminiPrompt = PromptCompiler.BuildRestorationPrompt(analysis, 1, null, options: options, analysisSource: AnalysisSource.GeminiFallback);

        var audit = PromptConstraintAuditor.Audit("CAL_TEST", "TEST_CAT", localPrompt, geminiPrompt, analysis, analysis, localContract);

        Assert.True(audit.FurnitureBoundsProtection);
        Assert.True(audit.StructuralRegionProtection);
        Assert.True(audit.ColorProtection);
        Assert.True(audit.AccentColorProtection);
        Assert.True(audit.HardwareProtection);
        Assert.True(audit.MaterialProtection);
        Assert.True(audit.SceneProtection);
        Assert.True(audit.FramingProtection);
        Assert.True(audit.QualityEnhancement);
        Assert.True(audit.WhiteBalanceCorrection);
        Assert.True(audit.SurfaceColorRestoration);
        Assert.True(audit.IlluminationColorPreservation);
        Assert.True(audit.PerspectiveCorrectionPolicy);

        Assert.Equal(1.0, audit.OverallConstraintAgreement);
        Assert.True(audit.ExplicitComponentCount > 0);
        Assert.True(audit.ExplicitProtectedRegionCount > 0);
        Assert.True(audit.ExplicitColorConstraintCount > 0);
        Assert.True(audit.ExplicitHardwareConstraintCount > 0);
        Assert.True(audit.GenericStructuralConstraintCount > 0);
        Assert.True(audit.UncertainConstraintCount > 0);
    }

    [Fact]
    public void Test3_ThreeWayComparativeValidationParser_ParsesValidAndEdgeCaseResponses()
    {
        var rawJson = @"{
  ""CandidateA"": {
    ""FurnitureDecision"": ""ACCEPTED"",
    ""GeometryPreservation"": ""EXCELLENT"",
    ""ComponentPreservation"": ""EXCELLENT"",
    ""ColorIdentityPreservation"": ""EXCELLENT"",
    ""AccentColorLocationPreservation"": ""EXCELLENT"",
    ""MaterialPreservation"": ""EXCELLENT"",
    ""HardwarePreservation"": ""EXCELLENT"",
    ""ScenePreservation"": ""EXCELLENT"",
    ""FramingPreservation"": ""EXCELLENT"",
    ""PhotographicQualityImprovement"": ""STRONG"",
    ""SharpnessImprovement"": ""EXCELLENT"",
    ""ExposureImprovement"": ""GOOD"",
    ""WhiteBalanceImprovement"": ""GOOD"",
    ""NoiseReduction"": ""GOOD"",
    ""ColorImprovement"": ""GOOD"",
    ""PerspectiveCorrectionApplied"": true,
    ""PerspectiveCorrectionSafe"": true,
    ""UnexpectedAddedDetails"": [],
    ""UnexpectedRemovedDetails"": [],
    ""OverprocessingDetected"": false,
    ""Decision"": ""ACCEPTED"",
    ""Notes"": ""Candidate A preserved all cabinet doors and handles perfectly while significantly improving sharpness and exposure.""
  },
  ""CandidateB"": {
    ""FurnitureDecision"": ""ACCEPTED"",
    ""GeometryPreservation"": ""GOOD"",
    ""ComponentPreservation"": ""GOOD"",
    ""ColorIdentityPreservation"": ""EXCELLENT"",
    ""AccentColorLocationPreservation"": ""EXCELLENT"",
    ""MaterialPreservation"": ""GOOD"",
    ""HardwarePreservation"": ""GOOD"",
    ""ScenePreservation"": ""EXCELLENT"",
    ""FramingPreservation"": ""EXCELLENT"",
    ""PhotographicQualityImprovement"": ""MODERATE"",
    ""SharpnessImprovement"": ""GOOD"",
    ""ExposureImprovement"": ""GOOD"",
    ""WhiteBalanceImprovement"": ""GOOD"",
    ""NoiseReduction"": ""GOOD"",
    ""ColorImprovement"": ""GOOD"",
    ""PerspectiveCorrectionApplied"": false,
    ""PerspectiveCorrectionSafe"": true,
    ""UnexpectedAddedDetails"": [],
    ""UnexpectedRemovedDetails"": [],
    ""OverprocessingDetected"": false,
    ""Decision"": ""ACCEPTED"",
    ""Notes"": ""Candidate B preserved furniture structure faithfully with moderate photographic improvement.""
  },
  ""Comparison"": {
    ""MeaningfulFidelityDifferenceDetected"": false,
    ""DifferenceDescription"": ""Both candidates achieve acceptable physical fidelity; Candidate A displays higher sharpness recovery.""
  }
}";

        var report = Phase4C1ComparativeValidationParser.Parse(rawJson, "CAL01");

        Assert.Equal("CAL01", report.CalibrationId);
        Assert.Equal("ACCEPTED", report.CandidateA.Decision);
        Assert.Equal("STRONG", report.CandidateA.PhotographicQualityImprovement);
        Assert.True(report.CandidateA.PerspectiveCorrectionApplied);
        Assert.Equal("ACCEPTED", report.CandidateB.Decision);
        Assert.Equal("MODERATE", report.CandidateB.PhotographicQualityImprovement);
        Assert.False(report.CandidateB.PerspectiveCorrectionApplied);
        Assert.False(report.Comparison.MeaningfulFidelityDifferenceDetected);
        Assert.Contains("higher sharpness recovery", report.Comparison.DifferenceDescription);
    }

    [Fact]
    public async Task Test4_OpenCvValidator_CalculatesPhotoQualityAndPerspectiveMetrics()
    {
        var repoRoot = FindRepoRoot();
        var manifestPath = Path.Combine(repoRoot, "calibration", "phase3", "calibration_manifest.json");
        if (!File.Exists(manifestPath)) return;

        var manifestItems = await Phase3CalibrationService.LoadManifestAsync(manifestPath);
        var cal01 = manifestItems.FirstOrDefault(m => m.CalibrationId == "CAL01");
        if (cal01 == null || !File.Exists(cal01.SourcePath)) return;

        var baselineGen = Path.Combine(repoRoot, "calibration", "phase3", "CAL01", "CAL01__generated_v1.jpg");
        if (!File.Exists(baselineGen)) return;

        var validator = new OpenCvImageValidator();
        var tempDiag = Path.Combine(Path.GetTempPath(), "OpenIMG_Test_Diag_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDiag);

        try
        {
            var analysis = new FurnitureAnalysis
            {
                FurnitureType = "closet cabinet",
                GeometryDescription = "rectangular structure",
                MainColors = new List<string> { "white" }
            };

            var report = await validator.ValidateAsync(cal01.SourcePath, baselineGen, analysis, tempDiag, "CAL01_Test");

            // Verify photo quality metrics are calculated
            Assert.True(report.SharpnessBefore > 0);
            Assert.True(report.SharpnessAfter > 0);
            Assert.True(report.NoiseEstimateBefore > 0);
            Assert.True(report.NoiseEstimateAfter > 0);
            Assert.True(report.LocalContrastBefore > 0);
            Assert.True(report.LocalContrastAfter > 0);
            Assert.True(report.DynamicRangeBefore > 0);
            Assert.True(report.DynamicRangeAfter > 0);
            Assert.True(report.FurnitureGeometryPreservedAfterRectification);
        }
        finally
        {
            if (Directory.Exists(tempDiag))
                Directory.Delete(tempDiag, true);
        }
    }
}
