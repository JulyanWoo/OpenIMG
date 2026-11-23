using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using OpenCvSharp;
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

[Trait("Category", TestCategories.Calibration)]
public class Phase4F3PreflightTests
{
    private readonly ITestOutputHelper _output;

    public Phase4F3PreflightTests(ITestOutputHelper output)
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
    public async Task PreflightService_AllHistoricalCasesPassGate()
    {
        var repoRoot = FindRepoRoot();
        var options = new OpenImgOptions();
        var validator = new OpenCvImageValidator(options);
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var decisionEngine = new ValidationDecisionEngine(options);
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<Phase4F3PreflightService>.Instance;

        var service = new Phase4F3PreflightService(validator, adapter, decisionEngine, options, logger);
        var preflightDir = Path.Combine(TestArtifactWorkspace.Create("phase4f3-preflight"), "preflight");
        var result = await service.ExecutePreflightAsync(repoRoot, artifactOutputDirectory: preflightDir);

        foreach (var item in result.Items.Values)
        {
            _output.WriteLine($"[{item.CalibrationId}] Decision={item.Decision}, HasAddition={item.HasUnsupportedPhysicalAddition}, HasNegSpaceViol={item.HasProtectedNegativeSpaceViolation}, Gate={item.PassedGate}, Note={item.GateNote}");
        }

        Assert.True(result.Cal01Blocked, $"CAL01 must be blocked: {result.Items["CAL01"].GateNote}");
        Assert.True(result.Cal06Blocked, $"CAL06 must be blocked: {result.Items["CAL06"].GateNote}");
        Assert.True(result.Cal05Separated, $"CAL05 must have cleanup tracked separately: {result.Items["CAL05"].GateNote}");
        Assert.True(result.Cal07Valid, $"CAL07 must remain valid: {result.Items["CAL07"].GateNote}");
        Assert.True(result.Cal08Valid, $"CAL08 must remain valid: {result.Items["CAL08"].GateNote}");
        Assert.True(result.ReadyForMicroPilot, "Pre-live gate must be ReadyForMicroPilot=true.");
    }


    [Fact]
    public async Task Verify_FrozenPositiveRegressions_NoFalseStructuralFailures()
    {
        var repoRoot = FindRepoRoot();
        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict,
            PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong
        };
        var validator = new OpenCvImageValidator(options);
        var adapter = new LocalToFurnitureAnalysisAdapter();

        // Frozen positive regressions: CAL02, CAL03, CAL04, CAL09
        var frozenTargets = new[] { "CAL02", "CAL03", "CAL04", "CAL09" };
        foreach (var calId in frozenTargets)
        {
            var pilotDir = Path.Combine(repoRoot, "calibration", "phase4f2-general-authority-pilot", calId);
            var srcRefPath = Path.Combine(pilotDir, "source_reference.json");
            var localAnalysisPath = Path.Combine(pilotDir, "local_analysis.json");
            var candidatePath = Path.Combine(pilotDir, "generated_candidate.png");

            if (!File.Exists(candidatePath)) continue;

            var srcRefJson = await File.ReadAllTextAsync(srcRefPath);
            using var srcRefDoc = JsonDocument.Parse(srcRefJson);
            var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;

            var localAnalysisJson = await File.ReadAllTextAsync(localAnalysisPath);
            var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson)!;
            var analysis = adapter.Adapt(contract);

            var report = await validator.ValidateAsync(sourcePath, candidatePath, analysis, "", calId);

            _output.WriteLine($"[FROZEN {calId}] HasNegSpaceViol={report.HasProtectedNegativeSpaceViolation}, CriticalAdditions={report.UnsupportedAdditions.Count(a => a.Severity == ValidationSeverity.Critical)}, PhotoEdgeGain={report.PhotographicEdgeEnhancementDetected}, SharpGain={report.SharpnessGain:F2}");
            foreach (var a in report.UnsupportedAdditions)
            {
                _output.WriteLine($"   Add: {a.AdditionId}, Sev={a.Severity}, Area={a.CoherentEdgePixels}, Reg=[{a.Region.X:F2},{a.Region.Y:F2},{a.Region.Width:F2},{a.Region.Height:F2}], Ev={a.SourceSupportEvidence}");
            }


            Assert.False(report.HasProtectedNegativeSpaceViolation, $"{calId} must NOT have false protected negative space violation.");
            Assert.DoesNotContain(report.UnsupportedAdditions, a => a.Severity == ValidationSeverity.Critical && a.IsViolation);
        }
    }


    [Fact]
    public async Task Diagnose_CAL01_Detail()
    {
        var repoRoot = FindRepoRoot();
        var calId = "CAL01";
        var pilotDir = Path.Combine(repoRoot, "calibration", "phase4f2-general-authority-pilot", calId);
        var srcRefPath = Path.Combine(pilotDir, "source_reference.json");
        var localAnalysisPath = Path.Combine(pilotDir, "local_analysis.json");
        var candidatePath = Path.Combine(pilotDir, "generated_candidate.png");

        var srcRefJson = await File.ReadAllTextAsync(srcRefPath);
        using var srcRefDoc = JsonDocument.Parse(srcRefJson);
        var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;

        var localAnalysisJson = await File.ReadAllTextAsync(localAnalysisPath);
        var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson)!;
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysis = adapter.Adapt(contract);

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict,
            PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong
        };
        var validator = new OpenCvImageValidator(options);
        var diagnosticsRoot = TestArtifactWorkspace.Create("phase4f3-cal01-diagnostic");
        var report = await validator.ValidateAsync(sourcePath, candidatePath, analysis, diagnosticsRoot, calId);

        _output.WriteLine($"CAL01 RegModel: {report.RegistrationModel}, Conf: {report.RegistrationConfidence:F3}");
        _output.WriteLine($"LargestCluster: {report.LargestUnexpectedEdgeClusterPixels}, Clusters: {report.UnexpectedEdgeClusterCount}");
        _output.WriteLine($"UnsupportedAdditions in report: {report.UnsupportedAdditions.Count}");
        foreach (var add in report.UnsupportedAdditions)
        {
            _output.WriteLine($"CAL01 Add: {add.AdditionId}, Area: {add.CoherentEdgePixels}, Reg: [{add.Region.X:F2},{add.Region.Y:F2},{add.Region.Width:F2},{add.Region.Height:F2}], Scale: {add.Scale}, Ev: {add.SourceSupportEvidence}");
        }

        var decisionEngine = new ValidationDecisionEngine(options);
        var decision = decisionEngine.EvaluateLocalReport(report, out var evs, out var exp);
        _output.WriteLine($"CAL01 Decision: {decision}");
        _output.WriteLine($"CAL01 Reasons: {string.Join("; ", exp.PrimaryDecisionReasons)}");
        _output.WriteLine($"CAL01 Warnings: {string.Join("; ", exp.SupportingWarnings)}");

        // Now inspect the unexpected edge map from diagnostics
        var unexpPath = Path.Combine(diagnosticsRoot, "CAL01__unexpected_edges.png");
        var origEdgesPath = Path.Combine(diagnosticsRoot, "CAL01__edges_orig.png");
        if (File.Exists(unexpPath) && File.Exists(origEdgesPath))
        {
            using var unexp = Cv2.ImRead(unexpPath, ImreadModes.Grayscale);
            using var origEdges = Cv2.ImRead(origEdgesPath, ImreadModes.Grayscale);

            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();
            int n = Cv2.ConnectedComponentsWithStats(unexp, labels, stats, centroids, PixelConnectivity.Connectivity8);

            for (int i = 1; i < n; i++)
            {
                int a = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
                if (a >= 25)
                {
                    int l = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
                    int t = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
                    int w = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
                    int h = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);

                    var rect = new Rect(Math.Max(0, l - 8), Math.Max(0, t - 8), Math.Min(unexp.Width - l, w + 16), Math.Min(unexp.Height - t, h + 16));
                    using var origRoi = new Mat(origEdges, rect);
                    int origC = Cv2.CountNonZero(origRoi);

                    var medEdgesPath = Path.Combine(diagnosticsRoot, "CAL01__edges_rest.png");
                    // Check orig fine edges
                    using var origGrayMat = Cv2.ImRead(sourcePath, ImreadModes.Grayscale);
                    using var origResized = new Mat();
                    Cv2.Resize(origGrayMat, origResized, unexp.Size());
                    using var origFine = new Mat();
                    Cv2.Canny(origResized, origFine, 40, 120);
                    using var origFineRoi = new Mat(origFine, rect);
                    int origF = Cv2.CountNonZero(origFineRoi);

                    double aspect = Math.Max((double)w / Math.Max(1, h), (double)h / Math.Max(1, w));
                    double coarseDens = (double)origC / (rect.Width * rect.Height);
                    double fineDens = (double)origF / (rect.Width * rect.Height);

                    _output.WriteLine($"Actual Clust {i}: area={a}, bbox=[{l},{t},{w},{h}], aspect={aspect:F1}, origCoarse={origC}, origFine={origF}, fineDens={fineDens:F4}");


                    var normRect = new NormalizedRectangle((double)l / unexp.Width, (double)t / unexp.Height, (double)w / unexp.Width, (double)h / unexp.Height).Clamp();
                    bool overlapsRemovable = analysis.SceneObjects.Any(s =>
                        s.Precedence == RegionPrecedence.RemovableScene &&
                        s.Region != null &&
                        normRect.CalculateIoU(NormalizedRectangle.FromProtectedRegion(s.Region)) > 0.10);
                    _output.WriteLine($"   Clust {i} overlapsRemovable: {overlapsRemovable}");
                    var matchingComp = analysis.Components.FirstOrDefault(c => c.Region != null && normRect.CalculateIoU(NormalizedRectangle.FromProtectedRegion(c.Region!)) > 0.15);
                    if (matchingComp != null && matchingComp.Region != null)
                    {
                        _output.WriteLine($"   Clust {i} matched existing component: {matchingComp.Id}, IoU={normRect.CalculateIoU(NormalizedRectangle.FromProtectedRegion(matchingComp.Region)):F3}");
                    }
                }
            }
        }

        // Also check CAL06 registration inliers
        var cal06Dir = Path.Combine(repoRoot, "calibration", "phase4f2-general-authority-pilot", "CAL06");
        var cal06SrcRef = await File.ReadAllTextAsync(Path.Combine(cal06Dir, "source_reference.json"));
        using var cal06Doc = JsonDocument.Parse(cal06SrcRef);
        var cal06Source = cal06Doc.RootElement.GetProperty("SourcePath").GetString()!;
        var cal06Candidate = Path.Combine(cal06Dir, "generated_candidate.png");

        using var c6OrigRaw = Cv2.ImRead(cal06Source);
        using var c6RestRaw = Cv2.ImRead(cal06Candidate);
        using var c6Orig = new Mat();
        using var c6Rest = new Mat();
        Cv2.Resize(c6OrigRaw, c6Orig, new Size(1024, 768));
        Cv2.Resize(c6RestRaw, c6Rest, new Size(1024, 768));

        using var orb = ORB.Create(2000);
        using var kpOrig = new Mat();
        using var kpRest = new Mat();
        using var dOrig = new Mat();
        using var dRest = new Mat();
        orb.DetectAndCompute(c6Orig, null, out var kptsO, dOrig);
        orb.DetectAndCompute(c6Rest, null, out var kptsR, dRest);

        using var matcher = new BFMatcher(NormTypes.Hamming, crossCheck: true);
        var matches = matcher.Match(dOrig, dRest);
        var good = matches.OrderBy(m => m.Distance).Take(Math.Min(200, matches.Length)).ToArray();
        var ptsO = good.Select(m => kptsO[m.QueryIdx].Pt).ToArray();
        var ptsR = good.Select(m => kptsR[m.TrainIdx].Pt).ToArray();

        using var inlSim = new Mat();
        using var sim = Cv2.EstimateAffinePartial2D(InputArray.Create(ptsR), InputArray.Create(ptsO), inlSim, RobustEstimationAlgorithms.RANSAC, 4.0);
        _output.WriteLine($"CAL06 Sim inliers: {Cv2.CountNonZero(inlSim)}/{good.Length} ({(double)Cv2.CountNonZero(inlSim)/good.Length:P1})");

        using var inlAff = new Mat();
        using var aff = Cv2.EstimateAffine2D(InputArray.Create(ptsR), InputArray.Create(ptsO), inlAff, RobustEstimationAlgorithms.RANSAC, 5.0);
        _output.WriteLine($"CAL06 Aff inliers: {Cv2.CountNonZero(inlAff)}/{good.Length} ({(double)Cv2.CountNonZero(inlAff)/good.Length:P1})");

        using var inlH = new Mat();
        using var hMat = Cv2.FindHomography(InputArray.Create(ptsR), InputArray.Create(ptsO), HomographyMethods.Ransac, 5.0, inlH);
        var hInl = Cv2.CountNonZero(inlH);
        _output.WriteLine($"CAL06 Homography inliers: {hInl}/{good.Length} ({(double)hInl/good.Length:P1})");

        if (hMat != null && !hMat.Empty())
        {
            using var aligned = new Mat();
            Cv2.WarpPerspective(c6Rest, aligned, hMat, c6Orig.Size());

            using var grayO = new Mat();
            using var grayA = new Mat();
            Cv2.CvtColor(c6Orig, grayO, ColorConversionCodes.BGR2GRAY);
            Cv2.CvtColor(aligned, grayA, ColorConversionCodes.BGR2GRAY);

            var lowerRect = new Rect(50, 450, 900, 280);
            using var roiA = new Mat(grayA, lowerRect);
            using var edgesA = new Mat();
            Cv2.Canny(roiA, edgesA, 70, 160);
            var edgesInLower = Cv2.CountNonZero(edgesA);

            using var roiO = new Mat(grayO, lowerRect);
            using var edgesO = new Mat();
            Cv2.Canny(roiO, edgesO, 70, 160);
            var edgesInLowerOrig = Cv2.CountNonZero(edgesO);

            _output.WriteLine($"CAL06 Lower space candidate coarse edges: {edgesInLower} vs Orig coarse edges: {edgesInLowerOrig}");
        }
    }

    [Fact]
    public async Task Diagnose_CAL08_Detail()
    {
        var repoRoot = FindRepoRoot();
        var calId = "CAL08";
        var pilotDir = Path.Combine(repoRoot, "calibration", "phase4f2-general-authority-pilot", calId);
        var srcRefJson = await File.ReadAllTextAsync(Path.Combine(pilotDir, "source_reference.json"));
        using var srcRefDoc = JsonDocument.Parse(srcRefJson);
        var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;
        var candidatePath = Path.Combine(pilotDir, "generated_candidate.png");

        var localAnalysisJson = await File.ReadAllTextAsync(Path.Combine(pilotDir, "local_analysis.json"));
        var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson)!;
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysis = adapter.Adapt(contract);

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict,
            PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong
        };
        var validator = new OpenCvImageValidator(options);
        var report = await validator.ValidateAsync(sourcePath, candidatePath, analysis, "", calId);

        _output.WriteLine($"CAL08 RegModel: {report.RegistrationModel}, Conf: {report.RegistrationConfidence:F3}");
        _output.WriteLine($"UnsupportedAdditions in report: {report.UnsupportedAdditions.Count}");
        foreach (var add in report.UnsupportedAdditions)
        {
            _output.WriteLine($"Add: {add.AdditionId}, Area: {add.CoherentEdgePixels}, Reg: [{add.Region.X:F2},{add.Region.Y:F2},{add.Region.Width:F2},{add.Region.Height:F2}], Scale: {add.Scale}, Ev: {add.SourceSupportEvidence}");
        }
    }

    [Fact]
    public async Task Diagnose_CAL05_Detail()
    {
        var repoRoot = FindRepoRoot();
        var calId = "CAL05";
        var pilotDir = Path.Combine(repoRoot, "calibration", "phase4f2-general-authority-pilot", calId);
        var srcRefPath = Path.Combine(pilotDir, "source_reference.json");
        var localAnalysisPath = Path.Combine(pilotDir, "local_analysis.json");
        var candidatePath = Path.Combine(pilotDir, "generated_candidate.png");

        var srcRefJson = await File.ReadAllTextAsync(srcRefPath);
        using var srcRefDoc = JsonDocument.Parse(srcRefJson);
        var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;

        var localAnalysisJson = await File.ReadAllTextAsync(localAnalysisPath);
        var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson)!;
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var analysis = adapter.Adapt(contract);

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict,
            PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong
        };
        var validator = new OpenCvImageValidator(options);
        var report = await validator.ValidateAsync(sourcePath, candidatePath, analysis, "", calId);

        _output.WriteLine($"CAL05 RegModel: {report.RegistrationModel}, Conf: {report.RegistrationConfidence:F3}");
        _output.WriteLine($"Exposure: Before={report.ExposureBefore:F1}, After={report.ExposureAfter:F1}, Shift={report.ExposureShift:F1}");
        _output.WriteLine($"Contrast: LocalGain={report.ContrastGain:F2}, DynRangeGain={report.DynamicRangeGain:F2}");
        _output.WriteLine($"SharpnessGain={report.SharpnessGain:F2}, HazeRed={report.HazeReduction:F1}");
        _output.WriteLine($"PhotographicEdgeEnhancementDetected={report.PhotographicEdgeEnhancementDetected}");

        _output.WriteLine($"UnsupportedAdditions in report: {report.UnsupportedAdditions.Count}");
        foreach (var add in report.UnsupportedAdditions)
        {
            _output.WriteLine($"Add: {add.AdditionId}, Area: {add.CoherentEdgePixels}, Reg: [{add.Region.X:F3},{add.Region.Y:F3},{add.Region.Width:F3},{add.Region.Height:F3}], Scale: {add.Scale}, Ev: {add.SourceSupportEvidence}");
            foreach (var comp in analysis.Components)
            {
                var iou = add.Region.CalculateIoU(NormalizedRectangle.FromProtectedRegion(comp.Region!));
                var ios = add.Region.IntersectionOverSelf(NormalizedRectangle.FromProtectedRegion(comp.Region!));
                if (iou > 0.05 || ios > 0.10)
                    _output.WriteLine($"   overlaps comp {comp.Id} ({comp.Type}): IoU={iou:F3}, IoS={ios:F3}");
            }
        }





        var unexpPath = Path.Combine(repoRoot, "calibration", "phase4f3", "preflight", "diagnostics", "CAL05", "CAL05__unexpected_edges.png");
        var origEdgesPath = Path.Combine(repoRoot, "calibration", "phase4f3", "preflight", "diagnostics", "CAL05", "CAL05__edges_orig.png");
        if (File.Exists(unexpPath) && File.Exists(origEdgesPath))
        {
            using var unexp = Cv2.ImRead(unexpPath, ImreadModes.Grayscale);
            using var origEdges = Cv2.ImRead(origEdgesPath, ImreadModes.Grayscale);

            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();
            int n = Cv2.ConnectedComponentsWithStats(unexp, labels, stats, centroids, PixelConnectivity.Connectivity8);

            for (int i = 1; i < n; i++)
            {
                int a = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
                if (a >= 25)
                {
                    int l = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
                    int t = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
                    int w = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
                    int h = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);

                    var rect = new Rect(Math.Max(0, l - 8), Math.Max(0, t - 8), Math.Min(unexp.Width - l, w + 16), Math.Min(unexp.Height - t, h + 16));
                    using var origRoi = new Mat(origEdges, rect);
                    int origC = Cv2.CountNonZero(origRoi);
                    double aspect = Math.Max((double)w / Math.Max(1, h), (double)h / Math.Max(1, w));
                    double coarseDens = (double)origC / (rect.Width * rect.Height);

                    _output.WriteLine($"Clust {i}: area={a}, bbox=[{l},{t},{w},{h}], aspect={aspect:F1}, origCoarse={origC}, dens={coarseDens:F4}");
                }
            }
        }
    }
}

