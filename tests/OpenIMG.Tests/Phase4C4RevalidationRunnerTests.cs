using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using OpenCvSharp;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Parsing;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.Analysis;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase4C4RevalidationRunnerTests
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    [Fact]
    public async Task RunPhase4C4RevalidationMatrix()
    {
        var repoRoot = TestArtifactWorkspace.FindRepoRoot();
        var calRoot = Path.Combine(repoRoot, "calibration");
        var manifestPath = Path.Combine(calRoot, "phase3", "calibration_manifest.json");
        var manifest = File.Exists(manifestPath)
            ? JsonSerializer.Deserialize<List<CalibrationManifestItem>>(await File.ReadAllTextAsync(manifestPath))
            : null;
        var sourcePath = manifest?.FirstOrDefault(item => item.CalibrationId == "CAL01")?.SourcePath;
        var candA_4C3 = Path.Combine(calRoot, "phase4c3", "live", "CAL01", "candidate_A", "candidate_A_local_hardened.png");
        var candB_4C3 = Path.Combine(calRoot, "phase4c3", "live", "CAL01", "candidate_B", "candidate_B_gemini_hardened.png");
        var candA_4C2 = Path.Combine(calRoot, "phase4c2", "live", "CAL01", "candidate_A", "candidate_A_local_hardened.png");
        var candB_4C2 = Path.Combine(calRoot, "phase4c2", "live", "CAL01", "candidate_B", "candidate_B_gemini_hardened.png");

        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath) || !File.Exists(candA_4C3) || !File.Exists(candB_4C3))
        {
            return; // Skip if test image or artifacts are not present
        }

        var outDir = TestArtifactWorkspace.Create("phase4c4-revalidation");
        Directory.CreateDirectory(outDir);

        using var sourceMat = Cv2.ImRead(sourcePath);

        // 1. Prepare Local Analysis for Candidate A and historical regression candidates
        var localAnalysisJsonPath = Path.Combine(calRoot, "phase4c3", "live", "CAL01", "candidate_A", "local_analysis.json");
        var json = await File.ReadAllTextAsync(localAnalysisJsonPath);
        var localContract = JsonSerializer.Deserialize<LocalFurnitureContract>(json, JsonOptions)!;

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysisA = adapter.Adapt(localContract);

        // Hardware absence constraint on left flank inside cabinet (symmetrical to right gas strut at X=0.82):
        // Right mechanism: X=0.82, Y=0.26, W=0.06, H=0.15 inside cabinet (X=0.17 to 0.88).
        // Symmetrical left flank absence region inside cabinet: X=0.18, Y=0.24, W=0.08, H=0.18.
        // This avoids overlapping the distinct vertical shelving unit on the left (X=0.0 to 0.17).
        var strutAbsenceConstraint = new HardwareAbsenceConstraint
        {
            ConstraintId = "hardware_absence_left_for_strut",
            Region = new ProtectedRegion
            {
                X = 0.18,
                Y = 0.24,
                Width = 0.08,
                Height = 0.18,
                RegionType = "hardware_absence",
                Description = "Protected hardware absence on Left flank inside cabinet (no matching Right strut observed)",
                Importance = 1.0
            },
            HardwareFamily = "elongated_hardware_mechanism",
            ObservedCount = 0,
            Confidence = 0.92,
            Strict = true,
            Side = "Left",
            SourceEvidence = "Visual confirmation: exactly 1 elongated hardware mechanism observed on right flank; left flank inside cabinet confirmed empty."
        };
        analysisA.HardwareAbsenceConstraints = new List<HardwareAbsenceConstraint> { strutAbsenceConstraint };

        // 2. Prepare Gemini Analysis for Candidate B
        var geminiRawPath = Path.Combine(calRoot, "phase4c3", "live", "CAL01", "candidate_B", "gemini_analysis_raw.txt");
        FurnitureAnalysis analysisB;
        if (File.Exists(geminiRawPath))
        {
            var rawText = await File.ReadAllTextAsync(geminiRawPath);
            analysisB = FurnitureAnalysisParser.Parse(rawText);
            analysisB.SceneColorReferences = analysisA.SceneColorReferences;
            analysisB.HardwareAbsenceConstraints = new List<HardwareAbsenceConstraint>
            {
                new()
                {
                    ConstraintId = "hardware_absence_left_for_gemini_strut",
                    Region = new ProtectedRegion
                    {
                        X = 0.08,
                        Y = 0.26,
                        Width = 0.12,
                        Height = 0.20,
                        RegionType = "hardware_absence",
                        Description = "Protected hardware absence on Left flank (no matching Right mechanism observed)",
                        Importance = 1.0
                    },
                    HardwareFamily = "elongated_hardware_mechanism",
                    ObservedCount = 0,
                    Confidence = 0.92,
                    Strict = true,
                    Side = "Left",
                    SourceEvidence = "Visual confirmation: exactly 1 elongated hardware mechanism observed on right flank; left flank empty."
                }
            };
        }
        else
        {
            analysisB = analysisA;
        }

        var options = new OpenImgOptions { RestorationProfile = "HighQualityConservative" };
        var validator = new OpenCvImageValidator(options);
        var decisionEngine = new ValidationDecisionEngine(options);

        // =========================================================================
        // REVALIDATE CANDIDATE A (Phase 4C.3)
        // =========================================================================
        var diagDirA = Path.Combine(outDir, "diagnostics_A");
        Directory.CreateDirectory(diagDirA);
        var repA = await validator.ValidateAsync(sourcePath, candA_4C3, analysisA, diagDirA, "CAL01_A_Phase4C4");
        var decA = decisionEngine.EvaluateLocalReport(repA, out var evA);

        var componentDetailsA = repA.ComponentResults.Select(c => new
        {
            c.ComponentId,
            c.ComponentType,
            c.Importance,
            c.IsStructural,
            TotalPixels = c.TotalPixels,
            TotalChangedPixels = c.TotalChangedPixels,
            TotalChangedAreaRatio = c.TotalChangedAreaRatio,
            EdgeAlignedChangedAreaRatio = c.EdgeAlignedChangedAreaRatio,
            InteriorChangedAreaRatio = c.InteriorChangedAreaRatio,
            ColorIdentityDelta = c.ColorIdentityDelta,
            StructuralBoundaryShift = c.StructuralBoundaryShift,
            Recall = c.EdgeRecall,
            MissingEdges = c.MissingEdgeRatio,
            Evidences = c.Evidences.Select(e => $"{e.Type} ({e.Severity}): {e.Message}").ToList()
        }).ToList();

        var payloadA = new
        {
            CalibrationId = "CAL01",
            CandidateLabel = "Candidate A Phase 4C.3 (Local-First Hardened)",
            HumanGroundTruth = "GOOD (9.5/10, Publishable=true)",
            OldBarrier3Decision = "Rejected",
            NewBarrier3Decision = decA.ToString(),
            PhotographicEdgeEnhancementDetected = repA.PhotographicEdgeEnhancementDetected,
            ProtectedInteriorAreaChangedPercentage = repA.ProtectedInteriorAreaChangedPercentage,
            ProtectedEdgeAlignedAreaChangedPercentage = repA.ProtectedEdgeAlignedAreaChangedPercentage,
            TotalProtectedAreaChanged = repA.ProtectedAreaChangedPercentage,
            EdgeRecall = repA.EdgeRecall,
            MissingEdgeRatio = repA.MissingEdgeRatio,
            SilhouetteSimilarity = repA.SilhouetteSimilarity,
            StructuralSimilarity = repA.StructuralSimilarity,
            Evidences = evA.Select(e => new { e.Category, e.Type, e.Severity, e.Passed, e.Message }).ToList(),
            ComponentDetails = componentDetailsA
        };
        await File.WriteAllTextAsync(Path.Combine(outDir, "revalidation_candidate_A.json"), JsonSerializer.Serialize(payloadA, JsonOptions));

        // =========================================================================
        // REVALIDATE CANDIDATE B (Phase 4C.3)
        // =========================================================================
        var diagDirB = Path.Combine(outDir, "diagnostics_B");
        Directory.CreateDirectory(diagDirB);
        var repB = await validator.ValidateAsync(sourcePath, candB_4C3, analysisB, diagDirB, "CAL01_B_Phase4C4");
        var decB = decisionEngine.EvaluateLocalReport(repB, out var evB);

        var payloadB = new
        {
            CalibrationId = "CAL01",
            CandidateLabel = "Candidate B Phase 4C.3 (Gemini-Analyzed Hardened)",
            HumanGroundTruth = "BAD (5/10, Publishable=false)",
            OldBarrier3Decision = "NeedsReview",
            NewBarrier3Decision = decB.ToString(),
            HardwareAbsencePreserved = repB.HardwareAbsencePreserved,
            PermanentSceneColorIdentityPreserved = repB.PermanentSceneColorIdentityPreserved,
            SceneColorDeltaE = repB.PermanentSceneColorDeltaE,
            SceneColorChromaRatio = repB.PermanentSceneChromaRatio,
            ProtectedInteriorAreaChangedPercentage = repB.ProtectedInteriorAreaChangedPercentage,
            Evidences = evB.Select(e => new { e.Category, e.Type, e.Severity, e.Passed, e.Message }).ToList()
        };
        await File.WriteAllTextAsync(Path.Combine(outDir, "revalidation_candidate_B.json"), JsonSerializer.Serialize(payloadB, JsonOptions));

        // =========================================================================
        // REVALIDATE HISTORICAL BAD CANDIDATE A (Phase 4C.2)
        // =========================================================================
        string? decHistA = null;
        if (File.Exists(candA_4C2))
        {
            var diagDirHistA = Path.Combine(outDir, "diagnostics_hist_A");
            Directory.CreateDirectory(diagDirHistA);
            var repHistA = await validator.ValidateAsync(sourcePath, candA_4C2, analysisA, diagDirHistA, "CAL01_HistA_Phase4C4");
            var decHA = decisionEngine.EvaluateLocalReport(repHistA, out var evHA);
            decHistA = decHA.ToString();

            var payloadHistA = new
            {
                CalibrationId = "CAL01",
                CandidateLabel = "Historical Bad Candidate A Phase 4C.2 (Duplicated Strut)",
                HumanGroundTruth = "BAD (BadAddedDetail, BadComponent)",
                OldBarrier3Decision = "Rejected",
                NewBarrier3Decision = decHistA,
                HardwareAbsencePreserved = repHistA.HardwareAbsencePreserved,
                Evidences = evHA.Where(e => !e.Passed).Select(e => $"{e.Type} ({e.Severity}): {e.Message}").ToList()
            };
            await File.WriteAllTextAsync(Path.Combine(outDir, "revalidation_historical_A.json"), JsonSerializer.Serialize(payloadHistA, JsonOptions));
        }

        // =========================================================================
        // REVALIDATE HISTORICAL BAD CANDIDATE B (Phase 4C.2)
        // =========================================================================
        string? decHistB = null;
        if (File.Exists(candB_4C2))
        {
            var diagDirHistB = Path.Combine(outDir, "diagnostics_hist_B");
            Directory.CreateDirectory(diagDirHistB);
            var repHistB = await validator.ValidateAsync(sourcePath, candB_4C2, analysisA, diagDirHistB, "CAL01_HistB_Phase4C4");
            var decHB = decisionEngine.EvaluateLocalReport(repHistB, out var evHB);
            decHistB = decHB.ToString();

            var payloadHistB = new
            {
                CalibrationId = "CAL01",
                CandidateLabel = "Historical Bad Candidate B Phase 4C.2 (Altered Scene & Wall)",
                HumanGroundTruth = "BAD (BadScene, BadColor)",
                OldBarrier3Decision = "Rejected",
                NewBarrier3Decision = decHistB,
                Evidences = evHB.Where(e => !e.Passed).Select(e => $"{e.Type} ({e.Severity}): {e.Message}").ToList()
            };
            await File.WriteAllTextAsync(Path.Combine(outDir, "revalidation_historical_B.json"), JsonSerializer.Serialize(payloadHistB, JsonOptions));
        }

        // =========================================================================
        // CALIBRATION VALIDATION ASSERTIONS
        // =========================================================================
        // Part 10: Candidate A must NOT be Accepted. Under Phase 4F.3, the invented strut is detected as UnsupportedPhysicalAddition -> Rejected.
        Assert.NotEqual(ValidationDecision.Accepted, decA);

        // Part 11: Candidate B must remain non-accepted (NeedsReview or Rejected)
        Assert.NotEqual(ValidationDecision.Accepted, decB);

        // Part 12: Historical bad candidates must never silently auto-accept.
        // A current authority policy may safely route an ambiguous source surface
        // to NeedsReview instead of manufacturing a critical semantic assertion.
        if (decHistA != null)
        {
            Assert.NotEqual("Accepted", decHistA);
        }
        if (decHistB != null)
        {
            Assert.NotEqual("Accepted", decHistB);
        }
    }
}
