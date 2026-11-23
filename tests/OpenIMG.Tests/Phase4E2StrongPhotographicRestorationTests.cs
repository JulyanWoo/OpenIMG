using System;
using System.Collections.Generic;
using System.IO;
using OpenCvSharp;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Prompts;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;

namespace OpenIMG.Tests;

[Collection("Phase4Integration")]
[Trait("Category", TestCategories.Calibration)]
public class Phase4E2StrongPhotographicRestorationTests
{
    [Fact]
    public void Test1_PoorSharpness_MapsToStrongerRestorationIntent()
    {
        var assessment = new LocalImageQualityAssessment
        {
            SharpnessScore = 75.0,
            SharpnessLevel = "VeryLow",
            ContrastScore = 38.0,
            ContrastLevel = "Low"
        };

        var intent = assessment.MapToRestorationIntent(PhotographicEnhancementProfile.Strong);

        Assert.Equal(RestorationIntensity.Strong, intent.DeblurStrength);
        Assert.Equal(RestorationIntensity.Strong, intent.ContrastRecovery);
    }

    [Fact]
    public void Test2_GoodSharpness_DoesNotForceDeblur()
    {
        var assessment = new LocalImageQualityAssessment
        {
            SharpnessScore = 2200.0,
            SharpnessLevel = "Good",
            ContrastScore = 72.0,
            ContrastLevel = "Good"
        };

        var intent = assessment.MapToRestorationIntent(PhotographicEnhancementProfile.Strong);

        Assert.Equal(RestorationIntensity.None, intent.DeblurStrength);
    }

    [Fact]
    public void Test3_LowContrast_MapsToContrastRecovery()
    {
        var assessment = new LocalImageQualityAssessment
        {
            SharpnessScore = 800.0,
            SharpnessLevel = "Moderate",
            ContrastScore = 32.0,
            ContrastLevel = "Low",
            DynamicRangeSpan = 140.0,
            DynamicRangeLevel = "Low"
        };

        var intent = assessment.MapToRestorationIntent(PhotographicEnhancementProfile.Strong);

        Assert.Equal(RestorationIntensity.Strong, intent.ContrastRecovery);
    }

    [Fact]
    public void Test4_ColorCastCorrection_DoesNotChangeMaterialHueIdentity()
    {
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "cabinet",
            GeometryDescription = "standard rectangular unit",
            MainColors = new List<string> { "dark brown" },
            SceneColorReferences = new List<SceneColorReference>
            {
                new()
                {
                    Role = "Wall",
                    HueFamily = "warm_beige",
                    WarmCoolBias = "Warm",
                    Protected = true,
                    Region = new ProtectedRegion { X = 0.1, Y = 0.1, Width = 0.3, Height = 0.3 }
                }
            }
        };

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong
        };

        var prompt = PromptCompiler.BuildRestorationPrompt(analysis, options: options);

        // Asserts color revival without recoloring
        Assert.Contains("Restore and revive authentic colors—do NOT recolor", prompt);
        Assert.Contains("Designed Color Preservation", prompt);
        Assert.Contains("Brown wood must remain brown wood", prompt);
        Assert.Contains("Do not flatten warm surfaces into neutral grey", prompt);
        Assert.Contains("PRESERVE its Warm color identity", prompt);
    }

    [Fact]
    public void Test5_SafeTemporarySceneObject_IncludedInCleanupPrompt()
    {
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "kitchen",
            GeometryDescription = "countertop with cabinets",
            SceneObjects = new List<SceneObject>
            {
                new()
                {
                    Id = "loose_bag_1",
                    Description = "plastic grocery bag on countertop",
                    Classification = SceneClassification.RemovableClutter,
                    Occlusion = OcclusionType.SceneOnly,
                    IsRemovable = true,
                    Confidence = 0.95
                }
            }
        };

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly
        };

        var prompt = PromptCompiler.BuildRestorationPrompt(analysis, options: options);

        Assert.Contains("SCENE CLEANUP - REQUIRED (SafeTemporaryOnly)", prompt);
        Assert.Contains("plastic grocery bag on countertop", prompt);
        Assert.Contains("High-confidence removable-object candidates identified", prompt);
    }

    [Fact]
    public void Test6_UncertainObject_CannotBeIncludedInCleanupPrompt()
    {
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "wardrobe",
            GeometryDescription = "bedroom wardrobe",
            SceneObjects = new List<SceneObject>
            {
                new()
                {
                    Id = "box_candidate",
                    Description = "uncertain box or drawer insert",
                    Classification = SceneClassification.Uncertain,
                    Occlusion = OcclusionType.FurniturePartiallyOccluded,
                    IsRemovable = false,
                    Confidence = 0.40
                }
            }
        };

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly
        };

        var prompt = PromptCompiler.BuildRestorationPrompt(analysis, options: options);

        // Local analysis candidates are supporting evidence, never the cleanup switch.
        Assert.Contains("SCENE CLEANUP - REQUIRED (SafeTemporaryOnly)", prompt);
        Assert.DoesNotContain("High-confidence removable-object candidates identified", prompt);
        Assert.DoesNotContain("box_candidate", prompt);
    }

    [Fact]
    public void SafeTemporaryCleanup_IsRequiredEvenWhenLocalAnalysisHasNoTargets()
    {
        var prompt = PromptCompiler.BuildRestorationPrompt(
            new FurnitureAnalysis(),
            options: new OpenImgOptions
            {
                PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong,
                SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly
            });

        Assert.Contains("SCENE CLEANUP - REQUIRED", prompt);
        Assert.Contains("This cleanup is required even when local analysis detects no removable objects.", prompt);
        Assert.DoesNotContain("You may remove it only", prompt);
    }

    [Fact]
    public void DisabledSceneCleanup_DoesNotAskForObjectRemoval()
    {
        var prompt = PromptCompiler.BuildRestorationPrompt(
            new FurnitureAnalysis(),
            options: new OpenImgOptions
            {
                PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong,
                SceneCleanupMode = SceneCleanupMode.Disabled
            });

        Assert.Contains("SCENE CLEANUP: Disabled", prompt);
        Assert.DoesNotContain("SCENE CLEANUP - REQUIRED", prompt);
    }

    [Fact]
    public void Test7_PermanentDetail_CannotBeRemoved()
    {
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "kitchen",
            GeometryDescription = "kitchen wall with switch",
            SceneObjects = new List<SceneObject>
            {
                new()
                {
                    Id = "bottle_1",
                    Description = "empty water bottle",
                    Classification = SceneClassification.RemovableClutter,
                    Occlusion = OcclusionType.SceneOnly,
                    IsRemovable = true,
                    Confidence = 0.98
                }
            },
            PersistentSceneDetails = new List<SceneDetailCandidate>
            {
                new()
                {
                    CandidateId = "detail_1",
                    Region = new ProtectedRegion { X = 0.85, Y = 0.45, Width = 0.05, Height = 0.05 },
                    Strict = true
                }
            }
        };

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly
        };

        var prompt = PromptCompiler.BuildRestorationPrompt(analysis, options: options);

        Assert.Contains("PERMANENT DETAIL PRESERVATION: Do NOT remove electrical switches, outlets, countertops, sinks, integrated appliances, cabinet handles, hinges, hardware, installed decorations, fixed architectural elements, or persistent scene details", prompt);
        Assert.Contains("PERSISTENT SCENE DETAIL PRESERVATION", prompt);
    }

    [Fact]
    public void Test8_PoorSource_NearIdenticalCandidate_ProducesInsufficientPhotographicImprovement()
    {
        var sourceQuality = new LocalImageQualityAssessment
        {
            SharpnessScore = 85.0,
            SharpnessLevel = "VeryLow",
            ContrastScore = 32.0,
            ContrastLevel = "Low",
            HazeScore = 65.0,
            HazeLevel = "High"
        };

        var report = new LocalValidationReport
        {
            StructuralSimilarity = 0.9985,
            SharpnessGain = 0.02,
            ContrastGain = 0.01,
            DynamicRangeGain = 1.0,
            HazeReduction = 1.0
        };

        var assessment = OpenCvQualityAnalyzer.AssessImprovement(sourceQuality, report);
        Assert.Equal(PhotographicImprovementAssessment.Insufficient, assessment);

        // Verify ValidationDecisionEngine flags InsufficientPhotographicImprovement as Warning (NeedsReview)
        var options = new OpenImgOptions();
        var engine = new ValidationDecisionEngine(options);

        var reportWithEvidence = new LocalValidationReport
        {
            RegistrationModel = RegistrationModel.Translation,
            RegistrationConfidence = 0.98,
            StructuralSimilarity = 0.9985,
            EdgeSimilarity = 0.95,
            SilhouetteSimilarity = 0.98,
            LargestChangedRegionPercentage = 0.01,
            ProtectedAreaChangedPercentage = 0.01,
            Evidences = new List<ValidationEvidence>
            {
                new()
                {
                    Category = ValidationEvidenceCategory.ImageQuality,
                    Type = "InsufficientPhotographicImprovement",
                    Score = 0.9985,
                    Threshold = 0.995,
                    Severity = ValidationSeverity.Warning,
                    Passed = false,
                    Message = "Insufficient photographic improvement on degraded source."
                }
            }
        };

        var decision = engine.EvaluateLocalReport(reportWithEvidence, out var evidences);

        // Must be NeedsReview, NOT Accepted (cannot auto-accept unchanged bad source)
        // and NOT Rejected (not a hallucination/fidelity failure)
        Assert.Equal(ValidationDecision.NeedsReview, decision);
        Assert.Contains(evidences, e => e.Type == "InsufficientPhotographicImprovement" && e.Severity == ValidationSeverity.Warning);
    }

    [Fact]
    public void Test9_GoodSource_SmallImprovement_DoesNotProduceFalseInsufficiency()
    {
        var sourceQuality = new LocalImageQualityAssessment
        {
            SharpnessScore = 1850.0,
            SharpnessLevel = "Good",
            ContrastScore = 75.0,
            ContrastLevel = "Good",
            HazeScore = 12.0,
            HazeLevel = "None"
        };

        var report = new LocalValidationReport
        {
            StructuralSimilarity = 0.97,
            SharpnessGain = 0.04,
            ContrastGain = 0.02,
            DynamicRangeGain = 3.0,
            HazeReduction = 2.0
        };

        var assessment = OpenCvQualityAnalyzer.AssessImprovement(sourceQuality, report);
        Assert.NotEqual(PhotographicImprovementAssessment.Insufficient, assessment);
        Assert.Equal(PhotographicImprovementAssessment.Moderate, assessment);
    }

    [Fact]
    public void Test10_StrongPhotographicChange_DoesNotAutomaticallyBecomeStructuralFailure()
    {
        var options = new OpenImgOptions();
        var engine = new ValidationDecisionEngine(options);

        // Candidate with strong photographic enhancements (edge sharpening, contrast increase)
        // but strict physical geometry preserved
        var report = new LocalValidationReport
        {
            RegistrationModel = RegistrationModel.Translation,
            RegistrationConfidence = 0.95,
            StructuralSimilarity = 0.88,
            EdgeSimilarity = 0.82,
            FurnitureEdgePrecision = 0.80,
            FurnitureEdgeRecall = 0.85,
            SilhouetteSimilarity = 0.94,
            LargestChangedRegionPercentage = 0.04,
            ProtectedAreaChangedPercentage = 0.03,
            ProtectedEdgeAlignedAreaChangedPercentage = 0.08,
            PhotographicEdgeEnhancementDetected = true,
            SharpnessGain = 0.45,
            ContrastGain = 0.22,
            HazeReduction = 18.0,
            PhotographicImprovement = PhotographicImprovementAssessment.Strong
        };

        var decision = engine.EvaluateLocalReport(report, out var evidences);

        // Strong restoration must be Accepted when structural thresholds are respected
        Assert.Equal(ValidationDecision.Accepted, decision);
        Assert.DoesNotContain(evidences, e => e.Severity == ValidationSeverity.Critical && !e.Passed);
    }

    [Fact]
    public async Task Test11_ExecutePhase4E2LiveRegression_Cal03_Cal06_Cal09()
    {
        var sourceRepoRoot = FindRepoRoot();
        var cal03SourcePath = @"E:\IMAGENES TEST\20171020_191255.jpg";
        if (!File.Exists(cal03SourcePath))
        {
            return;
        }

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict,
            PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong,
            SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly,
            ComparativeValidationMode = ComparativeValidationMode.Conditional
        };

        var validator = new OpenCvImageValidator(options);
        var decisionEngine = new ValidationDecisionEngine(options);
        var policy = new RemoteValidationPolicy(options);
        var adapter = new OpenIMG.Application.Analysis.LocalToFurnitureAnalysisAdapter();
        var compactor = new OpenIMG.Application.Analysis.LocalPromptCompactor();
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<Phase4E2LiveRestorationService>.Instance;

        var service = new Phase4E2LiveRestorationService(
            validator,
            decisionEngine,
            policy,
            adapter,
            compactor,
            options,
            logger);

        var testRoot = Path.Combine(Path.GetTempPath(), "OpenIMG-Phase4E2-Test", Guid.NewGuid().ToString("N"));
        try
        {
            var manifestDestination = Path.Combine(testRoot, "calibration", "phase3", "calibration_manifest.json");
            Directory.CreateDirectory(Path.GetDirectoryName(manifestDestination)!);
            File.Copy(Path.Combine(sourceRepoRoot, "calibration", "phase3", "calibration_manifest.json"), manifestDestination);

            var results = await service.ExecutePhase4E2RegressionAsync(testRoot);

            Assert.Equal(3, results.Count);

            foreach (var r in results)
            {
                Assert.True(File.Exists(r.NewCandidatePath), $"Candidate missing for {r.CalibrationId}");
                Assert.NotEqual(r.BaselineCandidateSha256, r.NewCandidateSha256);
                Assert.True(r.StructuralSimilarity >= 0.70, $"{r.CalibrationId} SSIM failed threshold");
                Assert.True(r.EdgeSimilarity >= 0.65, $"{r.CalibrationId} EdgeSim failed threshold");
                Assert.True(r.SilhouetteSimilarity >= 0.75, $"{r.CalibrationId} Silhouette failed threshold");
                Assert.Equal(r.Barrier3Decision, r.FinalDecision);
                Assert.False(r.Barrier3Decision == ValidationDecision.Accepted &&
                             r.PhotographicImprovement == PhotographicImprovementAssessment.Insufficient,
                    $"{r.CalibrationId} cannot be accepted when photographic restoration is insufficient.");
            }

            var reportPath = Path.Combine(testRoot, "calibration", "phase4e2", "strong_photographic_restoration_report.md");
            Assert.True(File.Exists(reportPath));
        }
        finally
        {
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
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
        return Directory.GetCurrentDirectory();
    }
}
