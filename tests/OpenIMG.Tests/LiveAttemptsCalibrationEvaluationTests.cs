using System.IO;
using System.Text.Json;
using OpenCvSharp;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Parsing;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;
using Xunit.Abstractions;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.LegacyLiveGemini)]
public class LiveAttemptsCalibrationEvaluationTests
{
    private readonly ITestOutputHelper _output;
    private readonly OpenCvImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;

    public LiveAttemptsCalibrationEvaluationTests(ITestOutputHelper output)
    {
        _output = output;
        var options = new OpenImgOptions();
        _validator = new OpenCvImageValidator(options);
        _decisionEngine = new ValidationDecisionEngine(options);
    }

    [Fact]
    public async Task ReEvaluateFirstLiveRunAttempts()
    {
        if (!LiveArchiveInspectionIsEnabled())
            return;

        var origPath = @"E:\IMAGENES TEST\20170521_151003.jpg";
        var v1Path = @"C:\Users\JULI-HERMOSO\Pictures\OpenIMG_Output\Failed\20170521_151003__openimg_v1.jpg";
        var v2Path = @"C:\Users\JULI-HERMOSO\Pictures\OpenIMG_Output\Failed\20170521_151003__openimg_v2.jpg";
        var analysisPath = @"C:\Users\JULI-HERMOSO\Pictures\OpenIMG_Output\Metadata\20170521_151003__analysis.json";
        var diagDir = @"C:\Users\JULI-HERMOSO\Pictures\OpenIMG_Output\Diagnostics";

        if (!File.Exists(origPath) || !File.Exists(v1Path) || !File.Exists(v2Path))
        {
            _output.WriteLine("First live run files not found on this machine, skipping live re-evaluation test.");
            return;
        }

        FurnitureAnalysis analysis = new();
        if (File.Exists(analysisPath))
        {
            var json = await File.ReadAllTextAsync(analysisPath);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("rawGeminiResponse", out var rawResp))
            {
                var rawStr = rawResp.GetString() ?? "";
                _output.WriteLine($"Found rawGeminiResponse (length {rawStr.Length})! Parsing with FurnitureAnalysisParser...");
                analysis = FurnitureAnalysisParser.Parse(rawStr);
            }
            else if (doc.RootElement.TryGetProperty("parsedAnalysis", out var parsedObj))
            {
                _output.WriteLine("Found parsedAnalysis! Parsing raw text...");
                analysis = FurnitureAnalysisParser.Parse(parsedObj.GetRawText());
            }
            _output.WriteLine($"Loaded Analysis JSON: {analysis.Components.Count} components, {analysis.ProtectedRegions.Count} protected regions.");
            foreach (var comp in analysis.Components)
            {
                _output.WriteLine($"  Found Comp in Analysis: {comp.Id} ({comp.Type}), HasRegion={(comp.Region != null)}");
            }
        }

        _output.WriteLine("=== RE-EVALUATING ATTEMPT 1 ===");
        var report1 = await _validator.ValidateAsync(origPath, v1Path, analysis, diagDir, "20170521_151003__openimg_v1_reeval");
        var decision1 = _decisionEngine.EvaluateLocalReport(report1, out var evidences1);
        _output.WriteLine($"Attempt 1 Decision: {decision1}");
        _output.WriteLine($"  RegistrationModel: {report1.RegistrationModel} ({report1.RegistrationConfidence:P1})");
        _output.WriteLine($"  SSIM: {report1.StructuralSimilarity:F4}");
        _output.WriteLine($"  Silhouette: {report1.SilhouetteSimilarity:F4}");
        _output.WriteLine($"  EdgeF1: {report1.EdgeF1:F4} (Coarse={report1.CoarseEdgeF1:F4}, Med={report1.MediumEdgeF1:F4})");
        _output.WriteLine($"  EdgePrecision: {report1.EdgePrecision:F4}, EdgeRecall: {report1.EdgeRecall:F4}");
        _output.WriteLine($"  MeanEdgeDistance: {report1.MeanEdgeDistance:F2} px");
        _output.WriteLine($"  UnexpectedEdgeRatio: {report1.UnexpectedEdgeRatio:F4}, MissingEdgeRatio: {report1.MissingEdgeRatio:F4}");
        _output.WriteLine($"  CoarseUnexpectedEdgeRatio: {report1.CoarseUnexpectedEdgeRatio:F4}, MediumUnexpectedEdgeRatio: {report1.MediumUnexpectedEdgeRatio:F4}");
        _output.WriteLine($"  UnexpectedEdgeClusterCount: {report1.UnexpectedEdgeClusterCount}");
        _output.WriteLine($"  LargestUnexpectedEdgeClusterPixels: {report1.LargestUnexpectedEdgeClusterPixels} ({report1.LargestUnexpectedEdgeClusterRatio:P2})");
        _output.WriteLine($"  NormColorDiff: {report1.NormalizedColorDistributionDifference:F4}");
        _output.WriteLine($"  ChangedArea: {report1.ChangedAreaPercentage:P2}");
        _output.WriteLine($"  LargestRegion: {report1.LargestChangedRegionPercentage:P2}");
        _output.WriteLine($"  ProtectedAreaChanged: {report1.ProtectedAreaChangedPercentage:P2}");
        _output.WriteLine("  -- Component Results (v1) --");
        foreach (var comp in report1.ComponentResults)
        {
            _output.WriteLine($"    [{comp.ComponentId} ({comp.ComponentType})] Hint={comp.DecisionHint}, SSIM={comp.StructuralSimilarity:F3}, EdgePrec={comp.EdgePrecision:F3}, EdgeRec={comp.EdgeRecall:F3}, UnexpRatio={comp.UnexpectedEdgeRatio:F3}, Clusters={comp.UnexpectedEdgeClusterCount} (MaxPx={comp.LargestUnexpectedEdgeClusterPixels})");
        }
        _output.WriteLine("  -- Evidences (v1) --");
        foreach (var ev in evidences1)
        {
            _output.WriteLine($"    [{ev.Severity}] {ev.Type}: {ev.Message}");
        }

        _output.WriteLine("\n=== RE-EVALUATING ATTEMPT 2 ===");
        var report2 = await _validator.ValidateAsync(origPath, v2Path, analysis, diagDir, "20170521_151003__openimg_v2_reeval");
        var decision2 = _decisionEngine.EvaluateLocalReport(report2, out var evidences2);
        _output.WriteLine($"Attempt 2 Decision: {decision2}");
        _output.WriteLine($"  RegistrationModel: {report2.RegistrationModel} ({report2.RegistrationConfidence:P1})");
        _output.WriteLine($"  SSIM: {report2.StructuralSimilarity:F4}");
        _output.WriteLine($"  Silhouette: {report2.SilhouetteSimilarity:F4}");
        _output.WriteLine($"  EdgeF1: {report2.EdgeF1:F4} (Coarse={report2.CoarseEdgeF1:F4}, Med={report2.MediumEdgeF1:F4})");
        _output.WriteLine($"  EdgePrecision: {report2.EdgePrecision:F4}, EdgeRecall: {report2.EdgeRecall:F4}");
        _output.WriteLine($"  MeanEdgeDistance: {report2.MeanEdgeDistance:F2} px");
        _output.WriteLine($"  UnexpectedEdgeRatio: {report2.UnexpectedEdgeRatio:F4}, MissingEdgeRatio: {report2.MissingEdgeRatio:F4}");
        _output.WriteLine($"  CoarseUnexpectedEdgeRatio: {report2.CoarseUnexpectedEdgeRatio:F4}, MediumUnexpectedEdgeRatio: {report2.MediumUnexpectedEdgeRatio:F4}");
        _output.WriteLine($"  UnexpectedEdgeClusterCount: {report2.UnexpectedEdgeClusterCount}");
        _output.WriteLine($"  LargestUnexpectedEdgeClusterPixels: {report2.LargestUnexpectedEdgeClusterPixels} ({report2.LargestUnexpectedEdgeClusterRatio:P2})");
        _output.WriteLine($"  NormColorDiff: {report2.NormalizedColorDistributionDifference:F4}");
        _output.WriteLine($"  ChangedArea: {report2.ChangedAreaPercentage:P2}");
        _output.WriteLine($"  LargestRegion: {report2.LargestChangedRegionPercentage:P2}");
        _output.WriteLine($"  ProtectedAreaChanged: {report2.ProtectedAreaChangedPercentage:P2}");
        _output.WriteLine("  -- Component Results (v2) --");
        foreach (var comp in report2.ComponentResults)
        {
            _output.WriteLine($"    [{comp.ComponentId} ({comp.ComponentType})] Hint={comp.DecisionHint}, SSIM={comp.StructuralSimilarity:F3}, EdgePrec={comp.EdgePrecision:F3}, EdgeRec={comp.EdgeRecall:F3}, UnexpRatio={comp.UnexpectedEdgeRatio:F3}, Clusters={comp.UnexpectedEdgeClusterCount} (MaxPx={comp.LargestUnexpectedEdgeClusterPixels})");
        }
        _output.WriteLine("  -- Evidences (v2) --");
        foreach (var ev in evidences2)
        {
            _output.WriteLine($"    [{ev.Severity}] {ev.Type}: {ev.Message}");
        }

        Assert.True(report1.EdgeF1 > 0.60, $"Attempt 1 Edge F1 was {report1.EdgeF1}");
        Assert.True(report2.EdgeF1 > 0.60, $"Attempt 2 Edge F1 was {report2.EdgeF1}");
    }

    [Fact]
    public void InspectImageOrientation()
    {
        if (!LiveArchiveInspectionIsEnabled())
            return;

        var origPath = @"E:\IMAGENES TEST\20170521_151003.jpg";
        if (!File.Exists(origPath)) return;

        using var mat = Cv2.ImRead(origPath, ImreadModes.Color);
        _output.WriteLine($"OpenCV decoded dimensions: {mat.Width} x {mat.Height}");

        using var stream = File.OpenRead(origPath);
        var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(stream, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        _output.WriteLine($"WPF BitmapFrame dimensions: {frame.PixelWidth} x {frame.PixelHeight}");

        if (frame.Metadata is System.Windows.Media.Imaging.BitmapMetadata meta)
        {
            if (meta.ContainsQuery("/app1/ifd/{ushort=274}"))
            {
                var val = meta.GetQuery("/app1/ifd/{ushort=274}");
                _output.WriteLine($"WPF EXIF Orientation Tag: {val} (Type: {val?.GetType().Name})");
            }
            else
            {
                _output.WriteLine("WPF EXIF Orientation Tag query not found.");
            }
        }
    }

    [Fact]
    public void InspectCandidateImages()
    {
        if (!LiveArchiveInspectionIsEnabled())
            return;

        var dir = @"E:\IMAGENES TEST";
        if (!Directory.Exists(dir)) return;

        var files = Directory.GetFiles(dir, "*.jpg")
            .Where(f => !f.Contains("-1.jpg") && !f.Contains("(0).jpg"))
            .OrderBy(f => f)
            .ToList();

        _output.WriteLine($"Analyzing {files.Count} distinct candidate images...");

        foreach (var file in files)
        {
            try
            {
                using var mat = Cv2.ImRead(file, ImreadModes.Color);
                if (mat.Empty()) continue;

                // Compute Laplacian variance (sharpness/blur)
                using var gray = new Mat();
                Cv2.CvtColor(mat, gray, ColorConversionCodes.BGR2GRAY);
                using var lap = new Mat();
                Cv2.Laplacian(gray, lap, MatType.CV_64F);
                Cv2.MeanStdDev(lap, out _, out var stddev);
                var lapVar = stddev.Val0 * stddev.Val0;

                // Compute Mean Color in BGR and Lab
                var meanBgr = Cv2.Mean(mat);
                using var lab = new Mat();
                Cv2.CvtColor(mat, lab, ColorConversionCodes.BGR2Lab);
                var meanLab = Cv2.Mean(lab);

                // Canny edge density
                using var edges = new Mat();
                Cv2.Canny(gray, edges, 50, 150);
                var edgeDensity = (double)Cv2.CountNonZero(edges) / (gray.Width * gray.Height);

                var fn = Path.GetFileName(file);
                var fi = new FileInfo(file);
                // Yellow cast heuristic: mean B (blue) is low compared to R (red) and G (green)
                var yellowScore = (meanBgr.Val2 + meanBgr.Val1) / (2.0 * Math.Max(1.0, meanBgr.Val0));

                _output.WriteLine($"{fn} | {mat.Width}x{mat.Height} ({fi.Length/1024} KB) | Sharpness={lapVar:F1} | EdgeDensity={edgeDensity:P1} | BGR=({meanBgr.Val0:F0},{meanBgr.Val1:F0},{meanBgr.Val2:F0}) | YellowRatio={yellowScore:F2}");
            }
            catch (Exception ex)
            {
                _output.WriteLine($"Error analyzing {Path.GetFileName(file)}: {ex.Message}");
            }
        }
    }

    private static bool LiveArchiveInspectionIsEnabled() =>
        string.Equals(
            Environment.GetEnvironmentVariable("OPENIMG_ALLOW_LIVE_ARCHIVE_TESTS"),
            "1",
            StringComparison.Ordinal);
}
