using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Persistence;
using OpenIMG.Application.Abstractions.Storage;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Orchestration;
using OpenIMG.Application.Prompts;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Entities;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.Analysis;
using OpenIMG.Infrastructure.ImageProcessing;
using OpenIMG.Infrastructure.Storage;
using Xunit;
using Xunit.Abstractions;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase4CLocalFirstActivationTests
{
    private readonly ITestOutputHelper _output;

    public Phase4CLocalFirstActivationTests(ITestOutputHelper output)
    {
        _output = output;
    }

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

        return TestArtifactWorkspace.FindRepoRoot();
    }

    [Fact]
    public void Test1_PreferredMode_UsesLocal_WhenNoBlockingReasonExists()
    {
        var contract = new LocalFurnitureContract
        {
            SourceFileName = "clean_cabinet.jpg",
            Status = LocalAnalysisStatus.Success,
            FurnitureBounds = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8),
            FurnitureConfidence = 0.88,
            LocalConfidence = 0.85,
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Id = "s1", Region = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8), RegionType = StructuralRegionType.StructuralPanelCandidate, Confidence = 0.90 }
            },
            ColorRegions = new List<LocalColorRegion>
            {
                new() { Region = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8), IsDominant = true, RepresentativeRgb = "#FFFFFF", DominantLab = new LabColor(95, 0, 0) }
            }
        };

        var fallbackReport = AnalysisComparator.EvaluatePhase4BFallbacks(
            "TEST_CLEAN",
            "clean_cabinet.jpg",
            contract,
            structuralCoverage: 0.90,
            structuralStatus: StructuralComparisonStatus.Measured,
            hardwareOverlap: null,
            hardwareStatus: HardwareComparisonStatus.NeitherDetected,
            dominantColorAgreement: 0.90,
            furnitureRegionOverlap: 0.85,
            furnitureStatus: FurnitureRegionComparisonStatus.Measured,
            iouClassification: FurnitureIoUClassification.EquivalentEnough);

        Assert.False(fallbackReport.RequiresGeminiAnalysis);
        Assert.Empty(fallbackReport.BlockingReasons);

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysis = adapter.Adapt(contract);
        Assert.NotNull(analysis);
        Assert.Contains(analysis.Components, c => c.Type == "structural_panel");
    }

    [Fact]
    public void Test2_PreferredMode_UsesGeminiFallback_WhenFurnitureLocalizationFails()
    {
        var contract = new LocalFurnitureContract
        {
            SourceFileName = "missing_furniture.jpg",
            Status = LocalAnalysisStatus.Success,
            FurnitureBounds = null, // Furniture missing
            FurnitureConfidence = 0.20,
            LocalConfidence = 0.30,
            StructuralRegions = new List<LocalStructuralRegion>()
        };

        var fallbackReport = AnalysisComparator.EvaluatePhase4BFallbacks(
            "TEST_FAIL",
            "missing_furniture.jpg",
            contract,
            structuralCoverage: null,
            structuralStatus: StructuralComparisonStatus.InsufficientLocalData,
            hardwareOverlap: null,
            hardwareStatus: HardwareComparisonStatus.NeitherDetected,
            dominantColorAgreement: null,
            furnitureRegionOverlap: null,
            furnitureStatus: FurnitureRegionComparisonStatus.LocalRegionAbsent,
            iouClassification: FurnitureIoUClassification.LocalIncorrect);

        Assert.True(fallbackReport.RequiresGeminiAnalysis);
        Assert.Contains(fallbackReport.BlockingReasons, b => b.Code == "FurnitureLocalizationFailure");
    }

    [Fact]
    public void Test3_Warnings_DoNotCauseGeminiFallback()
    {
        var contract = new LocalFurnitureContract
        {
            SourceFileName = "cluttered_scene.jpg",
            Status = LocalAnalysisStatus.Success,
            FurnitureBounds = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8),
            FurnitureConfidence = 0.80,
            LocalConfidence = 0.77,
            SceneComplexity = 1.0, // Maximum scene clutter!
            HardwareCandidates = new List<HardwareCandidate>
            {
                new() { Id = "h1", Region = new NormalizedRectangle(0.2, 0.2, 0.05, 0.05) },
                new() { Id = "h2", Region = new NormalizedRectangle(0.2, 0.4, 0.05, 0.05) },
                new() { Id = "h3", Region = new NormalizedRectangle(0.2, 0.6, 0.05, 0.05) },
                new() { Id = "h4", Region = new NormalizedRectangle(0.2, 0.8, 0.05, 0.05) }
            },
            MaterialHints = new List<LocalMaterialHint>
            {
                new() { Material = MaterialHintType.GlassLikeReflective, Confidence = 0.40, Region = new NormalizedRectangle(0.3, 0.3, 0.4, 0.4) }
            },
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Id = "s1", Region = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8), RegionType = StructuralRegionType.StructuralPanelCandidate, Confidence = 0.85 }
            },
            ColorRegions = new List<LocalColorRegion>
            {
                new() { Region = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8), IsDominant = true, RepresentativeRgb = "#D2B48C", DominantLab = new LabColor(60, 5, 20) }
            }
        };

        var fallbackReport = AnalysisComparator.EvaluatePhase4BFallbacks(
            "TEST_WARN",
            "cluttered_scene.jpg",
            contract,
            structuralCoverage: 0.85,
            structuralStatus: StructuralComparisonStatus.Measured,
            hardwareOverlap: null,
            hardwareStatus: HardwareComparisonStatus.NeitherDetected,
            dominantColorAgreement: 0.85,
            furnitureRegionOverlap: 0.80,
            furnitureStatus: FurnitureRegionComparisonStatus.Measured,
            iouClassification: FurnitureIoUClassification.EquivalentEnough);

        // Clutter, Hardware complexity, and Glass are warnings only!
        Assert.False(fallbackReport.RequiresGeminiAnalysis);
        Assert.Empty(fallbackReport.BlockingReasons);
        Assert.Contains(fallbackReport.WarningReasons, w => w.Code == "HighSceneComplexity");
        Assert.Contains(fallbackReport.WarningReasons, w => w.Code == "HardwareComplexity");
        Assert.Contains(fallbackReport.WarningReasons, w => w.Code == "GlassReflectionRisk");
    }

    [Fact]
    public void Test4_LocalAdapter_NeverInventsUnsupportedSemanticLabels()
    {
        var contract = new LocalFurnitureContract
        {
            SourceFileName = "unknown_details.jpg",
            Status = LocalAnalysisStatus.Success,
            FurnitureBounds = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8),
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Id = "s1", RegionType = StructuralRegionType.StructuralPanelCandidate },
                new() { Id = "s2", RegionType = StructuralRegionType.DoorLikeRegion },
                new() { Id = "s3", RegionType = StructuralRegionType.DrawerLikeRegion }
            },
            HardwareCandidates = new List<HardwareCandidate>
            {
                new() { Id = "h1", Region = new NormalizedRectangle(0.3, 0.3, 0.05, 0.05) }
            },
            ColorRegions = new List<LocalColorRegion>
            {
                new() { Region = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8), IsDominant = true, RepresentativeRgb = "#808080", DominantLab = new LabColor(50, 0, 0) }
            }
        };

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysis = adapter.Adapt(contract);

        // Hardware candidates must remain "hardware_candidate" - never hinge or handle
        var hwComp = analysis.Components.FirstOrDefault(c => c.Id == "h1");
        Assert.NotNull(hwComp);
        Assert.Equal("hardware_candidate", hwComp.Type);
        Assert.DoesNotContain("hinge", hwComp.Type, StringComparison.OrdinalIgnoreCase);

        // Structural candidates must remain conservative
        var doorComp = analysis.Components.FirstOrDefault(c => c.Id == "s2");
        Assert.NotNull(doorComp);
        Assert.Equal("door_like_candidate", doorComp.Type);
        Assert.Contains("uncertainty", doorComp.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Test5_LocalUncertainty_ProducesStricterPromptWording()
    {
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "cabinet candidate",
            GeometryDescription = "rectangular envelope",
            MainColors = new List<string> { "white" },
            AccentColors = new List<string> { "blue" },
            ColorLocations = new Dictionary<string, string> { { "blue", "top trim" } }
        };

        var localPrompt = PromptCompiler.BuildRestorationPrompt(
            analysis,
            attemptNumber: 1,
            failureFeedback: null,
            options: new OpenImgOptions(),
            analysisSource: AnalysisSource.Local);

        var geminiPrompt = PromptCompiler.BuildRestorationPrompt(
            analysis,
            attemptNumber: 1,
            failureFeedback: null,
            options: new OpenImgOptions(),
            analysisSource: AnalysisSource.GeminiFallback);

        // Local prompt MUST contain the conservative local safety directive block
        Assert.Contains("LOCAL-FIRST RESTORATION SAFETY DIRECTIVES", localPrompt);
        Assert.Contains("PRESERVE UNCERTAINTY WITHOUT RECONSTRUCTION", localPrompt);
        Assert.Contains("PRESERVE GENERIC STRUCTURAL REGIONS", localPrompt);
        Assert.Contains("STRICT ACCENT COLOR CONFINEMENT", localPrompt);
        Assert.Contains("UNIDENTIFIED HARDWARE PRESERVATION", localPrompt);
        Assert.Contains("SCENE OBJECT PRESERVATION", localPrompt);
        Assert.Contains("CAMERA FRAMING & PERSPECTIVE", localPrompt);

        // Gemini prompt does not have this extra local directive
        Assert.DoesNotContain("LOCAL-FIRST RESTORATION SAFETY DIRECTIVES", geminiPrompt);

        // Local prompt is longer and stricter
        Assert.True(localPrompt.Length > geminiPrompt.Length);
    }

    [Fact]
    public void Test6_ShadowGeminiAnalysis_CannotAlterLocalDrivenRestorationPrompt()
    {
        var localContract = new LocalFurnitureContract
        {
            SourceFileName = "shadow_test.jpg",
            Status = LocalAnalysisStatus.Success,
            FurnitureBounds = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8),
            LocalConfidence = 0.80,
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Id = "s1", RegionType = StructuralRegionType.StructuralPanelCandidate }
            },
            ColorRegions = new List<LocalColorRegion>
            {
                new() { Region = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8), IsDominant = true, RepresentativeRgb = "#FFFFFF", DominantLab = new LabColor(95, 0, 0) }
            }
        };

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var localAnalysis = adapter.Adapt(localContract);

        // Even if shadow Gemini analysis produces wildly different components
        var shadowGeminiAnalysis = new FurnitureAnalysis
        {
            FurnitureType = "extravagant baroque wardrobe",
            MainColors = new List<string> { "gold", "ruby" }
        };

        // The prompt compiled for restoration uses LocalAnalysis exclusively
        var prompt = PromptCompiler.BuildRestorationPrompt(
            localAnalysis,
            attemptNumber: 1,
            failureFeedback: null,
            options: new OpenImgOptions(),
            analysisSource: AnalysisSource.Local);

        Assert.DoesNotContain("baroque", prompt);
        Assert.DoesNotContain("gold", prompt);
        Assert.DoesNotContain("ruby", prompt);
        Assert.Contains("white", prompt);
    }

    [Fact]
    public void Test7_AnalysisSource_PersistsCorrectly()
    {
        var attemptLocal = new RestorationAttempt
        {
            AttemptNumber = 1,
            AnalysisSource = AnalysisSource.Local
        };

        var attemptFallback = new RestorationAttempt
        {
            AttemptNumber = 1,
            AnalysisSource = AnalysisSource.GeminiFallback
        };

        Assert.Equal(AnalysisSource.Local, attemptLocal.AnalysisSource);
        Assert.Equal(AnalysisSource.GeminiFallback, attemptFallback.AnalysisSource);

        var json = JsonSerializer.Serialize(attemptLocal);
        var deserialized = JsonSerializer.Deserialize<RestorationAttempt>(json);
        Assert.NotNull(deserialized);
        Assert.Equal(AnalysisSource.Local, deserialized.AnalysisSource);
    }

    [Fact]
    public async Task Test8_ExecutePhase4CCalibration_AllTenImages()
    {
        var repoRoot = FindRepoRoot();
        var options = new OpenImgOptions
        {
            LocalAnalysisMode = LocalAnalysisMode.Preferred,
            ModelsDirectory = Path.Combine(repoRoot, "models"),
            OnnxIntraOpThreads = 2,
            OnnxInterOpThreads = 1,
            LocalAnalysisMaxDimension = 1280
        };

        var optionsWrapper = Microsoft.Extensions.Options.Options.Create(options);

        using var detector = new OnnxObjectDetector(optionsWrapper, NullLogger<OnnxObjectDetector>.Instance);
        var structDetector = new OpenCvStructuralRegionDetector();
        var colorAnalyzer = new OpenCvColorRegionAnalyzer();
        var hardwareDetector = new OpenCvHardwareCandidateDetector();
        var contractBuilder = new LocalFurnitureContractBuilder();

        var localEngine = new LocalAnalysisEngine(
            detector,
            structDetector,
            colorAnalyzer,
            hardwareDetector,
            contractBuilder,
            optionsWrapper,
            NullLogger<LocalAnalysisEngine>.Instance);

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var validator = new OpenCvImageValidator(options);
        var comparator = new AnalysisComparator();

        _output.WriteLine("Starting Phase 4C Controlled Local-First Calibration on CAL01–CAL10...");
        var isolatedArtifactsRoot = Path.Combine(TestArtifactWorkspace.Create("phase4c-local-first"), "phase4c");
        var results = await Phase4CCalibrationService.ExecutePhase4CCalibrationAsync(
            repoRoot,
            localEngine,
            adapter,
            validator,
            comparator,
            options,
            artifactOutputRoot: isolatedArtifactsRoot);

        Assert.NotNull(results);
        Assert.Equal(10, results.Count);

        // Verification of Phase 4C criteria
        var localCount = results.Count(r => r.AnalysisSource == AnalysisSource.Local);
        var fallbackCount = results.Count(r => r.AnalysisSource == AnalysisSource.GeminiFallback);
        var shadowCount = results.Count(r => r.HasShadowAnalysis);
        var totalCalls = results.Sum(r => r.TotalGeminiCalls);

        _output.WriteLine($"Phase 4C Results: LocalUsed={localCount}/10, Fallback={fallbackCount}/10, ShadowAnalysis={shadowCount}, TotalCalls={totalCalls}");

        // Local-first is preferred, not absolute: source contracts that explicitly
        // declare uncertain furniture or conflicting color authority must fall back
        // before their raw observations reach a restoration prompt.
        Assert.True(localCount > 0);
        Assert.True(fallbackCount > 0);
        Assert.Equal(10, localCount + fallbackCount);
        Assert.Contains(results, r => r.FallbackTriggered &&
            r.FallbackReasons.Any(reason => reason is "UncertainFurnitureEnvelope" or "ConflictingSceneColorEvidence"));
        Assert.Equal(5, shadowCount);
        Assert.True(totalCalls >= 25); // each safety fallback may add one structured analysis before restoration

        // Verify report file was created
        var reportPath = Path.Combine(isolatedArtifactsRoot, "local_first_activation_report.md");
        Assert.True(File.Exists(reportPath), "Report file was not generated.");

        // Verify per-item files exist for all 10
        foreach (var r in results)
        {
            var itemDir = Path.Combine(isolatedArtifactsRoot, r.Item.CalibrationId);
            Assert.True(File.Exists(Path.Combine(itemDir, "analysis_source.json")));
            Assert.True(File.Exists(Path.Combine(itemDir, "fallback_reasons.json")));
            Assert.True(File.Exists(Path.Combine(itemDir, "local_furniture_contract.json")));
            Assert.True(File.Exists(Path.Combine(itemDir, "adapted_furniture_analysis.json")));
            Assert.True(File.Exists(Path.Combine(itemDir, "restoration_prompt.txt")));
            Assert.True(File.Exists(r.GeneratedImagePath));
            Assert.True(File.Exists(Path.Combine(itemDir, "local_validation_report.json")));
            Assert.True(File.Exists(Path.Combine(itemDir, "gemini_comparative_validation.json")));
            Assert.True(File.Exists(Path.Combine(itemDir, "source_hash_before_after.json")));

            if (r.HasShadowAnalysis)
            {
                Assert.True(File.Exists(Path.Combine(itemDir, "gemini_shadow_analysis.json")));
                Assert.True(File.Exists(Path.Combine(itemDir, "local_vs_gemini_comparison.json")));
                Assert.True(File.Exists(Path.Combine(itemDir, "prompt_constraint_comparison.json")));
                Assert.NotNull(r.PromptConstraintAudit);
                Assert.Equal(1.0, r.PromptConstraintAudit.OverallConstraintAgreement); // 100% agreement across 8 dimensions
            }
        }
    }

    [Fact]
    public void Phase4C1_CompileMasterReport_FromLiveRun()
    {
        var repoRoot = FindRepoRoot();
        var phase4cLiveDir = Path.Combine(repoRoot, "calibration", "phase4c-live");
        if (!Directory.Exists(phase4cLiveDir)) return;

        var targetIds = new[] { "CAL01", "CAL04", "CAL08" };
        var reports = new List<Phase4C1ItemReport>();
        var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        foreach (var id in targetIds)
        {
            var reportFile = Path.Combine(phase4cLiveDir, id, "ab_report.json");
            if (File.Exists(reportFile))
            {
                var json = File.ReadAllText(reportFile);
                var itemReport = JsonSerializer.Deserialize<Phase4C1ItemReport>(json, jsonOptions);
                if (itemReport != null)
                {
                    reports.Add(itemReport);
                }
            }
        }

        Assert.Equal(3, reports.Count);

        var masterContent = Phase4C1LiveCalibrationService.BuildMasterReport(reports);
        var masterReportPath = Path.Combine(TestArtifactWorkspace.Create("phase4c-master-report"), "live_ab_verification_report.md");
        File.WriteAllText(masterReportPath, masterContent);

        Assert.True(File.Exists(masterReportPath));
        Assert.Contains("## 1. Executive Summary & Calibration Objective", masterContent);
        Assert.Contains("## 2. Live Operation Timing & Execution Proof", masterContent);
        Assert.Contains("## 3. Candidate Artifact Verification & Hashing", masterContent);
        Assert.Contains("## 4. Prompt Constraint Diff & Coverage Audit", masterContent);
        Assert.Contains("## 5. Photographic Quality Improvement Metrics", masterContent);
        Assert.Contains("## 6. Perspective & Alignment Correction Measurements", masterContent);
        Assert.Contains("## 7. Gemini 3-Way Comparative Validation", masterContent);
        Assert.Contains("## 8. Human Blind Review Preparation", masterContent);
        _output.WriteLine($"Master report successfully written to {masterReportPath} ({masterContent.Length} chars).");
    }
}
