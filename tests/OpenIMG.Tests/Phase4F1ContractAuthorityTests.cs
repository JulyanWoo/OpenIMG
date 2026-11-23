using OpenCvSharp;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Prompts;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using Xunit;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase4F1ContractAuthorityTests
{
    [Fact]
    public void Test01_LowConfidenceFurnitureEnvelope_CannotBecomeStrict()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.80, 0.26, 0.20, 0.74),
            FurnitureConfidence = 0.50,
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Region = new NormalizedRectangle(0.80, 0.30, 0.15, 0.60), Confidence = 0.50, RegionType = StructuralRegionType.VerticalDivision }
            }
        };

        var detector = new LocalContractConflictDetector();
        var report = detector.DetectAndResolveConflicts(contract);

        Assert.True(report.HasLowCoverageEnvelope);
        Assert.Equal(ConstraintAuthority.Uncertain, report.EnvelopeAuthority);
        Assert.Contains(report.Conflicts, c => c.ConflictType == "LowCoverageFurnitureEnvelope");
        var record = report.AuthorityRecords.Single(r => r.ConstraintId == "furniture_envelope");
        Assert.Equal(ConstraintAuthority.Uncertain, record.Authority);
    }

    [Fact]
    public void Test02_HighConfidenceFurnitureEnvelope_MayBecomeStrict()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.08, 0.10, 0.84, 0.80),
            FurnitureConfidence = 0.88,
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Region = new NormalizedRectangle(0.10, 0.15, 0.35, 0.70), Confidence = 0.85, RegionType = StructuralRegionType.DoorLikeRegion },
                new() { Region = new NormalizedRectangle(0.50, 0.15, 0.35, 0.70), Confidence = 0.85, RegionType = StructuralRegionType.DoorLikeRegion }
            }
        };

        var detector = new LocalContractConflictDetector();
        var report = detector.DetectAndResolveConflicts(contract);

        Assert.False(report.HasLowCoverageEnvelope);
        Assert.Equal(ConstraintAuthority.Strict, report.EnvelopeAuthority);
        var record = report.AuthorityRecords.Single(r => r.ConstraintId == "furniture_envelope");
        Assert.Equal(ConstraintAuthority.Strict, record.Authority);
    }

    [Fact]
    public void Test03_SemanticColor_ConflictingWithMeasuredLab_IsDowngraded()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.10, 0.10, 0.80, 0.80),
            SceneColorReferences = new List<SceneColorReference>
            {
                new()
                {
                    RegionId = "scene_wall_sample",
                    Role = "Wall",
                    HueFamily = "warm_beige_taupe",
                    WarmCoolBias = "Warm",
                    ReferenceLab = new LabColor(62.0, -4.5, 8.0), // A is negative -> GREEN spectrum!
                    HueDegrees = 119.0, // Green spectrum
                    Chroma = 9.2,
                    Confidence = 0.85,
                    Protected = true
                }
            }
        };

        var detector = new LocalContractConflictDetector();
        var report = detector.DetectAndResolveConflicts(contract);

        Assert.True(report.HasColorConflict);
        var colorRecord = report.AuthorityRecords.Single(r => r.ConstraintId == "scene_wall_sample");
        Assert.Equal(ConstraintAuthority.Uncertain, colorRecord.Authority);
        Assert.True(colorRecord.ConflictDetected);
        Assert.Contains(report.Conflicts, c => c.ConflictType == "SemanticColorConflict");
    }

    [Fact]
    public void Test04_UncertainWallColor_ProducesSourcePreservationWording()
    {
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "wardrobe",
            GeometryDescription = "Large 3-bay wardrobe",
            SceneColorReferences = new List<SceneColorReference>
            {
                new()
                {
                    RegionId = "scene_wall_sample",
                    Role = "Wall",
                    HueFamily = "observed_surface_tone",
                    Authority = ConstraintAuthority.Uncertain,
                    ColorConflictDetected = true,
                    Region = new ProtectedRegion { X = 0.30, Y = 0.65, Width = 0.40, Height = 0.18 }
                }
            }
        };

        var prompt = PromptCompiler.BuildRestorationPrompt(analysis, 1, options: new OpenImgOptions { RestorationProfile = "HighQualityConservative" });

        Assert.Contains("The wall color could not be determined reliably. Preserve the observed source color; do not recolor it.", prompt);
        Assert.DoesNotContain("is a permanent warm_beige_taupe", prompt);
    }

    [Fact]
    public void Test05_HighConfidencePermanentColor_CanBecomeStrict()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.10, 0.10, 0.80, 0.50),
            FurnitureConfidence = 0.88,
            SceneColorReferences = new List<SceneColorReference>
            {
                new()
                {
                    RegionId = "scene_wall_lower",
                    Role = "Wall",
                    HueFamily = "warm_beige_taupe",
                    WarmCoolBias = "Warm",
                    ReferenceLab = new LabColor(72.0, 3.2, 16.5),
                    HueDegrees = 79.0,
                    Chroma = 16.8,
                    RegionVariance = 6.2,
                    Confidence = 0.88,
                    Protected = true,
                    Authority = ConstraintAuthority.Strict
                }
            }
        };

        var detector = new LocalContractConflictDetector();
        var report = detector.DetectAndResolveConflicts(contract);

        Assert.False(report.HasColorConflict);
        var colorRecord = report.AuthorityRecords.Single(r => r.ConstraintId == "scene_wall_lower");
        Assert.Equal(ConstraintAuthority.Strict, colorRecord.Authority);
    }

    [Fact]
    public void Test06_TemporaryBag_CanBecomeCleanupCandidate()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.00, 0.30, 0.90, 0.65),
            DetectedObjects = new List<LocalDetectedObject>
            {
                new()
                {
                    Id = "obj_bag_1",
                    ClassName = "bag",
                    Confidence = 0.78,
                    Region = new NormalizedRectangle(0.05, 0.05, 0.15, 0.15) // non-overlapping top area
                }
            }
        };

        var detector = new LocalContractConflictDetector();
        var report = detector.DetectAndResolveConflicts(contract);

        Assert.True(report.HasClutterCandidate);
        var bagRecord = report.AuthorityRecords.Single(r => r.ConstraintId == "obj_bag_1");
        Assert.Equal(ConstraintAuthority.StrictCleanupAllowed, bagRecord.Authority);

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var adapted = adapter.Adapt(contract);
        Assert.Contains("bag", adapted.RemovableClutter);
    }

    [Fact]
    public void Test07_Stool_CanBecomeCleanupCandidate_WhenSceneOnly()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.00, 0.30, 0.90, 0.65),
            DetectedObjects = new List<LocalDetectedObject>
            {
                new()
                {
                    Id = "obj_stool_1",
                    ClassName = "stool",
                    Confidence = 0.72,
                    Region = new NormalizedRectangle(0.70, 0.05, 0.12, 0.12) // scene-only non-overlapping
                }
            }
        };

        var detector = new LocalContractConflictDetector();
        var report = detector.DetectAndResolveConflicts(contract);

        Assert.True(report.HasClutterCandidate);
        var stoolRecord = report.AuthorityRecords.Single(r => r.ConstraintId == "obj_stool_1");
        Assert.Equal(ConstraintAuthority.StrictCleanupAllowed, stoolRecord.Authority);

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var adapted = adapter.Adapt(contract);
        Assert.Contains("stool", adapted.RemovableClutter);
    }

    [Fact]
    public void Test08_ObjectOverlappingFurniture_CannotBeStrictRemovable()
    {
        var bounds = new NormalizedRectangle(0.10, 0.10, 0.80, 0.80);
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = bounds,
            DetectedObjects = new List<LocalDetectedObject>
            {
                new()
                {
                    Id = "obj_box_center",
                    ClassName = "box",
                    Confidence = 0.85,
                    Region = new NormalizedRectangle(0.30, 0.30, 0.40, 0.40) // Substantial overlap!
                }
            }
        };

        var detector = new LocalContractConflictDetector();
        var report = detector.DetectAndResolveConflicts(contract);

        var boxRecord = report.AuthorityRecords.Single(r => r.ConstraintId == "obj_box_center");
        Assert.NotEqual(ConstraintAuthority.StrictCleanupAllowed, boxRecord.Authority);
        Assert.True(boxRecord.ConflictDetected);
        Assert.Contains(report.Conflicts, c => c.ConflictType == "RemovableClutterFurnitureOverlap");
    }

    [Fact]
    public void Test09_Switch_CannotBecomeRemovableClutter()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.05, 0.20, 0.90, 0.75),
            DetectedObjects = new List<LocalDetectedObject>
            {
                new()
                {
                    Id = "obj_switch_1",
                    ClassName = "switch",
                    Confidence = 0.90,
                    Region = new NormalizedRectangle(0.02, 0.05, 0.05, 0.05)
                }
            }
        };

        var detector = new LocalContractConflictDetector();
        var report = detector.DetectAndResolveConflicts(contract);

        var switchRecord = report.AuthorityRecords.Single(r => r.ConstraintId == "obj_switch_1");
        Assert.Equal(ConstraintAuthority.Strict, switchRecord.Authority);
        Assert.Equal("PermanentSceneElement", switchRecord.Type);

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var adapted = adapter.Adapt(contract);
        Assert.DoesNotContain("switch", adapted.RemovableClutter);
    }

    [Fact]
    public void Test10_Countertop_CannotBecomeRemovable()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.05, 0.20, 0.90, 0.75),
            DetectedObjects = new List<LocalDetectedObject>
            {
                new()
                {
                    Id = "obj_countertop_1",
                    ClassName = "countertop",
                    Confidence = 0.92,
                    Region = new NormalizedRectangle(0.05, 0.25, 0.90, 0.10)
                }
            }
        };

        var detector = new LocalContractConflictDetector();
        var report = detector.DetectAndResolveConflicts(contract);

        var countertopRecord = report.AuthorityRecords.Single(r => r.ConstraintId == "obj_countertop_1");
        Assert.Equal(ConstraintAuthority.Strict, countertopRecord.Authority);
        Assert.Equal("PermanentSceneElement", countertopRecord.Type);

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var adapted = adapter.Adapt(contract);
        Assert.DoesNotContain("countertop", adapted.RemovableClutter);
    }

    [Fact]
    public void Test11_Uncertainty_SurvivesPromptCompaction()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.80, 0.26, 0.20, 0.74),
            FurnitureConfidence = 0.45,
            FurnitureEnvelopeAuthority = ConstraintAuthority.Uncertain,
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Id = "s1", Region = new NormalizedRectangle(0.80, 0.26, 0.20, 0.74), RegionType = StructuralRegionType.LargeFurnitureRegion, Confidence = 0.45 }
            }
        };

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var adapted = adapter.Adapt(contract);

        var compactor = new LocalPromptCompactor();
        var compacted = compactor.Compact(contract, adapted);

        var envelopeAssembly = compacted.Assemblies.Single(a => a.AssemblyId == "assembly_envelope");
        Assert.Equal(ConstraintAuthority.Uncertain, envelopeAssembly.Authority);
        Assert.Contains("incomplete/uncertain", envelopeAssembly.Summary);
    }

    [Fact]
    public void Test12_StrictHardwareCount_SurvivesPromptCompaction()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.10, 0.10, 0.80, 0.80),
            HardwareCandidates = new List<HardwareCandidate>
            {
                new() { Id = "hw1", Region = new NormalizedRectangle(0.20, 0.30, 0.05, 0.05), Confidence = 0.82 },
                new() { Id = "hw2", Region = new NormalizedRectangle(0.20, 0.50, 0.05, 0.05), Confidence = 0.85 },
                new() { Id = "hw3", Region = new NormalizedRectangle(0.20, 0.70, 0.05, 0.05), Confidence = 0.80 }
            }
        };

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var adapted = adapter.Adapt(contract);

        var compactor = new LocalPromptCompactor();
        var compacted = compactor.Compact(contract, adapted);

        var hwAssembly = compacted.Assemblies.Single(a => a.AssemblyId == "assembly_hardware_candidates");
        Assert.Equal(ConstraintAuthority.Strict, hwAssembly.Authority);
        Assert.Equal(3, hwAssembly.MemberCount);
    }

    [Fact]
    public void Test13_OriginalImageAuthorityInstruction_AlwaysExists()
    {
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "dining table",
            GeometryDescription = "Solid oak dining table"
        };

        var conservativePrompt = PromptCompiler.BuildRestorationPrompt(analysis, 1, options: new OpenImgOptions { RestorationProfile = "Conservative" });
        var strongPrompt = PromptCompiler.BuildRestorationPrompt(analysis, 1, options: new OpenImgOptions { RestorationProfile = "HighQualityConservative" });

        Assert.Contains("The source photograph is the highest-authority reference for permanent furniture, hardware, fixtures, and architecture", conservativePrompt);
        Assert.Contains("The source photograph is the highest-authority reference for permanent furniture, hardware, fixtures, and architecture", strongPrompt);
        Assert.Contains("If a structured constraint conflicts with clearly visible permanent physical evidence, preserve the source-supported structure", strongPrompt);
    }

    [Fact]
    public void Test14_ConflictingLocalConstraints_CannotSilentlyRemainStrict()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.80, 0.20, 0.18, 0.70), // narrow box -> low coverage
            FurnitureConfidence = 0.50,
            SceneColorReferences = new List<SceneColorReference>
            {
                new()
                {
                    RegionId = "wall_1",
                    Role = "Wall",
                    HueFamily = "warm_beige_taupe",
                    ReferenceLab = new LabColor(60, -4.0, 10.0), // green spectrum conflict
                    HueDegrees = 115.0,
                    Chroma = 10.5,
                    Confidence = 0.85
                }
            }
        };

        var detector = new LocalContractConflictDetector();
        var report = detector.DetectAndResolveConflicts(contract);

        Assert.True(report.Conflicts.Count >= 2);
        Assert.Contains(report.Conflicts, c => c.ConflictType == "LowCoverageFurnitureEnvelope");
        Assert.Contains(report.Conflicts, c => c.ConflictType == "SemanticColorConflict");

        foreach (var conflict in report.Conflicts)
        {
            foreach (var affectedId in conflict.AffectedConstraintIds)
            {
                var record = report.AuthorityRecords.Single(r => r.ConstraintId == affectedId);
                Assert.NotEqual(ConstraintAuthority.Strict, record.Authority);
            }
        }
    }

    [Fact]
    public void Test15_HallucinatedAddedStructure_RemainsBarrier3Rejection()
    {
        // Construct validation report simulating hallucinated metal frame / structure
        var validationReport = new LocalValidationReport
        {
            RegistrationModel = RegistrationModel.Similarity,
            RegistrationConfidence = 0.95,
            StructuralSimilarity = 0.62,
            HardwareAbsencePreserved = false, // Metal frame placed in protected empty region
            LargestUnexpectedEdgeClusterRatio = 0.18, // Large unexpected coherent structure
            UnexpectedEdgeRatio = 0.25,
            ProtectedAreaChangedPercentage = 0.12
        };

        var decisionEngine = new ValidationDecisionEngine(new OpenImgOptions());
        var decision = decisionEngine.EvaluateLocalReport(validationReport, out var evidence);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.Contains(evidence, e => !e.Passed && e.Severity == ValidationSeverity.Critical);
    }

    [Fact]
    public void Test16_ColorConflict_DowngradesTheResolvedPromptInput()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.10, 0.10, 0.80, 0.70),
            FurnitureConfidence = 0.88,
            SceneColorReferences = new List<SceneColorReference>
            {
                new()
                {
                    RegionId = "wall",
                    Role = "Wall",
                    Region = new ProtectedRegion { X = 0.02, Y = 0.02, Width = 0.12, Height = 0.12 },
                    HueFamily = "warm_beige_taupe",
                    WarmCoolBias = "Warm",
                    ReferenceLab = new LabColor(65, -7, 8),
                    HueDegrees = 132,
                    Chroma = 10,
                    Confidence = 0.88,
                    Protected = true
                }
            }
        };

        var report = new LocalContractConflictDetector().DetectAndResolveConflicts(contract);

        var resolved = Assert.Single(report.ResolvedSceneColorReferences);
        Assert.Equal(ConstraintAuthority.Uncertain, resolved.Authority);
        Assert.True(resolved.ColorConflictDetected);
        Assert.Equal("observed_surface_tone", resolved.HueFamily);
    }

    [Fact]
    public void Test17_UncertainEnvelope_DowngradesAllStructuralAssemblies()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.78, 0.22, 0.18, 0.70),
            FurnitureConfidence = 0.50,
            FurnitureEnvelopeAuthority = ConstraintAuthority.Uncertain,
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Id = "v1", Region = new NormalizedRectangle(0.80, 0.25, 0.03, 0.55), RegionType = StructuralRegionType.VerticalDivision, Confidence = 0.92 },
                new() { Id = "v2", Region = new NormalizedRectangle(0.88, 0.25, 0.03, 0.55), RegionType = StructuralRegionType.VerticalDivision, Confidence = 0.92 }
            }
        };

        var analysis = new LocalToFurnitureAnalysisAdapter().Adapt(contract);
        var compacted = new LocalPromptCompactor().Compact(contract, analysis);

        var divisions = compacted.Assemblies.Single(a => a.AssemblyId == "assembly_v_divisions");
        Assert.Equal(ConstraintAuthority.Advisory, divisions.Authority);
        Assert.False(divisions.Protected);

        var prompt = PromptCompiler.BuildRestorationPrompt(analysis, 1, options: new OpenImgOptions { RestorationProfile = "HighQualityConservative" }, assemblies: compacted.Assemblies);
        Assert.Contains("furniture envelope could not be determined reliably", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Furniture Type:", prompt);
    }

    [Fact]
    public void Test18_UnverifiedObject_CannotBecomeCleanupTarget()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.10, 0.20, 0.75, 0.65),
            FurnitureConfidence = 0.86,
            DetectedObjects = new List<LocalDetectedObject>
            {
                new() { Id = "weak-chair", ClassName = "chair", Confidence = 0.31, Region = new NormalizedRectangle(0.02, 0.02, 0.12, 0.12) }
            }
        };

        var resolved = new LocalContractConflictDetector().DetectAndResolveConflicts(contract);
        var analysis = new LocalToFurnitureAnalysisAdapter().Adapt(contract with { AuthorityRecords = resolved.AuthorityRecords });

        Assert.DoesNotContain(analysis.SceneObjects, o => o.Id == "weak-chair" && o.IsRemovable);
        Assert.DoesNotContain("chair", analysis.RemovableClutter);
    }

    [Fact]
    public void Test19_SafeCleanup_UsesVisualEligibilityWhenNoCandidateWasNamed()
    {
        var analysis = new FurnitureAnalysis
        {
            FurnitureEnvelopeAuthority = ConstraintAuthority.Strict,
            FurnitureType = "cabinet candidate"
        };

        var prompt = PromptCompiler.BuildRestorationPrompt(
            analysis,
            1,
            options: new OpenImgOptions
            {
                RestorationProfile = "HighQualityConservative",
                SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly
            });

        Assert.Contains("SCENE CLEANUP - REQUIRED (SafeTemporaryOnly)", prompt);
        Assert.Contains("If uncertain, preserve it", prompt);
    }

    [Fact]
    public void Test20_UncertainLocalAuthority_RequiresGenericStructuredFallback()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.78, 0.20, 0.18, 0.72),
            FurnitureConfidence = 0.50,
            FurnitureEnvelopeAuthority = ConstraintAuthority.Uncertain,
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Id = "v1", Region = new NormalizedRectangle(0.80, 0.25, 0.03, 0.55), RegionType = StructuralRegionType.VerticalDivision, Confidence = 0.80 }
            }
        };

        var result = AnalysisComparator.EvaluatePhase4BFallbacks(
            "archive-item-999",
            "arbitrary-photo.jpg",
            contract,
            structuralCoverage: null,
            structuralStatus: StructuralComparisonStatus.Measured,
            hardwareOverlap: null,
            hardwareStatus: HardwareComparisonStatus.Measured,
            dominantColorAgreement: null,
            furnitureRegionOverlap: null,
            furnitureStatus: FurnitureRegionComparisonStatus.Measured,
            iouClassification: FurnitureIoUClassification.EquivalentEnough);

        Assert.True(result.RequiresGeminiAnalysis);
        Assert.Contains(result.BlockingReasons, r => r.Code == "UncertainFurnitureEnvelope");
    }
}
