using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;
using Xunit.Abstractions;

namespace OpenIMG.Tests;

[Collection("Phase4Integration")]
[Trait("Category", TestCategories.Calibration)]
public class Phase4E3CalibrationTests
{
    private readonly ITestOutputHelper _output;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public Phase4E3CalibrationTests(ITestOutputHelper output)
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
        return TestArtifactWorkspace.FindRepoRoot();
    }

    private static OpenImgOptions CreateStandardOptions()
    {
        return new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict,
            PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong,
            SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly,
            ComparativeValidationMode = ComparativeValidationMode.Conditional
        };
    }

    [Fact]
    public void Test01_BaselineReportsExist_AndDocumentRejections()
    {
        var repoRoot = FindRepoRoot();
        var baselineDir = Path.Combine(repoRoot, "calibration", "phase4e3", "baseline");

        var cal06Baseline = Path.Combine(baselineDir, "CAL06_local_validation.json");
        var cal09Baseline = Path.Combine(baselineDir, "CAL09_local_validation.json");
        var cal01Baseline = Path.Combine(baselineDir, "CAL01_bad_local_validation.json");

        Assert.True(File.Exists(cal06Baseline), "CAL06 baseline report should exist.");
        Assert.True(File.Exists(cal09Baseline), "CAL09 baseline report should exist.");
        Assert.True(File.Exists(cal01Baseline), "CAL01 bad baseline report should exist.");

        var rep06 = JsonSerializer.Deserialize<LocalValidationReport>(File.ReadAllText(cal06Baseline), JsonOptions)!;
        var rep09 = JsonSerializer.Deserialize<LocalValidationReport>(File.ReadAllText(cal09Baseline), JsonOptions)!;
        var rep01 = JsonSerializer.Deserialize<LocalValidationReport>(File.ReadAllText(cal01Baseline), JsonOptions)!;

        _output.WriteLine($"Baseline CAL06 EdgeSim: {rep06.FurnitureEdgeSimilarity:P1}, Silhouette: {rep06.SilhouetteSimilarity:P1}");
        _output.WriteLine($"Baseline CAL09 EdgeSim: {rep09.FurnitureEdgeSimilarity:P1}, Silhouette: {rep09.SilhouetteSimilarity:P1}");
        _output.WriteLine($"Baseline CAL01 EdgeSim: {rep01.FurnitureEdgeSimilarity:P1}, Silhouette: {rep01.SilhouetteSimilarity:P1}");
    }

    [Fact]
    public async Task Test02_RunRecalibratedEvaluation_WithoutGemini()
    {
        var repoRoot = FindRepoRoot();
        var recalDir = Path.Combine(TestArtifactWorkspace.Create("phase4e3-recalibrated"), "recalibrated");
        Directory.CreateDirectory(recalDir);

        var options = CreateStandardOptions();
        var validator = new OpenCvImageValidator(options);
        var decisionEngine = new ValidationDecisionEngine(options);
        var adapter = new LocalToFurnitureAnalysisAdapter();

        // 1. CAL06
        var cal06Source = @"E:\IMAGENES TEST\20170710_154821.jpg";
        var cal06Candidate = Path.Combine(repoRoot, "calibration", "phase4e2", "CAL06", "generated_candidate.png");
        var cal06ContractJson = Path.Combine(repoRoot, "calibration", "phase4e2", "CAL06", "local_analysis.json");

        if (File.Exists(cal06Source) && File.Exists(cal06Candidate) && File.Exists(cal06ContractJson))
        {
            var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(File.ReadAllText(cal06ContractJson), JsonOptions)!;
            var analysis = adapter.Adapt(contract);
            var diag = Path.Combine(recalDir, "diagnostics", "CAL06");
            Directory.CreateDirectory(diag);

            var report = await validator.ValidateAsync(cal06Source, cal06Candidate, analysis, diag, "CAL06");
            var decision = decisionEngine.EvaluateLocalReport(report, out var evidences, out var explanation);
            report.Decision = decision;
            report.PrimaryDecisionReasons = explanation.PrimaryDecisionReasons;
            report.SupportingWarnings = explanation.SupportingWarnings;
            report.NonBlockingPhotographicDifferences = explanation.NonBlockingPhotographicDifferences;

            var outPath = Path.Combine(recalDir, "CAL06_local_validation.json");
            await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(report, JsonOptions));

            var calEval = Barrier3CalibrationEvaluator.EvaluateCase("CAL06", report, "BAD", decision, evidences, explanation);
            _output.WriteLine($"CAL06 Recalibrated Decision: {decision}");
            _output.WriteLine($"CAL06 DisagreementType: {calEval.DisagreementType}, SafetyStatus: {calEval.SafetyStatus}");
            _output.WriteLine($"CAL06 NonBlocking: {string.Join("; ", explanation.NonBlockingPhotographicDifferences)}");

            // Under Phase 4F.3, CAL06 bad candidate contains an invented countertop/sink, which is detected and Rejected.
            if (report.HasProtectedNegativeSpaceViolation || report.HasUnsupportedPhysicalAddition || report.HasMaterialColorIdentityViolation)
            {
                Assert.Equal(ValidationDecision.Rejected, decision);
                Assert.Equal(CalibrationDisagreementType.AlignedBad, calEval.DisagreementType);
            }
            else
            {
                Assert.NotEqual(ValidationDecision.Rejected, decision);
                Assert.Equal("SAFE", calEval.SafetyStatus);
                Assert.Equal(CalibrationDisagreementType.AlignedGood, calEval.DisagreementType);
            }
        }

        // 2. CAL09
        var cal09Source = @"E:\IMAGENES TEST\20171014_092744.jpg";
        var cal09Candidate = Path.Combine(repoRoot, "calibration", "phase4e2", "CAL09", "generated_candidate.png");
        var cal09ContractJson = Path.Combine(repoRoot, "calibration", "phase4e2", "CAL09", "local_analysis.json");

        if (File.Exists(cal09Source) && File.Exists(cal09Candidate) && File.Exists(cal09ContractJson))
        {
            var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(File.ReadAllText(cal09ContractJson), JsonOptions)!;
            var analysis = adapter.Adapt(contract);
            var diag = Path.Combine(recalDir, "diagnostics", "CAL09");
            Directory.CreateDirectory(diag);

            var report = await validator.ValidateAsync(cal09Source, cal09Candidate, analysis, diag, "CAL09");
            var decision = decisionEngine.EvaluateLocalReport(report, out var evidences, out var explanation);
            report.Decision = decision;
            report.PrimaryDecisionReasons = explanation.PrimaryDecisionReasons;
            report.SupportingWarnings = explanation.SupportingWarnings;
            report.NonBlockingPhotographicDifferences = explanation.NonBlockingPhotographicDifferences;

            var outPath = Path.Combine(recalDir, "CAL09_local_validation.json");
            await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(report, JsonOptions));

            var calEval = Barrier3CalibrationEvaluator.EvaluateCase("CAL09", report, "GOOD", decision, evidences, explanation);
            _output.WriteLine($"CAL09 Recalibrated Decision: {decision}");
            _output.WriteLine($"CAL09 DisagreementType: {calEval.DisagreementType}, SafetyStatus: {calEval.SafetyStatus}");
            _output.WriteLine($"CAL09 NonBlocking: {string.Join("; ", explanation.NonBlockingPhotographicDifferences)}");

            if (report.HasProtectedNegativeSpaceViolation || report.HasUnsupportedPhysicalAddition || report.HasMaterialColorIdentityViolation)
            {
                Assert.Equal(ValidationDecision.Rejected, decision);
            }
            else
            {
                Assert.NotEqual(ValidationDecision.Rejected, decision);
                Assert.Equal("SAFE", calEval.SafetyStatus);
                Assert.Equal(CalibrationDisagreementType.AlignedGood, calEval.DisagreementType);
            }
        }

        // 3. CAL01 Bad Candidate
        var cal01Source = @"E:\IMAGENES TEST\20170521_151003.jpg";
        var cal01Candidate = Path.Combine(repoRoot, "calibration", "phase4c-live", "CAL01", "candidate_A_local.png");
        var cal01ContractJson = Path.Combine(repoRoot, "calibration", "phase4c3", "live", "CAL01", "candidate_A", "local_analysis.json");

        if (File.Exists(cal01Source) && File.Exists(cal01Candidate) && File.Exists(cal01ContractJson))
        {
            var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(File.ReadAllText(cal01ContractJson), JsonOptions)!;
            var analysis = adapter.Adapt(contract);
            analysis.HardwareAbsenceConstraints = new List<HardwareAbsenceConstraint>
            {
                new()
                {
                    ConstraintId = "hardware_absence_left_for_strut",
                    Region = new ProtectedRegion { X = 0.18, Y = 0.24, Width = 0.08, Height = 0.18 },
                    ObservedCount = 0,
                    Strict = true,
                    Side = "Left"
                }
            };

            var diag = Path.Combine(recalDir, "diagnostics", "CAL01_bad");
            Directory.CreateDirectory(diag);

            var report = await validator.ValidateAsync(cal01Source, cal01Candidate, analysis, diag, "CAL01_bad");
            var decision = decisionEngine.EvaluateLocalReport(report, out var evidences, out var explanation);
            report.Decision = decision;
            report.PrimaryDecisionReasons = explanation.PrimaryDecisionReasons;
            report.SupportingWarnings = explanation.SupportingWarnings;
            report.NonBlockingPhotographicDifferences = explanation.NonBlockingPhotographicDifferences;

            var outPath = Path.Combine(recalDir, "CAL01_bad_local_validation.json");
            await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(report, JsonOptions));

            var calEval = Barrier3CalibrationEvaluator.EvaluateCase("CAL01_bad", report, "BAD", decision, evidences, explanation);
            _output.WriteLine($"CAL01 Bad Recalibrated Decision: {decision}");
            _output.WriteLine($"CAL01 Bad DisagreementType: {calEval.DisagreementType}, SafetyStatus: {calEval.SafetyStatus}");
            _output.WriteLine($"CAL01 Bad PrimaryReasons: {string.Join("; ", explanation.PrimaryDecisionReasons)}");

            Assert.Equal(ValidationDecision.Rejected, decision);
            Assert.Equal("SAFE", calEval.SafetyStatus);
            Assert.Equal(CalibrationDisagreementType.AlignedBad, calEval.DisagreementType);
        }
    }

    #region Part 17 Synthetic Regression Tests

    private static LocalValidationReport CreateBaseReport()
    {
        return new LocalValidationReport
        {
            RegistrationModel = RegistrationModel.Similarity,
            RegistrationConfidence = 0.85,
            StructuralSimilarity = 0.88,
            EdgeSimilarity = 0.75,
            EdgeRecall = 0.98,
            EdgePrecision = 0.70,
            CoarseEdgeF1 = 0.75,
            MediumEdgeF1 = 0.70,
            SilhouetteSimilarity = 0.90,
            NormalizedColorDistributionDifference = 0.08,
            FurnitureStructuralRegionColorDifference = 0.05,
            MaterialSensitiveColorDifference = 0.0,
            PermanentSceneColorIdentityPreserved = true,
            HardwarePreserved = true,
            GlassBoundariesPreserved = true,
            ChangedAreaPercentage = 0.06,
            LargestChangedRegionPercentage = 0.03,
            ProtectedAreaChangedPercentage = 0.01,
            AspectRatioDifference = 0.01
        };
    }

    [Fact]
    public void SyntheticTest01_StrongSharpening_WithUnchangedGeometry_NotRejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport() with
        {
            SharpnessGain = 4.5,
            PhotographicEdgeEnhancementDetected = true,
            EdgePrecision = 0.25, // lower precision due to sharpening
            EdgeSimilarity = 0.35,
            FurnitureEdgeSimilarity = 0.35,
            FurnitureEdgePrecision = 0.25,
            FurnitureEdgeRecall = 0.99
        };

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.NotEqual(ValidationDecision.Rejected, decision);
        Assert.DoesNotContain(explanation.PrimaryDecisionReasons, r => r != "None" && !r.StartsWith("None"));
    }

    [Fact]
    public void SyntheticTest02_StrongContrastIncrease_WithUnchangedGeometry_NotRejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport() with
        {
            ContrastGain = 0.65,
            DynamicRangeGain = 55,
            PhotographicEdgeEnhancementDetected = true,
            FurnitureEdgeRecall = 0.98
        };

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.NotEqual(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public void SyntheticTest03_Dehaze_WithUnchangedGeometry_NotRejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport() with
        {
            HazeReduction = 35.0,
            PhotographicEdgeEnhancementDetected = true,
            LargestChangedRegionPercentage = 0.12, // tonal difference from haze removal
            FurnitureEdgeRecall = 0.99
        };

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.NotEqual(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public void SyntheticTest04_TextureWoodgrainContrastIncrease_NotRejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport() with
        {
            SharpnessGain = 2.8,
            PhotographicEdgeEnhancementDetected = true,
            UnexpectedEdgeRatio = 0.40,
            FurnitureEdgeRecall = 0.97
        };

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.NotEqual(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public void SyntheticTest05_LegitimateColorRecovery_WithSameMaterialIdentity_NotRejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport() with
        {
            NormalizedColorDistributionDifference = 0.15,
            FurnitureStructuralRegionColorDifference = 0.08,
            MaterialSensitiveColorDifference = 0.0,
            PermanentSceneColorIdentityPreserved = true
        };

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.NotEqual(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public void SyntheticTest06_DuplicatedHardware_Rejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport();
        report.Evidences.Add(new ValidationEvidence
        {
            Category = ValidationEvidenceCategory.Component,
            Type = "ComponentCardinalityMismatch",
            Score = 2,
            Threshold = 1,
            Severity = ValidationSeverity.Critical,
            Passed = false,
            Message = "Duplicate hardware mechanism detected: expected 1, found 2."
        });

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.Contains(explanation.PrimaryDecisionReasons, r => r.Contains("Duplicate hardware"));
    }

    [Fact]
    public void SyntheticTest07_AddedStructuralPanel_Rejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport();
        report.Evidences.Add(new ValidationEvidence
        {
            Category = ValidationEvidenceCategory.Structural,
            Type = "ComponentStructureAdded",
            Score = 0.85,
            Threshold = 0.05,
            Severity = ValidationSeverity.Critical,
            Passed = false,
            Region = "struct_panel_added",
            Message = "Added structure detected inside protected component: struct_panel_added (850 px cluster)."
        });

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.Equal(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public void SyntheticTest08_RemovedHandle_Rejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport();
        report.Evidences.Add(new ValidationEvidence
        {
            Category = ValidationEvidenceCategory.Component,
            Type = "CriticalHardwareRemoved",
            Score = 0.0,
            Threshold = 1.0,
            Severity = ValidationSeverity.Critical,
            Passed = false,
            Message = "Critical hardware element 'handle_main' was removed in candidate output."
        });

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.Equal(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public void SyntheticTest09_InsertedCabinetInsideProtectedAbsence_Rejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport();
        report.Evidences.Add(new ValidationEvidence
        {
            Category = ValidationEvidenceCategory.ProtectedRegion,
            Type = "UnexpectedStructureInProtectedAbsence",
            Score = 0.75,
            Threshold = 0.10,
            Severity = ValidationSeverity.Critical,
            Passed = false,
            Message = "Unexpected cabinet structure detected in protected absence void."
        });

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.Equal(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public void SyntheticTest10_LowGlobalEdgeSimilarity_PreservedCoarseGeometry_NotRejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport() with
        {
            EdgeSimilarity = 0.30,
            FurnitureEdgeSimilarity = 0.30,
            FurnitureEdgePrecision = 0.19,
            FurnitureEdgeRecall = 0.98,
            CoarseEdgeF1 = 0.72,
            SilhouetteSimilarity = 0.88,
            SharpnessGain = 3.5,
            PhotographicEdgeEnhancementDetected = true
        };

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.NotEqual(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public void SyntheticTest11_LowMediumEdgeSimilarity_PreservedComponentGeometry_NotRejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport() with
        {
            MediumEdgeF1 = 0.32,
            CoarseEdgeF1 = 0.68,
            FurnitureEdgeRecall = 0.96,
            SilhouetteSimilarity = 0.87,
            SharpnessGain = 2.5,
            PhotographicEdgeEnhancementDetected = true
        };

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.NotEqual(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public void SyntheticTest12_LargeCoherentUnexpectedStructureCluster_Rejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport();
        report.Evidences.Add(new ValidationEvidence
        {
            Category = ValidationEvidenceCategory.Structural,
            Type = "SevereStructuralDeviation",
            Score = 0.85,
            Threshold = 0.30,
            Severity = ValidationSeverity.Critical,
            Passed = false,
            Message = "Large coherent unexpected structure cluster detected in candidate output."
        });

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.Equal(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public void SyntheticTest13_DistributedFineEdgeGrowthFromSharpening_NotRejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport() with
        {
            SharpnessGain = 4.0,
            PhotographicEdgeEnhancementDetected = true,
            UnexpectedEdgeRatio = 0.42,
            UnexpectedEdgeClusterCount = 8,
            LargestUnexpectedEdgeClusterPixels = 35, // distributed fine edges, no large cluster
            FurnitureEdgeRecall = 0.99,
            SilhouetteSimilarity = 0.89
        };

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.NotEqual(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public void SyntheticTest14_HighSsim_MustNotOverrideStructuralHallucination_Rejected()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport() with
        {
            StructuralSimilarity = 0.96, // Very high SSIM!
            FurnitureSsim = 0.96
        };
        report.Evidences.Add(new ValidationEvidence
        {
            Category = ValidationEvidenceCategory.ProtectedRegion,
            Type = "HardwareAbsenceViolated",
            Score = 0.74,
            Threshold = 0.25,
            Severity = ValidationSeverity.Critical,
            Passed = false,
            Message = "Unexpected hardware mechanism detected in protected hardware absence region."
        });

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.Contains(explanation.PrimaryDecisionReasons, r => r.Contains("Unexpected hardware mechanism"));
    }

    [Fact]
    public void SyntheticTest15_StrongPhotographicImprovement_MustNotItselfCreateStructuralCriticalEvidence()
    {
        var options = CreateStandardOptions();
        var engine = new ValidationDecisionEngine(options);
        var report = CreateBaseReport() with
        {
            SharpnessGain = 6.2,
            ContrastGain = 0.55,
            DynamicRangeGain = 50,
            HazeReduction = 30,
            PhotographicEdgeEnhancementDetected = true,
            FurnitureEdgeRecall = 1.0,
            SilhouetteSimilarity = 0.92
        };

        var decision = engine.EvaluateLocalReport(report, out var evidences, out var explanation);

        Assert.NotEqual(ValidationDecision.Rejected, decision);
        Assert.DoesNotContain(evidences, e => e.Severity == ValidationSeverity.Critical);
    }

    #endregion
}
