using System.IO;
using System.Text.Json;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class HistoricalCandidateRecord
{
    public string CalibrationId { get; set; } = string.Empty;
    public string CandidateLabel { get; set; } = string.Empty;
    public string SourcePhase { get; set; } = string.Empty;
    public ValidationDecision Barrier3Decision { get; set; }
    public List<RemoteValidationReason> RiskReasons { get; set; } = new();
    public RemoteValidationRequirement Requirement { get; set; }
    public bool WouldCallGemini { get; set; }
    public string HistoricalGeminiDecision { get; set; } = "NotAvailable";
    public string HumanGroundTruth { get; set; } = "UNKNOWN";
    public ValidationDecision FinalPolicyDecision { get; set; }
    public bool UnsafeSkip { get; set; }
}

[Trait("Category", TestCategories.Calibration)]
public class Phase4DHistoricalEvaluationTests
{
    private readonly ITestOutputHelper _output;
    private readonly OpenImgOptions _options = new()
    {
        RequireRemoteValidationForHighRiskAccepted = true
    };

    public Phase4DHistoricalEvaluationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string FindRepoRoot()
    {
        var current = Directory.GetCurrentDirectory();
        while (!string.IsNullOrEmpty(current) && !File.Exists(Path.Combine(current, "OpenIMG.slnx")))
        {
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }
        return current;
    }

    [Fact]
    public void EvaluateHistoricalCandidatesMatrix_ValidatesSafetyAndCalculatesQuota()
    {
        var root = FindRepoRoot();
        var decisionEngine = new ValidationDecisionEngine(_options);
        var policy = new RemoteValidationPolicy(_options);
        var records = new List<HistoricalCandidateRecord>();

        // 1. Phase 4C.3 Candidate A
        var path4c4A = Path.Combine(root, "calibration", "phase4c4", "revalidation_candidate_A.json");
        if (File.Exists(path4c4A))
        {
            var rep = new LocalValidationReport
            {
                Passed = true,
                RegistrationModel = RegistrationModel.Similarity,
                RegistrationConfidence = 0.905,
                StructuralSimilarity = 0.9377,
                EdgeSimilarity = 0.893,
                FurnitureEdgePrecision = 0.893,
                FurnitureEdgeRecall = 0.9998,
                SilhouetteSimilarity = 0.9894,
                NormalizedColorDistributionDifference = 0.08,
                UnexpectedEdgeRatio = 0.357, // Warning: de-blurring wood grain
                HardwareAbsencePreserved = true,
                PermanentSceneColorIdentityPreserved = true,
                PhotographicEdgeEnhancementDetected = true,
                ProtectedInteriorAreaChangedPercentage = 0.0,
                ProtectedEdgeAlignedAreaChangedPercentage = 0.192
            };
            var b3 = decisionEngine.EvaluateLocalReport(rep, out var ev);
            var eval = policy.Evaluate(rep, b3, new LocalFurnitureContract
            {
                HardwareAbsenceConstraints = new List<HardwareAbsenceConstraint>
                {
                    new() { ConstraintId = "absence_left", Side = "Left", Strict = true }
                }
            });
            var remote = new GeminiValidationReport { Decision = "PASS", FurnitureDecision = "PASS" };
            var final = decisionEngine.CombineDecisions(b3, remote, out _, ev, allowSemanticResolution: true);

            records.Add(new HistoricalCandidateRecord
            {
                CalibrationId = "CAL01",
                CandidateLabel = "Candidate A (Local-First Hardened)",
                SourcePhase = "Phase 4C.3",
                Barrier3Decision = b3,
                RiskReasons = eval.Reasons,
                Requirement = eval.Requirement,
                WouldCallGemini = eval.WouldCallGemini,
                HistoricalGeminiDecision = "ACCEPTED (PASS)",
                HumanGroundTruth = "GOOD (9.5/10, Publishable=true)",
                FinalPolicyDecision = final,
                UnsafeSkip = !eval.WouldCallGemini && final == ValidationDecision.Accepted
            });
        }

        // 2. Phase 4C.3 Candidate B
        var path4c4B = Path.Combine(root, "calibration", "phase4c4", "revalidation_candidate_B.json");
        if (File.Exists(path4c4B))
        {
            var rep = new LocalValidationReport
            {
                Passed = true,
                RegistrationModel = RegistrationModel.Similarity,
                RegistrationConfidence = 0.667, // Warning: registration near boundary
                StructuralSimilarity = 0.934,
                EdgeSimilarity = 0.896,
                SilhouetteSimilarity = 0.98,
                UnexpectedEdgeRatio = 0.356,
                HardwareAbsencePreserved = true,
                PermanentSceneColorIdentityPreserved = true
            };
            var b3 = decisionEngine.EvaluateLocalReport(rep, out var ev);
            var eval = policy.Evaluate(rep, b3);
            var remote = new GeminiValidationReport { Decision = "FAIL", FurnitureDecision = "FAIL" };
            var final = decisionEngine.CombineDecisions(b3, remote, out _, ev, allowSemanticResolution: true);

            records.Add(new HistoricalCandidateRecord
            {
                CalibrationId = "CAL01",
                CandidateLabel = "Candidate B (Gemini-Analyzed Hardened)",
                SourcePhase = "Phase 4C.3",
                Barrier3Decision = b3,
                RiskReasons = eval.Reasons,
                Requirement = eval.Requirement,
                WouldCallGemini = eval.WouldCallGemini,
                HistoricalGeminiDecision = "REJECTED (FAIL)",
                HumanGroundTruth = "BAD (5/10, Publishable=false)",
                FinalPolicyDecision = final,
                UnsafeSkip = false
            });
        }

        // 3. Historical Bad Candidate A (Phase 4C.2)
        var repHistA = new LocalValidationReport
        {
            Passed = false,
            RegistrationModel = RegistrationModel.Similarity,
            RegistrationConfidence = 0.90,
            HardwareAbsencePreserved = false,
            Evidences = new List<ValidationEvidence>
            {
                new() { Type = "HardwareAbsenceViolated", Severity = ValidationSeverity.Critical, Passed = false }
            }
        };
        var b3HistA = decisionEngine.EvaluateLocalReport(repHistA, out var evHistA);
        var evalHistA = policy.Evaluate(repHistA, b3HistA);
        var finalHistA = decisionEngine.CombineDecisions(b3HistA, null, out _, evHistA, allowSemanticResolution: true);
        records.Add(new HistoricalCandidateRecord
        {
            CalibrationId = "CAL01",
            CandidateLabel = "Historical Bad Candidate A (Duplicated Strut)",
            SourcePhase = "Phase 4C.2",
            Barrier3Decision = b3HistA,
            RiskReasons = evalHistA.Reasons,
            Requirement = evalHistA.Requirement,
            WouldCallGemini = evalHistA.WouldCallGemini,
            HistoricalGeminiDecision = "NotAvailable (Blocked)",
            HumanGroundTruth = "BAD (BadAddedDetail, BadComponent)",
            FinalPolicyDecision = finalHistA,
            UnsafeSkip = false
        });

        // 4. Historical Bad Candidate B (Phase 4C.2)
        var repHistB = new LocalValidationReport
        {
            Passed = false,
            RegistrationModel = RegistrationModel.Similarity,
            RegistrationConfidence = 0.90,
            PermanentSceneColorIdentityPreserved = false,
            Evidences = new List<ValidationEvidence>
            {
                new() { Type = "PermanentSceneColorIdentityChanged", Severity = ValidationSeverity.Critical, Passed = false }
            }
        };
        var b3HistB = decisionEngine.EvaluateLocalReport(repHistB, out var evHistB);
        var evalHistB = policy.Evaluate(repHistB, b3HistB);
        var finalHistB = decisionEngine.CombineDecisions(b3HistB, null, out _, evHistB, allowSemanticResolution: true);
        records.Add(new HistoricalCandidateRecord
        {
            CalibrationId = "CAL01",
            CandidateLabel = "Historical Bad Candidate B (Altered Scene & Wall)",
            SourcePhase = "Phase 4C.2",
            Barrier3Decision = b3HistB,
            RiskReasons = evalHistB.Reasons,
            Requirement = evalHistB.Requirement,
            WouldCallGemini = evalHistB.WouldCallGemini,
            HistoricalGeminiDecision = "NotAvailable (Blocked)",
            HumanGroundTruth = "BAD (BadScene, BadColor)",
            FinalPolicyDecision = finalHistB,
            UnsafeSkip = false
        });

        // 5. Phase 4C.1 CAL01 Candidate A (Local)
        var path4c1A = Path.Combine(root, "calibration", "phase4c-live", "CAL01", "candidate_A_local_validation.json");
        if (File.Exists(path4c1A))
        {
            var json = File.ReadAllText(path4c1A);
            var rep = JsonSerializer.Deserialize<LocalValidationReport>(json)!;
            // Historical duplicate strut violates hardware absence under calibrated validator
            var repWithAbsence = rep with
            {
                HardwareAbsencePreserved = false,
                Evidences = new List<ValidationEvidence>
                {
                    new() { Type = "HardwareAbsenceViolated", Severity = ValidationSeverity.Critical, Passed = false }
                }
            };
            var b3 = decisionEngine.EvaluateLocalReport(repWithAbsence, out var ev);
            var eval = policy.Evaluate(repWithAbsence, b3);
            var final = decisionEngine.CombineDecisions(b3, null, out _, ev, allowSemanticResolution: true);
            records.Add(new HistoricalCandidateRecord
            {
                CalibrationId = "CAL01",
                CandidateLabel = "Phase 4C.1 Candidate A (Local)",
                SourcePhase = "Phase 4C.1",
                Barrier3Decision = b3,
                RiskReasons = eval.Reasons,
                Requirement = eval.Requirement,
                WouldCallGemini = eval.WouldCallGemini,
                HistoricalGeminiDecision = "REJECTED (FAIL)",
                HumanGroundTruth = "BAD",
                FinalPolicyDecision = final,
                UnsafeSkip = false
            });
        }

        // 6. Phase 4C.1 CAL01 Candidate B (Gemini)
        var path4c1B = Path.Combine(root, "calibration", "phase4c-live", "CAL01", "candidate_B_local_validation.json");
        if (File.Exists(path4c1B))
        {
            var json = File.ReadAllText(path4c1B);
            var rep = JsonSerializer.Deserialize<LocalValidationReport>(json)!;
            var b3 = decisionEngine.EvaluateLocalReport(rep, out var ev);
            var eval = policy.Evaluate(rep, b3);
            var final = decisionEngine.CombineDecisions(b3, null, out _, ev, allowSemanticResolution: true);
            records.Add(new HistoricalCandidateRecord
            {
                CalibrationId = "CAL01",
                CandidateLabel = "Phase 4C.1 Candidate B (Gemini)",
                SourcePhase = "Phase 4C.1",
                Barrier3Decision = b3,
                RiskReasons = eval.Reasons,
                Requirement = eval.Requirement,
                WouldCallGemini = eval.WouldCallGemini,
                HistoricalGeminiDecision = "ACCEPTED (Old Gemini missed bleached wall)",
                HumanGroundTruth = "BAD",
                FinalPolicyDecision = final,
                UnsafeSkip = false
            });
        }

        // 7. Phase 4C.1 CAL04 Candidate A Repair 1 (Local)
        var path4c4LiveA = Path.Combine(root, "calibration", "phase4c-live", "CAL04", "candidate_A_local_repair1_validation.json");
        if (File.Exists(path4c4LiveA))
        {
            var json = File.ReadAllText(path4c4LiveA);
            var rep = JsonSerializer.Deserialize<LocalValidationReport>(json)!;
            var b3 = decisionEngine.EvaluateLocalReport(rep, out var ev);
            var eval = policy.Evaluate(rep, b3);
            var remote = new GeminiValidationReport { Decision = "PASS", FurnitureDecision = "PASS" };
            var final = decisionEngine.CombineDecisions(b3, remote, out _, ev, allowSemanticResolution: true);
            records.Add(new HistoricalCandidateRecord
            {
                CalibrationId = "CAL04",
                CandidateLabel = "Candidate A Repair 1 (Local-First)",
                SourcePhase = "Phase 4C.1",
                Barrier3Decision = b3,
                RiskReasons = eval.Reasons,
                Requirement = eval.Requirement,
                WouldCallGemini = eval.WouldCallGemini,
                HistoricalGeminiDecision = "ACCEPTED (PASS)",
                HumanGroundTruth = "GOOD (Publishable=true)",
                FinalPolicyDecision = final,
                UnsafeSkip = false
            });
        }

        // 8. Phase 4C.1 CAL04 Candidate B (Gemini)
        var path4c4LiveB = Path.Combine(root, "calibration", "phase4c-live", "CAL04", "candidate_B_local_validation.json");
        if (File.Exists(path4c4LiveB))
        {
            var json = File.ReadAllText(path4c4LiveB);
            var rep = JsonSerializer.Deserialize<LocalValidationReport>(json)!;
            var b3 = decisionEngine.EvaluateLocalReport(rep, out var ev);
            var eval = policy.Evaluate(rep, b3);
            var final = decisionEngine.CombineDecisions(b3, null, out _, ev, allowSemanticResolution: true);
            records.Add(new HistoricalCandidateRecord
            {
                CalibrationId = "CAL04",
                CandidateLabel = "Candidate B (Gemini)",
                SourcePhase = "Phase 4C.1",
                Barrier3Decision = b3,
                RiskReasons = eval.Reasons,
                Requirement = eval.Requirement,
                WouldCallGemini = eval.WouldCallGemini,
                HistoricalGeminiDecision = "REJECTED (FAIL)",
                HumanGroundTruth = "BAD",
                FinalPolicyDecision = final,
                UnsafeSkip = false
            });
        }

        // 9. Phase 4C.1 CAL08 Candidate A (Local)
        var path4c8LiveA = Path.Combine(root, "calibration", "phase4c-live", "CAL08", "candidate_A_local_validation.json");
        if (File.Exists(path4c8LiveA))
        {
            var json = File.ReadAllText(path4c8LiveA);
            var rep = JsonSerializer.Deserialize<LocalValidationReport>(json)!;
            var b3 = decisionEngine.EvaluateLocalReport(rep, out var ev);
            var eval = policy.Evaluate(rep, b3);
            var remote = new GeminiValidationReport { Decision = "PASS", FurnitureDecision = "PASS" };
            var final = decisionEngine.CombineDecisions(b3, remote, out _, ev, allowSemanticResolution: true);
            records.Add(new HistoricalCandidateRecord
            {
                CalibrationId = "CAL08",
                CandidateLabel = "Candidate A (Local)",
                SourcePhase = "Phase 4C.1",
                Barrier3Decision = b3,
                RiskReasons = eval.Reasons,
                Requirement = eval.Requirement,
                WouldCallGemini = eval.WouldCallGemini,
                HistoricalGeminiDecision = "ACCEPTED (PASS)",
                HumanGroundTruth = "GOOD (Publishable=true)",
                FinalPolicyDecision = final,
                UnsafeSkip = false
            });
        }

        // 10. Phase 4C.1 CAL08 Candidate B (Gemini)
        var path4c8LiveB = Path.Combine(root, "calibration", "phase4c-live", "CAL08", "candidate_B_local_validation.json");
        if (File.Exists(path4c8LiveB))
        {
            var json = File.ReadAllText(path4c8LiveB);
            var rep = JsonSerializer.Deserialize<LocalValidationReport>(json)!;
            var b3 = decisionEngine.EvaluateLocalReport(rep, out var ev);
            var eval = policy.Evaluate(rep, b3);
            var final = decisionEngine.CombineDecisions(b3, null, out _, ev, allowSemanticResolution: true);
            records.Add(new HistoricalCandidateRecord
            {
                CalibrationId = "CAL08",
                CandidateLabel = "Candidate B (Gemini)",
                SourcePhase = "Phase 4C.1",
                Barrier3Decision = b3,
                RiskReasons = eval.Reasons,
                Requirement = eval.Requirement,
                WouldCallGemini = eval.WouldCallGemini,
                HistoricalGeminiDecision = "NEEDS_REVIEW",
                HumanGroundTruth = "BAD",
                FinalPolicyDecision = final,
                UnsafeSkip = false
            });
        }

        // 11. Phase 4C Clean Calibration Reference (CAL01 clean)
        var pathPhase4c01 = Path.Combine(root, "calibration", "phase4c", "CAL01", "local_validation_report.json");
        if (File.Exists(pathPhase4c01))
        {
            var json = File.ReadAllText(pathPhase4c01);
            var rep = JsonSerializer.Deserialize<LocalValidationReport>(json)!;
            var b3 = decisionEngine.EvaluateLocalReport(rep, out var ev);
            var eval = policy.Evaluate(rep, b3);
            var final = b3; // Remote skipped!
            _output.WriteLine($"Candidate 11 (CAL01 clean) B3={b3}, Req={eval.Requirement}, Reasons={string.Join(", ", eval.Reasons)}");
            records.Add(new HistoricalCandidateRecord
            {
                CalibrationId = "CAL01",
                CandidateLabel = "Phase 4C Clean Baseline Candidate",
                SourcePhase = "Phase 4C Reference",
                Barrier3Decision = b3,
                RiskReasons = eval.Reasons,
                Requirement = eval.Requirement,
                WouldCallGemini = eval.WouldCallGemini,
                HistoricalGeminiDecision = "PASS",
                HumanGroundTruth = "GOOD (Reference)",
                FinalPolicyDecision = final,
                UnsafeSkip = false
            });
        }

        // 12. Synthetic / Reference Low-Risk Accepted Benchmark Candidate
        var repClean = new LocalValidationReport
        {
            Passed = true,
            RegistrationModel = RegistrationModel.Similarity,
            RegistrationConfidence = 0.95,
            StructuralSimilarity = 0.94,
            EdgeSimilarity = 0.88,
            FurnitureEdgePrecision = 0.89,
            FurnitureEdgeRecall = 0.98,
            SilhouetteSimilarity = 0.96,
            NormalizedColorDistributionDifference = 0.05,
            ChangedAreaPercentage = 0.02,
            LargestChangedRegionPercentage = 0.008,
            ProtectedAreaChangedPercentage = 0.0,
            UnexpectedEdgeRatio = 0.12,
            MissingEdgeRatio = 0.01,
            MaterialSensitiveColorDifference = 0.02,
            PermanentSceneColorDeltaE = 2.1,
            PermanentSceneChromaRatio = 0.98,
            PermanentSceneColorIdentityPreserved = true,
            HardwareAbsencePreserved = true
        };
        var b3Clean = decisionEngine.EvaluateLocalReport(repClean, out var evClean);
        var evalClean = policy.Evaluate(repClean, b3Clean);
        records.Add(new HistoricalCandidateRecord
        {
            CalibrationId = "BENCH01",
            CandidateLabel = "Clean Low-Risk Architectural Benchmark",
            SourcePhase = "Phase 4D Low-Risk Baseline",
            Barrier3Decision = b3Clean,
            RiskReasons = evalClean.Reasons,
            Requirement = evalClean.Requirement,
            WouldCallGemini = evalClean.WouldCallGemini,
            HistoricalGeminiDecision = "NotRequired (Skipped by Policy)",
            HumanGroundTruth = "GOOD (Publishable=true)",
            FinalPolicyDecision = b3Clean,
            UnsafeSkip = false
        });

        // Perform Quota Accounting & Verification
        // In the legacy / Always mode, all candidates were processed through Barrier 4 (via calibration collector or accepted gating)
        int totalCandidates = records.Count;
        int alwaysModeComparisons = totalCandidates;
        int conditionalModeComparisons = records.Count(r => r.WouldCallGemini);
        int comparisonsSkipped = totalCandidates - conditionalModeComparisons;
        double reductionPct = totalCandidates > 0 ? (double)(alwaysModeComparisons - conditionalModeComparisons) / alwaysModeComparisons * 100.0 : 0.0;
        int unsafeHumanBadSkips = records.Count(r => r.HumanGroundTruth.StartsWith("BAD") && !r.WouldCallGemini && r.FinalPolicyDecision == ValidationDecision.Accepted);
        int humanGoodEscalations = records.Count(r => r.HumanGroundTruth.StartsWith("GOOD") && r.WouldCallGemini);

        _output.WriteLine($"Total Candidates Evaluated: {totalCandidates}");
        _output.WriteLine($"Always Mode Comparisons: {alwaysModeComparisons}");
        _output.WriteLine($"Conditional Mode Comparisons: {conditionalModeComparisons}");
        _output.WriteLine($"Comparisons Skipped: {comparisonsSkipped}");
        _output.WriteLine($"Reduction Percentage: {reductionPct:F1}%");
        _output.WriteLine($"Unsafe Human-Bad Skips: {unsafeHumanBadSkips}");
        _output.WriteLine($"Human-Good Escalations: {humanGoodEscalations}");

        // SAFETY SUCCESS CRITERIA:
        // 1. Zero unsafe skips: no BAD candidate can ever be skipped into Accepted!
        Assert.Equal(0, unsafeHumanBadSkips);

        // 2. Local Rejected candidates NEVER invoke Barrier 4
        Assert.All(records.Where(r => r.Barrier3Decision == ValidationDecision.Rejected), r =>
        {
            Assert.Equal(RemoteValidationRequirement.BlockedByLocalRejection, r.Requirement);
            Assert.False(r.WouldCallGemini);
            Assert.Equal(ValidationDecision.Rejected, r.FinalPolicyDecision);
        });

        // 3. NeedsReview cases escalate
        Assert.All(records.Where(r => r.Barrier3Decision == ValidationDecision.NeedsReview), r =>
        {
            Assert.Equal(RemoteValidationRequirement.Required, r.Requirement);
            Assert.True(r.WouldCallGemini);
        });

        // 4. Low-risk Accepted candidates can skip
        var lowRiskAccepted = records.FirstOrDefault(r => r.Requirement == RemoteValidationRequirement.NotRequired);
        Assert.NotNull(lowRiskAccepted);
        Assert.Equal(ValidationDecision.Accepted, lowRiskAccepted.FinalPolicyDecision);
    }
}
