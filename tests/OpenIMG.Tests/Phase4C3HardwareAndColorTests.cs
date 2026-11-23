using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Prompts;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.Analysis;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase4C3HardwareAndColorTests
{
    // =========================================================================
    // HARDWARE CARDINALITY & ASYMMETRY TESTS
    // =========================================================================

    [Fact]
    public void OneRightSideMechanism_RemainsOne_AndDerivesLeftAbsence()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8),
            HardwareCandidates = new List<HardwareCandidate>
            {
                new()
                {
                    Id = "hw_right_strut",
                    Region = new NormalizedRectangle(0.82, 0.30, 0.05, 0.15),
                    Orientation = "vertical",
                    GeometryType = "small_elongated_segment",
                    Confidence = 0.80
                }
            }
        };

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysis = adapter.Adapt(contract);

        // One right-side mechanism remains exactly one
        var singleton = analysis.ComponentCardinalityConstraints.FirstOrDefault(c => c.IsSingletonMechanism);
        Assert.NotNull(singleton);
        Assert.Equal(1, singleton.MinimumAllowedCount);
        Assert.Equal(1, singleton.MaximumAllowedCount);
        Assert.Equal("Right", singleton.Side);
        Assert.Equal("elongated hardware mechanism candidate", singleton.Category);

        // Zero matching hardware in paired opposite region is derived
        var absence = analysis.HardwareAbsenceConstraints.FirstOrDefault(a => a.Side == "Left");
        Assert.NotNull(absence);
        Assert.Equal(0, absence.ObservedCount);
        Assert.True(absence.Strict);
        Assert.Equal("elongated_hardware_mechanism", absence.HardwareFamily);
    }

    [Fact]
    public void MirroredLeftSideDuplicate_DetectedByHardwareAbsenceValidator()
    {
        using var orig = new Mat(300, 300, MatType.CV_8UC1, new Scalar(200));
        using var rest = new Mat(300, 300, MatType.CV_8UC1, new Scalar(200));

        // In restored image, draw an elongated vertical hardware strut on the left side
        Cv2.Rectangle(rest, new Rect(30, 80, 10, 80), new Scalar(20), -1);

        var analysis = new FurnitureAnalysis
        {
            HardwareAbsenceConstraints = new List<HardwareAbsenceConstraint>
            {
                new()
                {
                    ConstraintId = "hardware_absence_left",
                    Region = new ProtectedRegion { X = 0.08, Y = 0.20, Width = 0.10, Height = 0.40 },
                    Side = "Left",
                    ObservedCount = 0,
                    Strict = true,
                    Confidence = 0.90
                }
            }
        };

        var evidences = OpenCvHardwareAbsenceValidator.Validate(orig, rest, analysis);

        Assert.NotEmpty(evidences);
        var violation = evidences.FirstOrDefault(e => e.Type == "HardwareAbsenceViolated");
        Assert.NotNull(violation);
        Assert.Equal(ValidationSeverity.Critical, violation.Severity);
        Assert.False(violation.Passed);
    }

    [Fact]
    public void SingletonHardware_SurvivesPromptCompaction_Individually()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8),
            HardwareCandidates = new List<HardwareCandidate>
            {
                // Singleton right-side mechanism
                new()
                {
                    Id = "hw_right_strut",
                    Region = new NormalizedRectangle(0.82, 0.30, 0.05, 0.15),
                    Orientation = "vertical",
                    GeometryType = "small_elongated_segment",
                    Confidence = 0.80
                },
                // Repeated handles on drawer stack
                new()
                {
                    Id = "handle_1",
                    Region = new NormalizedRectangle(0.30, 0.40, 0.10, 0.03),
                    Orientation = "horizontal",
                    GeometryType = "small_elongated_segment",
                    Confidence = 0.70
                },
                new()
                {
                    Id = "handle_2",
                    Region = new NormalizedRectangle(0.30, 0.50, 0.10, 0.03),
                    Orientation = "horizontal",
                    GeometryType = "small_elongated_segment",
                    Confidence = 0.70
                }
            }
        };

        var compactor = new LocalPromptCompactor();
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var report = compactor.Compact(contract, adapter.Adapt(contract));

        // Singleton right strut must NOT be inside assembly_hardware_candidates
        var hwAssembly = report.Assemblies.FirstOrDefault(a => a.AssemblyId == "assembly_hardware_candidates");
        Assert.NotNull(hwAssembly);
        Assert.DoesNotContain("hw_right_strut", hwAssembly.MemberRegionIds);
        Assert.Contains("handle_1", hwAssembly.MemberRegionIds);
        Assert.Contains("handle_2", hwAssembly.MemberRegionIds);

        // Singleton right strut survived as individual critical region
        Assert.Contains("hw_right_strut", report.IndividualCriticalRegionIds);
    }

    // =========================================================================
    // SCENE COLOR IDENTITY TESTS
    // =========================================================================

    [Fact]
    public void BeigeSurface_Brighter_SameHueFamily_Passes()
    {
        // Original warm beige wall: BGR = (181, 187, 192)
        using var orig = new Mat(100, 100, MatType.CV_8UC3, new Scalar(181, 187, 192));
        // Restored warm beige wall (brighter exposure, preserving warm hue): BGR = (208, 215, 221)
        using var rest = new Mat(100, 100, MatType.CV_8UC3, new Scalar(208, 215, 221));

        var sceneRefs = new List<SceneColorReference>
        {
            new()
            {
                RegionId = "wall_beige",
                Region = new ProtectedRegion { X = 0.1, Y = 0.1, Width = 0.8, Height = 0.8 },
                WarmCoolBias = "Warm",
                HueFamily = "warm_beige_taupe",
                Confidence = 0.90,
                Protected = true,
                ProhibitNeutralization = true
            }
        };

        var metrics = OpenCvSceneColorValidator.Validate(orig, rest, sceneRefs);

        Assert.True(metrics.ColorIdentityPreserved);
        Assert.DoesNotContain(metrics.Evidences, e => !e.Passed);
        Assert.True(metrics.LightnessChange > 0); // Exposure improved
    }

    [Fact]
    public void BeigeSurface_NeutralizedToGreyWhite_FailsWithCriticalEvidence()
    {
        // Original warm beige wall: BGR = (181, 187, 192)
        using var orig = new Mat(100, 100, MatType.CV_8UC3, new Scalar(181, 187, 192));
        // Restored bleached neutral grey/white: BGR = (223, 225, 226) (B ≈ G ≈ R)
        using var rest = new Mat(100, 100, MatType.CV_8UC3, new Scalar(223, 225, 226));

        var sceneRefs = new List<SceneColorReference>
        {
            new()
            {
                RegionId = "wall_beige",
                Region = new ProtectedRegion { X = 0.1, Y = 0.1, Width = 0.8, Height = 0.8 },
                WarmCoolBias = "Warm",
                HueFamily = "warm_beige_taupe",
                Confidence = 0.90,
                Protected = true,
                ProhibitNeutralization = true
            }
        };

        var metrics = OpenCvSceneColorValidator.Validate(orig, rest, sceneRefs);

        Assert.False(metrics.ColorIdentityPreserved);
        var violation = metrics.Evidences.FirstOrDefault(e => e.Type == "PermanentSceneColorIdentityChanged");
        Assert.NotNull(violation);
        Assert.Equal(ValidationSeverity.Critical, violation.Severity);
        Assert.False(violation.Passed);
    }

    [Fact]
    public void ShadowOrReflectionRegion_NotUsedAsStableSceneColorReference()
    {
        // Deep shadow image (L* < 20)
        using var darkImg = new Mat(100, 100, MatType.CV_8UC3, new Scalar(15, 15, 15));
        var analyzer = new OpenCvSceneColorAnalyzer();
        var refs = analyzer.ExtractSceneColorReferences(darkImg, new NormalizedRectangle(0.2, 0.2, 0.6, 0.4));

        // Dark shadows must not produce confident scene color references
        Assert.Empty(refs);
    }

    [Fact]
    public void WallColorReference_SurvivesPromptCompilation()
    {
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "cabinet",
            SceneColorReferences = new List<SceneColorReference>
            {
                new()
                {
                    RegionId = "wall_main",
                    Region = new ProtectedRegion { X = 0.2, Y = 0.65, Width = 0.6, Height = 0.25 },
                    Role = "Wall",
                    HueFamily = "warm_beige_taupe",
                    WarmCoolBias = "Warm",
                    Protected = true
                }
            }
        };

        var prompt = PromptCompiler.BuildRestorationPrompt(analysis, options: new OpenImgOptions { RestorationProfile = "HighQualityConservative" });

        Assert.Contains("PERMANENT SCENE SURFACE COLOR PRESERVATION:", prompt);
        Assert.Contains("warm_beige_taupe", prompt);
        Assert.Contains("STRICT PROHIBITION: Do NOT neutralize", prompt);
    }

    // =========================================================================
    // DECISION ENGINE TESTS
    // =========================================================================

    [Fact]
    public void CriticalHardwareAddition_PreventsAcceptance_EvenWithHighSharpness()
    {
        var engine = new ValidationDecisionEngine(new OpenImgOptions());

        var report = new LocalValidationReport
        {
            RegistrationModel = RegistrationModel.Similarity,
            RegistrationConfidence = 0.95,
            StructuralSimilarity = 0.96, // Extremely high SSIM
            EdgeSimilarity = 0.95,
            EdgePrecision = 0.95,
            EdgeRecall = 0.98,
            SharpnessAfter = 350.0, // Extremely high sharpness
            Evidences = new List<ValidationEvidence>
            {
                new()
                {
                    Category = ValidationEvidenceCategory.Structural,
                    Type = "HardwareAbsenceViolated",
                    Severity = ValidationSeverity.Critical,
                    Passed = false,
                    Message = "Unexpected duplicated hardware detected in protected absence region."
                }
            }
        };

        var decision = engine.EvaluateLocalReport(report, out var evaluatedEvidences);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.Contains(evaluatedEvidences, e => e.Type == "HardwareAbsenceViolated" && e.Severity == ValidationSeverity.Critical);
    }

    [Fact]
    public void CriticalSceneColorIdentityShift_PreventsAcceptance_EvenWithHighSSIM()
    {
        var engine = new ValidationDecisionEngine(new OpenImgOptions());

        var report = new LocalValidationReport
        {
            RegistrationModel = RegistrationModel.Similarity,
            RegistrationConfidence = 0.95,
            StructuralSimilarity = 0.95,
            EdgeSimilarity = 0.94,
            EdgePrecision = 0.92,
            EdgeRecall = 0.97,
            SharpnessAfter = 280.0,
            Evidences = new List<ValidationEvidence>
            {
                new()
                {
                    Category = ValidationEvidenceCategory.Diagnostic,
                    Type = "PermanentSceneColorIdentityChanged",
                    Severity = ValidationSeverity.Critical,
                    Passed = false,
                    Message = "Permanent scene surface color bleached to neutral white."
                }
            }
        };

        var decision = engine.EvaluateLocalReport(report, out var evaluatedEvidences);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.Contains(evaluatedEvidences, e => e.Type == "PermanentSceneColorIdentityChanged" && e.Severity == ValidationSeverity.Critical);
    }
}
