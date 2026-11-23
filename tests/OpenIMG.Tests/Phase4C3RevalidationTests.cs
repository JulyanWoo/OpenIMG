using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using OpenCvSharp;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.Analysis;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase4C3RevalidationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    [Fact]
    public async Task RevalidateExisting_CAL01_CandidateA_And_CandidateB()
    {
        var repoRoot = TestArtifactWorkspace.FindRepoRoot();
        var manifestPath = Path.Combine(repoRoot, "calibration", "phase3", "calibration_manifest.json");
        var manifest = File.Exists(manifestPath)
            ? JsonSerializer.Deserialize<List<CalibrationManifestItem>>(await File.ReadAllTextAsync(manifestPath))
            : null;
        var sourcePath = manifest?.FirstOrDefault(item => item.CalibrationId == "CAL01")?.SourcePath;
        var calRoot = Path.Combine(repoRoot, "calibration");
        var candAPath = Path.Combine(calRoot, "phase4c2", "live", "CAL01", "candidate_A", "candidate_A_local_hardened.png");
        var candBPath = Path.Combine(calRoot, "phase4c2", "live", "CAL01", "candidate_B", "candidate_B_gemini_hardened.png");

        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath) || !File.Exists(candAPath) || !File.Exists(candBPath))
        {
            return; // Skip if test image or artifacts are not present
        }

        using var sourceMat = Cv2.ImRead(sourcePath);
        using var candAMat = Cv2.ImRead(candAPath);
        using var candBMat = Cv2.ImRead(candBPath);

        // Run local analysis on original image
        var hwDetector = new OpenCvHardwareCandidateDetector();
        var hardwareCandidates = hwDetector.DetectHardwareCandidates(sourceMat);

        var colorAnalyzer = new OpenCvColorRegionAnalyzer();
        var colorRegions = colorAnalyzer.AnalyzeColorRegions(sourceMat);

        var sceneColorAnalyzer = new OpenCvSceneColorAnalyzer();
        var sceneColorRefs = sceneColorAnalyzer.ExtractSceneColorReferences(sourceMat);

        var contract = new LocalFurnitureContract
        {
            SourceFileName = Path.GetFileName(sourcePath),
            HardwareCandidates = hardwareCandidates,
            ColorRegions = colorRegions,
            SceneColorReferences = sceneColorRefs,
            FurnitureBounds = new NormalizedRectangle(0.0, 0.16, 0.99, 0.84)
        };

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var adaptedAnalysis = adapter.Adapt(contract);

        var options = new OpenImgOptions { RestorationProfile = "HighQualityConservative" };
        var validator = new OpenCvImageValidator(options);
        var decisionEngine = new ValidationDecisionEngine(options);

        var outDir = TestArtifactWorkspace.Create("phase4c3-revalidation");
        Directory.CreateDirectory(outDir);

        // Revalidate Candidate A
        var diagA = Path.Combine(outDir, "diagnostics_A");
        Directory.CreateDirectory(diagA);
        var repA = await validator.ValidateAsync(sourcePath, candAPath, adaptedAnalysis, diagA, "CAL01_reval_A");
        var decA = decisionEngine.EvaluateLocalReport(repA, out var evA);

        var payloadA = new
        {
            CalibrationId = "CAL01",
            CandidateLabel = "Candidate A (Historical Local-First Hardened)",
            FilePath = candAPath,
            Decision = decA.ToString(),
            HardwareAbsencePreserved = repA.HardwareAbsencePreserved,
            PermanentSceneColorIdentityPreserved = repA.PermanentSceneColorIdentityPreserved,
            SceneColorDeltaE = repA.PermanentSceneColorDeltaE,
            SceneColorChromaRatio = repA.PermanentSceneChromaRatio,
            CriticalOrWarningEvidences = evA.Where(e => !e.Passed).Select(e => $"{e.Type} ({e.Severity}): {e.Message}").ToList(),
            DefectAnalysis = new
            {
                HardwareCardinalityViolationDetected = evA.Any(e => e.Type == "HardwareAbsenceViolated" && !e.Passed),
                WallColorPreservationAcceptable = repA.PermanentSceneColorIdentityPreserved,
                FinalVerdict = "BAD (BadAddedDetail, BadComponent)",
                Publishable = false
            }
        };

        await File.WriteAllTextAsync(Path.Combine(outDir, "revalidation_A.json"), JsonSerializer.Serialize(payloadA, JsonOptions));

        // Revalidate Candidate B
        var diagB = Path.Combine(outDir, "diagnostics_B");
        Directory.CreateDirectory(diagB);
        var repB = await validator.ValidateAsync(sourcePath, candBPath, adaptedAnalysis, diagB, "CAL01_reval_B");
        var decB = decisionEngine.EvaluateLocalReport(repB, out var evB);

        var payloadB = new
        {
            CalibrationId = "CAL01",
            CandidateLabel = "Candidate B (Historical Gemini-Analyzed Hardened)",
            FilePath = candBPath,
            Decision = decB.ToString(),
            HardwareAbsencePreserved = repB.HardwareAbsencePreserved,
            PermanentSceneColorIdentityPreserved = repB.PermanentSceneColorIdentityPreserved,
            SceneColorDeltaE = repB.PermanentSceneColorDeltaE,
            SceneColorChromaRatio = repB.PermanentSceneChromaRatio,
            SceneColorReferences = adaptedAnalysis.SceneColorReferences,
            CriticalOrWarningEvidences = evB.Where(e => !e.Passed).Select(e => $"{e.Type} ({e.Severity}): {e.Message}").ToList(),
            DefectAnalysis = new
            {
                HardwareLayoutAcceptable = repB.HardwareAbsencePreserved,
                WallColorBleachedDetected = evB.Any(e => e.Type == "PermanentSceneColorIdentityChanged" && !e.Passed) || !repB.PermanentSceneColorIdentityPreserved,
                FinalVerdict = "BAD (BadColor)",
                Publishable = false
            }
        };

        await File.WriteAllTextAsync(Path.Combine(outDir, "revalidation_B.json"), JsonSerializer.Serialize(payloadB, JsonOptions));

        // Source-derived wall color became explicitly uncertain under the current
        // authority policy. A human-BAD historical result may therefore route to
        // review rather than claim a false critical color certainty, but it must
        // never be automatically accepted.
        Assert.NotEqual(ValidationDecision.Accepted, decA);
        Assert.True(payloadA.DefectAnalysis.WallColorPreservationAcceptable, "Candidate A should preserve wall color");
        Assert.True(payloadA.DefectAnalysis.HardwareCardinalityViolationDetected, "Candidate A should trigger HardwareAbsenceViolated");

        // Assertions for Candidate B:
        Assert.NotEqual(ValidationDecision.Accepted, decB);
        Assert.True(payloadB.DefectAnalysis.HardwareLayoutAcceptable, "Candidate B should preserve single hardware strut");
        var hasStrictSceneColorReference = adaptedAnalysis.SceneColorReferences.Any(c => c.Authority == ConstraintAuthority.Strict && !c.ColorConflictDetected);
        if (hasStrictSceneColorReference)
        {
            Assert.True(payloadB.DefectAnalysis.WallColorBleachedDetected, "A verified wall-color reference should trigger PermanentSceneColorIdentityChanged.");
        }
        else
        {
            Assert.False(payloadB.DefectAnalysis.WallColorBleachedDetected, "An uncertain source-color sample must not manufacture a false critical color claim.");
        }
    }
}
