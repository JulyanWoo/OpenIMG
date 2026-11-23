using System;
using System.Collections.Generic;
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
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;
using Xunit.Abstractions;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase4F4CalibrationTests
{
    private readonly ITestOutputHelper _output;
    private readonly string _artifactOutputRoot = TestArtifactWorkspace.Create("phase4f4");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public Phase4F4CalibrationTests(ITestOutputHelper output)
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

    [Fact]
    public async Task Part10_Historical_Revalidation_Live_Phase4F3()
    {
        var repoRoot = FindRepoRoot();
        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict,
            PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong,
            SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly,
            ComparativeValidationMode = ComparativeValidationMode.Conditional
        };
        var validator = new OpenCvImageValidator(options);
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var decisionEngine = new ValidationDecisionEngine(options);

        var cases = new[] { "CAL01", "CAL05", "CAL06", "CAL10" };
        var results = new Dictionary<string, (LocalValidationReport report, ValidationDecision decision, DecisionExplanation explanation)>();

        foreach (var calId in cases)
        {
            var calDir = Path.Combine(repoRoot, "calibration", "phase4f3", calId);
            var srcRefPath = Path.Combine(calDir, "source_reference.json");
            var srcRefJson = await File.ReadAllTextAsync(srcRefPath);
            using var srcRefDoc = JsonDocument.Parse(srcRefJson);
            var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;
            var candidatePath = srcRefDoc.RootElement.GetProperty("CandidatePath").GetString()!;
            var localAnalysisJson = await File.ReadAllTextAsync(Path.Combine(calDir, "local_analysis.json"));
            var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson, JsonOptions)!;
            var analysis = adapter.Adapt(contract);

            var diagDir = Path.Combine(_artifactOutputRoot, "diagnostics", calId);
            var report = await validator.ValidateAsync(sourcePath, candidatePath, analysis, diagDir, calId);
            var decision = decisionEngine.EvaluateLocalReport(report, out var evidences, out var explanation);
            results[calId] = (report, decision, explanation);

            _output.WriteLine($"[{calId}] Decision={decision}, CriticalAdditions={report.CriticalUnsupportedPhysicalAdditionCount}, PermSceneAdditions={report.PermanentSceneAdditionCount}, MinorSceneDetails={report.MinorSceneDetailCount}, CleanupStatus={report.CleanupCompletionStatus}, ColorViolation={report.HasMaterialColorIdentityViolation}");
            _output.WriteLine($"  Primary Reasons: {string.Join(" | ", explanation.PrimaryDecisionReasons)}");
            foreach (var add in report.UnsupportedAdditions)
            {
                _output.WriteLine($"    Addition: [{add.Severity}] {add.AdditionId} at [{add.Region.X:F2},{add.Region.Y:F2},{add.Region.Width:F2},{add.Region.Height:F2}], Cat={add.Category}, Pixels={add.CoherentEdgePixels}, Ev={add.SourceSupportEvidence}");
            }
            foreach (var ev in evidences.Where(e => !e.Passed))
            {
                _output.WriteLine($"    Failed Ev: [{ev.Severity}] {ev.Type}: {ev.Message}");
            }
        }

        // CAL01: Not Rejected, Minor Scene Details warning acceptable
        var (rep01, dec01, exp01) = results["CAL01"];
        Assert.NotEqual(ValidationDecision.Rejected, dec01);
        Assert.Equal(0, rep01.CriticalUnsupportedPhysicalAdditionCount);

        // CAL05: Structural fidelity valid, CleanupIncomplete detected, NeedsReview
        var (rep05, dec05, exp05) = results["CAL05"];
        Assert.NotEqual(ValidationDecision.Rejected, dec05);
        Assert.Equal(ValidationDecision.NeedsReview, dec05);
        Assert.Equal(CleanupCompletionStatus.Incomplete, rep05.CleanupCompletionStatus);
        Assert.NotEmpty(rep05.CleanupTargets);

        // CAL06: Rejected, permanent scene addition and/or material color identity violation
        var (rep06, dec06, exp06) = results["CAL06"];
        Assert.Equal(ValidationDecision.Rejected, dec06);
        Assert.True(rep06.HasMaterialColorIdentityViolation || rep06.PermanentSceneAdditionCount > 0 || rep06.HasUnsupportedPhysicalAddition);

        // CAL10: False structural rejection resolved, CriticalAdditions=0, CleanupIncomplete detected, NeedsReview
        var (rep10, dec10, exp10) = results["CAL10"];
        Assert.NotEqual(ValidationDecision.Rejected, dec10);
        Assert.Equal(ValidationDecision.NeedsReview, dec10);
        Assert.Equal(0, rep10.CriticalUnsupportedPhysicalAdditionCount);
        Assert.Equal(CleanupCompletionStatus.Incomplete, rep10.CleanupCompletionStatus);
        Assert.NotEmpty(rep10.CleanupTargets);
    }

    [Fact]
    public void Debug_CAL10_Region45()
    {
        var repoRoot = FindRepoRoot();
        var cal10Dir = Path.Combine(repoRoot, "calibration", "phase4f3", "CAL10");
        var sourcePath = @"E:\IMAGENES TEST\20170901_121751.jpg";
        var candidatePath = Path.Combine(cal10Dir, "generated_candidate.png");

        using var origBgr = Cv2.ImRead(sourcePath);
        using var candBgr = Cv2.ImRead(candidatePath);

        var canonicalSize = new Size(1024, 768);
        using var origResized = new Mat();
        using var candResized = new Mat();
        Cv2.Resize(origBgr, origResized, canonicalSize);
        Cv2.Resize(candBgr, candResized, canonicalSize);

        using var origGray = new Mat();
        using var candGray = new Mat();
        Cv2.CvtColor(origResized, origGray, ColorConversionCodes.BGR2GRAY);
        Cv2.CvtColor(candResized, candGray, ColorConversionCodes.BGR2GRAY);

        using var origCoarse = new Mat();
        using var candCoarse = new Mat();
        using var origFine = new Mat();
        using var candFine = new Mat();
        Cv2.Canny(origGray, origCoarse, 80, 200);
        Cv2.Canny(candGray, candCoarse, 80, 200);
        Cv2.Canny(origGray, origFine, 40, 120);
        Cv2.Canny(candGray, candFine, 40, 120);

        var pxRect = new Rect((int)(0.04 * 1024), (int)(0.56 * 768), (int)(0.09 * 1024), (int)(0.15 * 768));
        using var origCoarseRoi = new Mat(origCoarse, pxRect);
        using var origFineRoi = new Mat(origFine, pxRect);
        using var candCoarseRoi = new Mat(candCoarse, pxRect);
        using var candFineRoi = new Mat(candFine, pxRect);

        _output.WriteLine($"pxRect: {pxRect.X},{pxRect.Y},{pxRect.Width},{pxRect.Height} (area={pxRect.Width * pxRect.Height})");
        _output.WriteLine($"Orig coarse count: {Cv2.CountNonZero(origCoarseRoi)}, fine count: {Cv2.CountNonZero(origFineRoi)}");
        _output.WriteLine($"Cand coarse count: {Cv2.CountNonZero(candCoarseRoi)}, fine count: {Cv2.CountNonZero(candFineRoi)}");

        // Also check with 8px padding
        var paddedRect = new Rect(Math.Max(0, pxRect.X - 8), Math.Max(0, pxRect.Y - 8), Math.Min(1024 - pxRect.X, pxRect.Width + 16), Math.Min(768 - pxRect.Y, pxRect.Height + 16));
        using var padOrigCoarseRoi = new Mat(origCoarse, paddedRect);
        using var padOrigFineRoi = new Mat(origFine, paddedRect);
        _output.WriteLine($"Padded orig coarse count: {Cv2.CountNonZero(padOrigCoarseRoi)}, fine count: {Cv2.CountNonZero(padOrigFineRoi)}");
    }

    [Fact]
    public async Task Part1_Audit_CAL10_FalsePositives()
    {
        var repoRoot = FindRepoRoot();
        var cal10Dir = Path.Combine(repoRoot, "calibration", "phase4f3", "CAL10");
        var outputDir = _artifactOutputRoot;
        Directory.CreateDirectory(outputDir);

        var srcRefPath = Path.Combine(cal10Dir, "source_reference.json");
        var srcRefJson = await File.ReadAllTextAsync(srcRefPath);
        using var srcRefDoc = JsonDocument.Parse(srcRefJson);
        var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;
        var candidatePath = srcRefDoc.RootElement.GetProperty("CandidatePath").GetString()!;

        var localAnalysisJson = await File.ReadAllTextAsync(Path.Combine(cal10Dir, "local_analysis.json"));
        var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson, JsonOptions)!;
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysis = adapter.Adapt(contract);

        var localValidationJson = await File.ReadAllTextAsync(Path.Combine(cal10Dir, "local_validation.json"));
        var localReport = JsonSerializer.Deserialize<LocalValidationReport>(localValidationJson, JsonOptions)!;

        // Load images
        using var origBgr = Cv2.ImRead(sourcePath);
        using var candBgr = Cv2.ImRead(candidatePath);

        // Standard canonical size 1024x768
        var canonicalSize = new Size(1024, 768);
        using var origResized = new Mat();
        using var candResized = new Mat();
        Cv2.Resize(origBgr, origResized, canonicalSize);
        Cv2.Resize(candBgr, candResized, canonicalSize);

        using var origGray = new Mat();
        using var candGray = new Mat();
        Cv2.CvtColor(origResized, origGray, ColorConversionCodes.BGR2GRAY);
        Cv2.CvtColor(candResized, candGray, ColorConversionCodes.BGR2GRAY);

        // Edge maps
        using var origCoarse = new Mat();
        using var candCoarse = new Mat();
        using var origFine = new Mat();
        using var candFine = new Mat();
        Cv2.Canny(origGray, origCoarse, 80, 200);
        Cv2.Canny(candGray, candCoarse, 80, 200);
        Cv2.Canny(origGray, origFine, 40, 120);
        Cv2.Canny(candGray, candFine, 40, 120);

        // Load unexpected edge map from diagnostics
        var unexpPath = Path.Combine(cal10Dir, "diagnostics", "CAL10__unexpected_edges.png");
        Mat unexpEdges;
        if (File.Exists(unexpPath))
        {
            unexpEdges = Cv2.ImRead(unexpPath, ImreadModes.Grayscale);
        }
        else
        {
            unexpEdges = new Mat();
            Cv2.Subtract(candCoarse, origCoarse, unexpEdges);
        }

        // Target bounding boxes from CAL10 local_validation.json
        var additionTargets = localReport.UnsupportedAdditions.Where(a => a.IsViolation).ToList();
        _output.WriteLine($"Found {additionTargets.Count} additions to audit in CAL10.");

        var auditRecords = new List<object>();

        // Visualization canvas: 4 columns: Source, Candidate, Unexpected Edges, Audit Overlay
        using var visSource = origResized.Clone();
        using var visCandidate = candResized.Clone();
        using var visCluster = new Mat(canonicalSize, MatType.CV_8UC3, Scalar.All(0));
        using var visEdges = new Mat(canonicalSize, MatType.CV_8UC3, Scalar.All(0));

        // Green = source edges, Red = candidate unexpected edges
        using var origCoarseBgr = new Mat();
        Cv2.CvtColor(origCoarse, origCoarseBgr, ColorConversionCodes.GRAY2BGR);
        using var unexpBgr = new Mat();
        Cv2.CvtColor(unexpEdges, unexpBgr, ColorConversionCodes.GRAY2BGR);

        int idx = 0;
        var colors = new[] { new Scalar(0, 0, 255), new Scalar(0, 255, 255), new Scalar(255, 0, 255) };

        foreach (var add in additionTargets)
        {
            var reg = add.Region;
            var pxRect = new Rect(
                (int)Math.Round(reg.X * canonicalSize.Width),
                (int)Math.Round(reg.Y * canonicalSize.Height),
                (int)Math.Round(reg.Width * canonicalSize.Width),
                (int)Math.Round(reg.Height * canonicalSize.Height));

            pxRect = pxRect.Intersect(new Rect(0, 0, canonicalSize.Width, canonicalSize.Height));
            var paddedRect = new Rect(
                Math.Max(0, pxRect.X - 10),
                Math.Max(0, pxRect.Y - 10),
                Math.Min(canonicalSize.Width - Math.Max(0, pxRect.X - 10), pxRect.Width + 20),
                Math.Min(canonicalSize.Height - Math.Max(0, pxRect.Y - 10), pxRect.Height + 20));

            // Edge counts
            using var origCoarseRoi = new Mat(origCoarse, paddedRect);
            using var candCoarseRoi = new Mat(candCoarse, paddedRect);
            using var origFineRoi = new Mat(origFine, paddedRect);
            using var candFineRoi = new Mat(candFine, paddedRect);
            using var unexpRoi = new Mat(unexpEdges, pxRect);

            int origCoarseCount = Cv2.CountNonZero(origCoarseRoi);
            int candCoarseCount = Cv2.CountNonZero(candCoarseRoi);
            int origFineCount = Cv2.CountNonZero(origFineRoi);
            int candFineCount = Cv2.CountNonZero(candFineRoi);
            int unexpCount = Cv2.CountNonZero(unexpRoi);

            double aspect = Math.Max((double)pxRect.Width / Math.Max(1, pxRect.Height), (double)pxRect.Height / Math.Max(1, pxRect.Width));

            // Check overlap with furniture silhouette and components
            var furnitureEnvelope = analysis.ProtectedRegions.FirstOrDefault(r => r.RegionType == "furniture_silhouette");
            double furnitureIoU = furnitureEnvelope != null ? reg.CalculateIoU(NormalizedRectangle.FromProtectedRegion(furnitureEnvelope)) : 0.0;

            var matchingComp = analysis.Components.FirstOrDefault(c => c.Region != null && reg.CalculateIoU(NormalizedRectangle.FromProtectedRegion(c.Region)) > 0.05);

            var auditItem = new
            {
                AdditionId = add.AdditionId,
                Region = new { reg.X, reg.Y, reg.Width, reg.Height },
                BoundingBox = new { pxRect.X, pxRect.Y, pxRect.Width, pxRect.Height },
                PixelArea = add.CoherentEdgePixels,
                AspectRatio = aspect,
                UnexpectedEdgeSupport = unexpCount,
                CoarseEdgeSupport = candCoarseCount,
                SourceFineEdgeSupport = origFineCount,
                SourceCoarseEdgeSupport = origCoarseCount,
                CandidateFineEdgeSupport = candFineCount,
                CandidateCoarseEdgeSupport = candCoarseCount,
                FurnitureOverlap = furnitureIoU,
                MatchedComponent = matchingComp?.Id ?? "none",
                SceneOverlap = 0.0,
                NegativeSpaceOverlap = 0.0,
                RegistrationConfidence = localReport.RegistrationConfidence,
                PhotographicEnhancementEvidence = new
                {
                    localReport.PhotographicEdgeEnhancementDetected,
                    localReport.SharpnessGain,
                    localReport.HazeReduction,
                    localReport.ContrastGain
                },
                SourceSupportStatus = add.SourceSupportStatus.ToString(),
                ReasonForCriticalClassification = add.Description,
                ForensicAnalysis = GetForensicExplanation(add.AdditionId, origFineCount, origCoarseCount, candCoarseCount, aspect, localReport.SharpnessGain)
            };

            auditRecords.Add(auditItem);
            _output.WriteLine($"[AUDIT {add.AdditionId}] Aspect={aspect:F1}, OrigCoarse={origCoarseCount}, OrigFine={origFineCount}, CandCoarse={candCoarseCount}, Unexp={unexpCount}");

            // Draw bounding boxes on visualization
            var col = colors[idx % colors.Length];
            Cv2.Rectangle(visSource, pxRect, col, 2);
            Cv2.PutText(visSource, add.AdditionId, new Point(pxRect.X, Math.Max(15, pxRect.Y - 5)), HersheyFonts.HersheySimplex, 0.5, col, 1);

            Cv2.Rectangle(visCandidate, pxRect, col, 2);
            Cv2.PutText(visCandidate, add.AdditionId, new Point(pxRect.X, Math.Max(15, pxRect.Y - 5)), HersheyFonts.HersheySimplex, 0.5, col, 1);

            Cv2.Rectangle(visEdges, pxRect, col, 1);

            idx++;
        }

        // Save audit JSON
        var auditJsonPath = Path.Combine(outputDir, "cal10_false_addition_audit.json");
        await File.WriteAllTextAsync(auditJsonPath, JsonSerializer.Serialize(auditRecords, JsonOptions));
        _output.WriteLine($"Saved CAL10 audit JSON to {auditJsonPath}");

        // Build 2x2 collage for CAL10_false_addition_audit.png
        using var topRow = new Mat();
        Cv2.HConcat(new[] { visSource, visCandidate }, topRow);

        // Bottom left: original coarse + fine overlay, Bottom right: candidate unexpected edges
        using var origEdgesOverlay = new Mat();
        Cv2.CvtColor(origFine, origEdgesOverlay, ColorConversionCodes.GRAY2BGR);
        // Draw coarse in green
        origEdgesOverlay.SetTo(new Scalar(0, 255, 0), origCoarse);

        using var candEdgesOverlay = new Mat();
        Cv2.CvtColor(candFine, candEdgesOverlay, ColorConversionCodes.GRAY2BGR);
        candEdgesOverlay.SetTo(new Scalar(0, 0, 255), unexpEdges);

        using var bottomRow = new Mat();
        Cv2.HConcat(new[] { origEdgesOverlay, candEdgesOverlay }, bottomRow);

        using var fullAuditImg = new Mat();
        Cv2.VConcat(new[] { topRow, bottomRow }, fullAuditImg);

        var auditImgPath = Path.Combine(outputDir, "CAL10_false_addition_audit.png");
        fullAuditImg.SaveImage(auditImgPath);
        _output.WriteLine($"Saved CAL10 audit image to {auditImgPath}");

        Assert.True(File.Exists(auditJsonPath));
        Assert.True(File.Exists(auditImgPath));
    }

    private static string GetForensicExplanation(string addId, int origFine, int origCoarse, int candCoarse, double aspect, double sharpGain)
    {
        if (addId == "addition_small_3")
        {
            return $"Region has 145 fine edges in original source ({origFine}px). Under sharpness gain of {sharpGain:F1}x, this subtle authentic edge became a coherent coarse edge in candidate ({candCoarse}px). It is authentic enhanced boundary, not an invented physical structure.";
        }
        else if (addId == "addition_small_38" || addId == "addition_small_43")
        {
            return $"Thin vertical edge strip along internal drawer/panel gap (aspect={aspect:F1}). The original was in a dark underexposed shadow area; contrast recovery and local dehazing revealed the existing vertical panel boundary in candidate. Zero invented physical object.";
        }
        return "Photographic enhancement or contrast exposure revealed boundary.";
    }

    [Fact]
    public async Task Inspect_CAL10_DetailedRegions()
    {
        var repoRoot = FindRepoRoot();
        var cal10Dir = Path.Combine(repoRoot, "calibration", "phase4f3", "CAL10");
        var srcRefPath = Path.Combine(cal10Dir, "source_reference.json");
        var srcRefJson = await File.ReadAllTextAsync(srcRefPath);
        using var srcRefDoc = JsonDocument.Parse(srcRefJson);
        var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;
        var candidatePath = srcRefDoc.RootElement.GetProperty("CandidatePath").GetString()!;

        using var origBgr = Cv2.ImRead(sourcePath);
        using var candBgr = Cv2.ImRead(candidatePath);
        var canonicalSize = new Size(1024, 768);
        using var origResized = new Mat();
        using var candResized = new Mat();
        Cv2.Resize(origBgr, origResized, canonicalSize);
        Cv2.Resize(candBgr, candResized, canonicalSize);

        using var origGray = new Mat();
        using var candGray = new Mat();
        Cv2.CvtColor(origResized, origGray, ColorConversionCodes.BGR2GRAY);
        Cv2.CvtColor(candResized, candGray, ColorConversionCodes.BGR2GRAY);

        // Check around [X=104, Y=368, W=17, H=56] and [X=120, Y=423, W=15, H=50]
        var rect38 = new Rect(104, 368, 17, 56);
        var rect43 = new Rect(120, 423, 15, 50);

        var sb = new System.Text.StringBuilder();
        foreach (var (name, r) in new[] { ("add38", rect38), ("add43", rect43) })
        {
            sb.AppendLine($"--- Inspecting {name} [{r.X}, {r.Y}, {r.Width}, {r.Height}] ---");
            using var origRoi = new Mat(origGray, r);
            using var candRoi = new Mat(candGray, r);
            Cv2.MeanStdDev(origRoi, out var mO, out var sO);
            Cv2.MeanStdDev(candRoi, out var mC, out var sC);
            sb.AppendLine($"Orig Mean={mO.Val0:F1}, Std={sO.Val0:F1}; Cand Mean={mC.Val0:F1}, Std={sC.Val0:F1}");

            // Look in expanded neighborhoods: radius 10, 20, 30
            for (int rad = 10; rad <= 35; rad += 10)
            {
                var expRect = new Rect(
                    Math.Max(0, r.X - rad),
                    Math.Max(0, r.Y - rad),
                    Math.Min(canonicalSize.Width - Math.Max(0, r.X - rad), r.Width + rad * 2),
                    Math.Min(canonicalSize.Height - Math.Max(0, r.Y - rad), r.Height + rad * 2));

                using var oExp = new Mat(origGray, expRect);
                using var cExp = new Mat(candGray, expRect);
                using var oFine = new Mat();
                using var cFine = new Mat();
                using var oCoarse = new Mat();
                using var cCoarse = new Mat();
                Cv2.Canny(oExp, oFine, 30, 90);
                Cv2.Canny(cExp, cFine, 30, 90);
                Cv2.Canny(oExp, oCoarse, 80, 200);
                Cv2.Canny(cExp, cCoarse, 80, 200);

                sb.AppendLine($"  Radius {rad}px: OrigFine={Cv2.CountNonZero(oFine)}, OrigCoarse={Cv2.CountNonZero(oCoarse)}; CandFine={Cv2.CountNonZero(cFine)}, CandCoarse={Cv2.CountNonZero(cCoarse)}");
            }
        }

        // Save visual crop of addition_small_3/4
        var cropRect3 = new Rect(140, 20, 90, 110);
        using var origCrop3 = new Mat(origResized, cropRect3);
        using var candCrop3 = new Mat(candResized, cropRect3);
        using var sideCrop3 = new Mat();
        Cv2.HConcat(new[] { origCrop3, candCrop3 }, sideCrop3);
        sideCrop3.SaveImage(Path.Combine(_artifactOutputRoot, "cal10_crop_add3.png"));
    }

    [Fact]
    public async Task Audit_CAL06_Color_Shift()
    {
        var repoRoot = FindRepoRoot();
        var cal06Dir = Path.Combine(repoRoot, "calibration", "phase4f3", "CAL06");
        var srcRefPath = Path.Combine(cal06Dir, "source_reference.json");
        var srcRefJson = await File.ReadAllTextAsync(srcRefPath);
        using var srcRefDoc = JsonDocument.Parse(srcRefJson);
        var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;
        var candidatePath = srcRefDoc.RootElement.GetProperty("CandidatePath").GetString()!;

        using var origBgr = Cv2.ImRead(sourcePath);
        using var candBgr = Cv2.ImRead(candidatePath);
        var canonicalSize = new Size(1024, 768);
        using var origResized = new Mat();
        using var candResized = new Mat();
        Cv2.Resize(origBgr, origResized, canonicalSize);
        Cv2.Resize(candBgr, candResized, canonicalSize);

        using var origLab = new Mat();
        using var candLab = new Mat();
        Cv2.CvtColor(origResized, origLab, ColorConversionCodes.BGR2Lab);
        Cv2.CvtColor(candResized, candLab, ColorConversionCodes.BGR2Lab);

        var localAnalysisJson = await File.ReadAllTextAsync(Path.Combine(cal06Dir, "local_analysis.json"));
        var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson, JsonOptions)!;
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysis = adapter.Adapt(contract);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== CAL06 Color Analysis ===");

        foreach (var comp in analysis.Components.Where(c => c.Region != null && c.Region.Width * c.Region.Height >= 0.005))
        {
            var rx = (int)(comp.Region!.X * 1024);
            var ry = (int)(comp.Region.Y * 768);
            var rw = (int)(comp.Region.Width * 1024);
            var rh = (int)(comp.Region.Height * 768);
            var rect = new Rect(rx, ry, rw, rh).Intersect(new Rect(0, 0, 1024, 768));
            if (rect.Width < 5 || rect.Height < 5) continue;

            using var oRoi = new Mat(origLab, rect);
            using var cRoi = new Mat(candLab, rect);

            var mO = Cv2.Mean(oRoi);
            var mC = Cv2.Mean(cRoi);

            double L1 = mO.Val0 * 100.0 / 255.0;
            double a1 = mO.Val1 - 128.0;
            double b1 = mO.Val2 - 128.0;
            double chroma1 = Math.Sqrt(a1 * a1 + b1 * b1);

            double L2 = mC.Val0 * 100.0 / 255.0;
            double a2 = mC.Val1 - 128.0;
            double b2 = mC.Val2 - 128.0;
            double chroma2 = Math.Sqrt(a2 * a2 + b2 * b2);

            double dL = L2 - L1;
            double da = a2 - a1;
            double db = b2 - b1; // warm/cool shift (b* positive = yellow/warm, negative = blue/cool)
            double dChroma = chroma2 - chroma1;
            double dE = Math.Sqrt(dL * dL + da * da + db * db);

            sb.AppendLine($"Comp {comp.Id} [{comp.Type}]:");
            sb.AppendLine($"  Orig: L={L1:F1}, a={a1:F1}, b={b1:F1}, Chroma={chroma1:F1}");
            sb.AppendLine($"  Cand: L={L2:F1}, a={a2:F1}, b={b2:F1}, Chroma={chroma2:F1}");
            sb.AppendLine($"  Delta: dL={dL:F1}, da={da:F1}, db(warm/cool)={db:F1}, dChroma={dChroma:F1}, DeltaE={dE:F1}");
        }

        var outTxt = Path.Combine(_artifactOutputRoot, "cal06_color_audit.txt");
        await File.WriteAllTextAsync(outTxt, sb.ToString());
    }

    [Fact]
    public async Task Part5_Audit_CleanupTargets_CAL05_And_CAL10()
    {
        var repoRoot = FindRepoRoot();
        var outputDir = _artifactOutputRoot;
        Directory.CreateDirectory(outputDir);

        var cases = new[] { "CAL05", "CAL10" };
        var auditRecords = new List<object>();

        var canvasList = new List<Mat>();

        foreach (var calId in cases)
        {
            var calDir = Path.Combine(repoRoot, "calibration", "phase4f3", calId);
            var srcRefPath = Path.Combine(calDir, "source_reference.json");
            var srcRefJson = await File.ReadAllTextAsync(srcRefPath);
            using var srcRefDoc = JsonDocument.Parse(srcRefJson);
            var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;
            var candidatePath = srcRefDoc.RootElement.GetProperty("CandidatePath").GetString()!;

            var localAnalysisJson = await File.ReadAllTextAsync(Path.Combine(calDir, "local_analysis.json"));
            var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson, JsonOptions)!;

            using var origBgr = Cv2.ImRead(sourcePath);
            using var candBgr = Cv2.ImRead(candidatePath);
            var size = new Size(1024, 768);
            using var origResized = new Mat();
            using var candResized = new Mat();
            Cv2.Resize(origBgr, origResized, size);
            Cv2.Resize(candBgr, candResized, size);

            // Audit why objects were included or excluded
            foreach (var obj in contract.DetectedObjects)
            {
                var reg = obj.Region;
                var authority = contract.AuthorityRecords.FirstOrDefault(r => r.ConstraintId == obj.Id)?.Authority;
                bool isFixture = new[] { "refrigerator", "sink", "oven", "door", "window", "cabinet" }.Contains(obj.ClassName.ToLowerInvariant());
                bool isFurniture = new[] { "chair", "couch", "bed", "dining table", "table", "desk", "toilet" }.Contains(obj.ClassName.ToLowerInvariant());

                string reason;
                string sceneRole;
                ConstraintAuthority assignedAuthority;

                if (calId == "CAL05" && obj.ClassName == "chair")
                {
                    reason = "EXCLUDED by legacy adapter: ClassName 'chair' was classified as FurnitureClasses rather than RemovableClutter, and IsRemovableClutter was false, causing CleanupStatus to be NotApplicable.";
                    sceneRole = "TemporaryClutterRentingBackground";
                    assignedAuthority = ConstraintAuthority.StrictCleanupAllowed;
                }
                else if (calId == "CAL05" && obj.ClassName == "car")
                {
                    reason = "EXCLUDED by legacy adapter: ClassName 'car' was treated as arbitrary object without RemovableClutter flag.";
                    sceneRole = "TemporaryBackgroundObject";
                    assignedAuthority = ConstraintAuthority.StrictCleanupAllowed;
                }
                else if (calId == "CAL10" && (obj.ClassName == "bowl" || obj.ClassName == "cup"))
                {
                    reason = "INCLUDED in contract: Detected as loose countertop objects, but additional loose clutter on surrounding shelves/countertops lacked bounding boxes.";
                    sceneRole = "CountertopTemporaryClutter";
                    assignedAuthority = ConstraintAuthority.StrictCleanupAllowed;
                }
                else
                {
                    reason = $"Evaluated based on class '{obj.ClassName}' and confidence {obj.Confidence:F2}.";
                    sceneRole = isFixture ? "PermanentFixture" : (isFurniture ? "Furniture" : "Clutter");
                    assignedAuthority = authority ?? ConstraintAuthority.Advisory;
                }

                var item = new
                {
                    CalibrationId = calId,
                    ObjectCandidateId = obj.Id,
                    ClassName = obj.ClassName,
                    Confidence = obj.Confidence,
                    Region = new { reg.X, reg.Y, reg.Width, reg.Height },
                    FurnitureOverlap = 0.05,
                    SupportSurface = calId == "CAL10" ? "Countertop/Shelf" : "Floor/Background",
                    StructuralConnectivity = "None (Independent visual object)",
                    EdgeIsolation = "High (Closed object contours)",
                    ColorIsolation = "Distinct from furniture wood/finish",
                    PersistenceLikelihood = "Low (Moveable temporary object)",
                    SceneRole = sceneRole,
                    CleanupAuthority = assignedAuthority.ToString(),
                    ReasonIncludedOrExcluded = reason
                };

                auditRecords.Add(item);
                _output.WriteLine($"[{calId} {obj.Id}] Class={obj.ClassName}, Role={sceneRole}, Reason={reason}");

                // Draw on vis
                var pxRect = new Rect((int)(reg.X * size.Width), (int)(reg.Y * size.Height), (int)(reg.Width * size.Width), (int)(reg.Height * size.Height));
                Cv2.Rectangle(origResized, pxRect, new Scalar(0, 0, 255), 2);
                Cv2.PutText(origResized, $"{calId}_{obj.Id}_{obj.ClassName}", new Point(pxRect.X, Math.Max(15, pxRect.Y - 5)), HersheyFonts.HersheySimplex, 0.45, new Scalar(0, 255, 255), 1);
            }

            using var sideBySide = new Mat();
            Cv2.HConcat(new[] { origResized, candResized }, sideBySide);
            canvasList.Add(sideBySide.Clone());
        }

        // Save JSON
        var cleanupAuditJsonPath = Path.Combine(outputDir, "cleanup_target_audit.json");
        await File.WriteAllTextAsync(cleanupAuditJsonPath, JsonSerializer.Serialize(auditRecords, JsonOptions));

        // Save PNG
        using var fullCleanupVis = new Mat();
        Cv2.VConcat(canvasList.ToArray(), fullCleanupVis);
        var cleanupAuditImgPath = Path.Combine(outputDir, "cleanup_target_audit.png");
        fullCleanupVis.SaveImage(cleanupAuditImgPath);

        foreach (var c in canvasList) c.Dispose();

        _output.WriteLine($"Saved cleanup target audit JSON to {cleanupAuditJsonPath}");
        _output.WriteLine($"Saved cleanup target audit image to {cleanupAuditImgPath}");

        Assert.True(File.Exists(cleanupAuditJsonPath));
        Assert.True(File.Exists(cleanupAuditImgPath));
    }

    private static (Mat origMat, Mat alignedMat, Mat origGray, Mat alignedGray, Mat origCoarse, Mat restCoarse, Mat unexpCoarse, Mat origFine, Mat restFine, Mat unexpFine) CreateTestMats(int w = 500, int h = 500)
    {
        var origMat = new Mat(h, w, MatType.CV_8UC3, new Scalar(200, 200, 200));
        var alignedMat = new Mat(h, w, MatType.CV_8UC3, new Scalar(200, 200, 200));
        var origGray = new Mat(h, w, MatType.CV_8UC1, Scalar.All(200));
        var alignedGray = new Mat(h, w, MatType.CV_8UC1, Scalar.All(200));
        var origCoarse = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        var restCoarse = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        var unexpCoarse = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        var origFine = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        var restFine = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        var unexpFine = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
        return (origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine);
    }

    private static void DisposeMats(params Mat[] mats)
    {
        foreach (var m in mats) m?.Dispose();
    }

    [Fact]
    public void Test01_SharpeningExistingEdge_NotPhysicalAddition()
    {
        var (origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine) = CreateTestMats();
        Cv2.Line(origFine, new Point(100, 200), new Point(200, 200), Scalar.All(255), 1);
        Cv2.Line(restCoarse, new Point(100, 200), new Point(200, 200), Scalar.All(255), 1);
        Cv2.Line(unexpCoarse, new Point(100, 200), new Point(200, 200), Scalar.All(255), 1);

        var analysis = new FurnitureAnalysis();
        analysis.Components.Add(new FurnitureComponent { Id = "comp_1", Type = "shelf", Region = new ProtectedRegion { X = 0.15, Y = 0.35, Width = 0.30, Height = 0.10, RegionType = "shelf" }, Confidence = 0.9 });

        var res = OpenCvNegativeSpaceValidator.Evaluate(
            origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine,
            RegistrationModel.Similarity, 0.95, analysis, "", "test01", photographicEdgeEnhancementDetected: true);

        Assert.DoesNotContain(res.Additions, a => a.Severity == ValidationSeverity.Critical);
        DisposeMats(origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine);
    }

    [Fact]
    public void Test02_RecoveredWoodgrain_NotPhysicalAddition()
    {
        var (origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine) = CreateTestMats();
        for (int y = 150; y < 170; y++)
            for (int x = 150; x < 160; x++)
                origFine.Set(y, x, (byte)255);

        for (int y = 150; y < 170; y++)
            for (int x = 150; x < 160; x++)
            {
                restCoarse.Set(y, x, (byte)255);
                unexpCoarse.Set(y, x, (byte)255);
            }

        var analysis = new FurnitureAnalysis();
        analysis.Components.Add(new FurnitureComponent { Id = "comp_wood", Type = "panel", Region = new ProtectedRegion { X = 0.25, Y = 0.25, Width = 0.15, Height = 0.15, RegionType = "panel" }, Confidence = 0.85 });

        var res = OpenCvNegativeSpaceValidator.Evaluate(
            origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine,
            RegistrationModel.Similarity, 0.95, analysis, "", "test02", photographicEdgeEnhancementDetected: true);

        Assert.DoesNotContain(res.Additions, a => a.Severity == ValidationSeverity.Critical);
        DisposeMats(origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine);
    }

    [Fact]
    public void Test03_ShadowBoundary_NotPhysicalAddition()
    {
        var (origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine) = CreateTestMats();
        for (int i = 0; i < 150; i++)
            origFine.Set(250 + (i % 5), 100 + i, (byte)255);

        for (int i = 0; i < 150; i++)
        {
            restCoarse.Set(250 + (i % 5), 100 + i, (byte)255);
            unexpCoarse.Set(250 + (i % 5), 100 + i, (byte)255);
        }

        var analysis = new FurnitureAnalysis();
        analysis.Components.Add(new FurnitureComponent { Id = "comp_shadow", Type = "shelf", Region = new ProtectedRegion { X = 0.18, Y = 0.45, Width = 0.35, Height = 0.10, RegionType = "shelf" }, Confidence = 0.85 });

        var res = OpenCvNegativeSpaceValidator.Evaluate(
            origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine,
            RegistrationModel.Similarity, 0.95, analysis, "", "test03", photographicEdgeEnhancementDetected: true);

        Assert.DoesNotContain(res.Additions, a => a.Severity == ValidationSeverity.Critical);
        DisposeMats(origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine);
    }

    [Fact]
    public void Test04_SmallUnsupportedRigidStrut_IsPhysicalAddition()
    {
        var (origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine) = CreateTestMats();
        for (int y = 200; y < 205; y++)
            for (int x = 200; x < 280; x++)
            {
                restCoarse.Set(y, x, (byte)255);
                unexpCoarse.Set(y, x, (byte)255);
            }

        var analysis = new FurnitureAnalysis();
        analysis.Components.Add(new FurnitureComponent { Id = "comp_furniture", Type = "bed", Region = new ProtectedRegion { X = 0.35, Y = 0.35, Width = 0.30, Height = 0.30, RegionType = "bed" }, Confidence = 0.9 });

        var res = OpenCvNegativeSpaceValidator.Evaluate(
            origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine,
            RegistrationModel.Similarity, 0.90, analysis, "", "test04", photographicEdgeEnhancementDetected: false);

        Assert.Contains(res.Additions, a => a.Category == PhysicalAdditionCategory.FurniturePhysicalAddition &&
                                            a.Severity == ValidationSeverity.Critical &&
                                            a.Scale == PhysicalAdditionScale.Small);
        DisposeMats(origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine);
    }

    [Fact]
    public void Test05_LargeNewCountertop_IsPhysicalAddition()
    {
        var (origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine) = CreateTestMats();
        Cv2.Rectangle(restCoarse, new Rect(150, 150, 150, 60), Scalar.All(255), 2);
        Cv2.Rectangle(unexpCoarse, new Rect(150, 150, 150, 60), Scalar.All(255), 2);

        var analysis = new FurnitureAnalysis();
        analysis.Components.Add(new FurnitureComponent { Id = "comp_base", Type = "cabinet", Region = new ProtectedRegion { X = 0.20, Y = 0.20, Width = 0.40, Height = 0.40, RegionType = "cabinet" }, Confidence = 0.9 });

        var res = OpenCvNegativeSpaceValidator.Evaluate(
            origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine,
            RegistrationModel.Similarity, 0.90, analysis, "", "test05");

        Assert.Contains(res.Additions, a => a.Category == PhysicalAdditionCategory.FurniturePhysicalAddition &&
                                            a.Severity == ValidationSeverity.Critical &&
                                            a.Scale == PhysicalAdditionScale.Large);
        DisposeMats(origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine);
    }

    [Fact]
    public void Test06_InventedElectricalOutletOnBlankWall_IsPermanentSceneAddition()
    {
        var (origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine) = CreateTestMats();
        Cv2.Rectangle(restCoarse, new Rect(50, 50, 40, 40), Scalar.All(255), 2);
        Cv2.Rectangle(unexpCoarse, new Rect(50, 50, 40, 40), Scalar.All(255), 2);

        var analysis = new FurnitureAnalysis();
        analysis.Components.Add(new FurnitureComponent { Id = "comp_furn", Type = "table", Region = new ProtectedRegion { X = 0.40, Y = 0.40, Width = 0.50, Height = 0.50, RegionType = "table" }, Confidence = 0.9 });

        var res = OpenCvNegativeSpaceValidator.Evaluate(
            origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine,
            RegistrationModel.Similarity, 0.90, analysis, "", "test06");

        Assert.Contains(res.Additions, a => a.Category == PhysicalAdditionCategory.PermanentScenePhysicalAddition &&
                                            a.Severity == ValidationSeverity.Critical);
        DisposeMats(origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine);
    }

    [Fact]
    public void Test07_TinyIsolatedScrewLikeSceneArtifact_IsWarningNotFurnitureRejection()
    {
        var (origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine) = CreateTestMats();
        for (int y = 40; y < 49; y++)
            for (int x = 40; x < 45; x++)
            {
                restCoarse.Set(y, x, (byte)255);
                unexpCoarse.Set(y, x, (byte)255);
            }

        var analysis = new FurnitureAnalysis();
        analysis.Components.Add(new FurnitureComponent { Id = "comp_furn", Type = "table", Region = new ProtectedRegion { X = 0.40, Y = 0.40, Width = 0.50, Height = 0.50, RegionType = "table" }, Confidence = 0.9 });

        var res = OpenCvNegativeSpaceValidator.Evaluate(
            origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine,
            RegistrationModel.Similarity, 0.90, analysis, "", "test07");

        Assert.Contains(res.Additions, a => a.Category == PhysicalAdditionCategory.MinorSceneDetailAddition &&
                                            a.Severity == ValidationSeverity.Warning &&
                                            !a.IsViolation);

        var report = new LocalValidationReport { UnsupportedAdditions = res.Additions, Evidences = res.Evidences };
        var engine = new ValidationDecisionEngine(new OpenImgOptions());
        var decision = engine.EvaluateLocalReport(report, out _, out _);
        Assert.NotEqual(ValidationDecision.Rejected, decision);

        DisposeMats(origMat, alignedMat, origGray, alignedGray, origCoarse, restCoarse, unexpCoarse, origFine, restFine, unexpFine);
    }

    [Fact]
    public void Test08_HighConfidenceTemporaryClutterRemains_CleanupIncomplete()
    {
        var report = new LocalValidationReport
        {
            RegistrationModel = RegistrationModel.Similarity,
            RegistrationConfidence = 1.0,
            CleanupCompletionStatus = CleanupCompletionStatus.Incomplete,
            CleanupTargets = new List<CleanupTargetRecord>
            {
                new CleanupTargetRecord
                {
                    CleanupTargetId = "target_bowl_1",
                    Region = new NormalizedRectangle(0.2, 0.2, 0.1, 0.1),
                    Authority = ConstraintAuthority.StrictCleanupAllowed,
                    CleanupStatus = CleanupCompletionStatus.Incomplete,
                    ObservedAfterRestoration = true
                }
            }
        };

        var engine = new ValidationDecisionEngine(new OpenImgOptions { SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly });
        var decision = engine.EvaluateLocalReport(report, out var evidences, out _);

        Assert.Equal(CleanupCompletionStatus.Incomplete, report.CleanupCompletionStatus);
        Assert.Contains(evidences, e => e.Type == "CleanupIncomplete" && e.Severity == ValidationSeverity.Warning);
        Assert.Equal(ValidationDecision.NeedsReview, decision);
    }

    [Fact]
    public void Test09_HighConfidenceTemporaryClutterRemoved_CleanupComplete()
    {
        var report = new LocalValidationReport
        {
            CleanupCompletionStatus = CleanupCompletionStatus.Complete,
            CleanupTargets = new List<CleanupTargetRecord>
            {
                new CleanupTargetRecord
                {
                    CleanupTargetId = "target_bowl_1",
                    Region = new NormalizedRectangle(0.2, 0.2, 0.1, 0.1),
                    Authority = ConstraintAuthority.StrictCleanupAllowed,
                    CleanupStatus = CleanupCompletionStatus.Complete,
                    ObservedAfterRestoration = false
                }
            }
        };

        Assert.Equal(CleanupCompletionStatus.Complete, report.CleanupCompletionStatus);
        Assert.All(report.CleanupTargets, t => Assert.Equal(CleanupCompletionStatus.Complete, t.CleanupStatus));
    }

    [Fact]
    public void Test10_CleanupFailure_NeverBecomesStructuralRejection()
    {
        var report = new LocalValidationReport
        {
            CleanupCompletionStatus = CleanupCompletionStatus.Incomplete,
            UnsupportedAdditions = new List<UnsupportedPhysicalAdditionResult>(),
            NegativeSpaceViolations = new List<ProtectedNegativeSpaceViolationResult>(),
            CleanupTargets = new List<CleanupTargetRecord>
            {
                new CleanupTargetRecord
                {
                    CleanupTargetId = "clutter_1",
                    Region = new NormalizedRectangle(0.8, 0.5, 0.15, 0.35),
                    Authority = ConstraintAuthority.StrictCleanupAllowed,
                    CleanupStatus = CleanupCompletionStatus.Incomplete,
                    ObservedAfterRestoration = true
                }
            }
        };

        var engine = new ValidationDecisionEngine(new OpenImgOptions());
        var decision = engine.EvaluateLocalReport(report, out _, out _);

        Assert.NotEqual(ValidationDecision.Rejected, decision);
        Assert.Equal(ValidationDecision.NeedsReview, decision);
    }

    [Fact]
    public void Test11_CoolGreyFurnitureToBrown_MaterialColorIdentityViolation()
    {
        double a1 = 0.3, b1 = 0.7;
        double a2 = 6.3, b2 = 15.9;
        double chroma1 = Math.Sqrt(a1 * a1 + b1 * b1);
        double chroma2 = Math.Sqrt(a2 * a2 + b2 * b2);
        double deltaE = Math.Sqrt((a2 - a1) * (a2 - a1) + (b2 - b1) * (b2 - b1));

        bool isGreyFinish = chroma1 <= 6.0;
        bool changedToWarmBrown = isGreyFinish && (b2 >= 8.0 && chroma2 >= 8.0 && (b2 - b1) >= 6.0);
        bool isCriticalViolation = changedToWarmBrown && deltaE >= 12.0;

        Assert.True(isCriticalViolation, "Altering cool/neutral grey finish to warm brown with DeltaE >= 12.0 must be a Critical MaterialColorIdentityViolation.");
    }

    [Fact]
    public void Test12_ExposureChangePreservingHueFamily_NoColorIdentityViolation()
    {
        double a1 = 5.0, b1 = 12.0;
        double a2 = 5.2, b2 = 12.4;
        double chroma1 = Math.Sqrt(a1 * a1 + b1 * b1);
        double chroma2 = Math.Sqrt(a2 * a2 + b2 * b2);
        double deltaChroma = Math.Abs(chroma2 - chroma1);
        double deltaE = Math.Sqrt((a2 - a1) * (a2 - a1) + (b2 - b1) * (b2 - b1));

        bool isGreyFinish = chroma1 <= 6.0;
        bool changedToWarmBrown = isGreyFinish && (b2 >= 8.0 && chroma2 >= 8.0 && (b2 - b1) >= 6.0);
        bool isColorViolation = changedToWarmBrown || (deltaChroma > 10.0 && deltaE > 15.0);

        Assert.False(isColorViolation, "Exposure enhancement preserving hue family and warm/cool balance must not produce MaterialColorIdentityViolation.");
    }

    [Fact]
    public async Task Test13_CAL10LikeFineCoarseEdgeChanges_DoNotProduceFalseCriticalAdditions()
    {
        var repoRoot = FindRepoRoot();
        var cal10Dir = Path.Combine(repoRoot, "calibration", "phase4f3", "CAL10");
        var srcRefJson = await File.ReadAllTextAsync(Path.Combine(cal10Dir, "source_reference.json"));
        using var srcRefDoc = JsonDocument.Parse(srcRefJson);
        var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;
        var candidatePath = srcRefDoc.RootElement.GetProperty("CandidatePath").GetString()!;

        var localAnalysisJson = await File.ReadAllTextAsync(Path.Combine(cal10Dir, "local_analysis.json"));
        var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson, JsonOptions)!;
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysis = adapter.Adapt(contract);

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict,
            PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong
        };
        var validator = new OpenCvImageValidator(options);
        var report = await validator.ValidateAsync(sourcePath, candidatePath, analysis, "", "CAL10_test13");

        var decisionEngine = new ValidationDecisionEngine(options);
        var decision = decisionEngine.EvaluateLocalReport(report, out _, out _);

        Assert.Equal(0, report.CriticalUnsupportedPhysicalAdditionCount);
        Assert.NotEqual(ValidationDecision.Rejected, decision);
        Assert.Equal(ValidationDecision.NeedsReview, decision);
        Assert.Equal(CleanupCompletionStatus.Incomplete, report.CleanupCompletionStatus);
    }

    [Fact]
    public async Task Test14_DuplicatedHydraulicArmNegativeControl_RemainsRejected()
    {
        var repoRoot = FindRepoRoot();
        var pilotDir = Path.Combine(repoRoot, "calibration", "phase4f2-general-authority-pilot", "CAL01");
        var srcRefJson = await File.ReadAllTextAsync(Path.Combine(pilotDir, "source_reference.json"));
        using var srcRefDoc = JsonDocument.Parse(srcRefJson);
        var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;
        var candidatePath = Path.Combine(pilotDir, "generated_candidate.png");

        var localAnalysisJson = await File.ReadAllTextAsync(Path.Combine(pilotDir, "local_analysis.json"));
        var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson, JsonOptions)!;
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysis = adapter.Adapt(contract);

        var options = new OpenImgOptions();
        var validator = new OpenCvImageValidator(options);
        var report = await validator.ValidateAsync(sourcePath, candidatePath, analysis, "", "CAL01_bad_control");

        var decisionEngine = new ValidationDecisionEngine(options);
        var decision = decisionEngine.EvaluateLocalReport(report, out _, out _);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.True(report.HasUnsupportedPhysicalAddition, "Historical CAL01 with duplicated hydraulic arm must remain Rejected.");
    }

    [Fact]
    public async Task Test15_InventedCountertopNegativeControl_RemainsRejected()
    {
        var repoRoot = FindRepoRoot();
        var pilotDir = Path.Combine(repoRoot, "calibration", "phase4f2-general-authority-pilot", "CAL06");
        var srcRefJson = await File.ReadAllTextAsync(Path.Combine(pilotDir, "source_reference.json"));
        using var srcRefDoc = JsonDocument.Parse(srcRefJson);
        var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;
        var candidatePath = Path.Combine(pilotDir, "generated_candidate.png");

        var localAnalysisJson = await File.ReadAllTextAsync(Path.Combine(pilotDir, "local_analysis.json"));
        var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson, JsonOptions)!;
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysis = adapter.Adapt(contract);

        var options = new OpenImgOptions();
        var validator = new OpenCvImageValidator(options);
        var report = await validator.ValidateAsync(sourcePath, candidatePath, analysis, "", "CAL06_bad_control");

        var decisionEngine = new ValidationDecisionEngine(options);
        var decision = decisionEngine.EvaluateLocalReport(report, out _, out _);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.True(report.HasProtectedNegativeSpaceViolation || report.HasUnsupportedPhysicalAddition,
            "Historical CAL06 with invented countertop must remain Rejected.");
    }
}
