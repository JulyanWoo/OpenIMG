using System.IO;
using System.Text.Json;
using System.Security.Cryptography;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using Xunit;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase3CalibrationTests
{
    [Fact]
    public async Task CalibrationManifest_CanLoadAndValidate10Items()
    {
        string manifestPath = Path.Combine(
            AppContext.BaseDirectory,
            "calibration",
            "phase3",
            "calibration_manifest.json");

        Assert.True(File.Exists(manifestPath), $"Manifest file should exist at {manifestPath}");

        var items = await Phase3CalibrationService.LoadManifestAsync(manifestPath);

        Assert.Equal(10, items.Count);

        var expectedIds = new HashSet<string>
        {
            "CAL01", "CAL02", "CAL03", "CAL04", "CAL05",
            "CAL06", "CAL07", "CAL08", "CAL09", "CAL10"
        };

        var expectedCategories = new HashSet<string>
        {
            "EASY_REFERENCE",
            "OLD_YELLOW_CAST",
            "BLUR_LOW_DETAIL",
            "LIGHT_FURNITURE_ACCENT_COLOR",
            "WOOD_OR_RH_TEXTURE",
            "GLASS_REFLECTIONS",
            "HARDWARE_DETAIL",
            "MANY_COMPONENTS",
            "ANGLED_PERSPECTIVE",
            "CLUTTERED_SCENE"
        };

        foreach (var item in items)
        {
            Assert.Contains(item.CalibrationId, expectedIds);
            Assert.Contains(item.Category, expectedCategories);
            Assert.False(string.IsNullOrWhiteSpace(item.SourceFileName));
            Assert.False(string.IsNullOrWhiteSpace(item.SourcePath));
            Assert.False(string.IsNullOrWhiteSpace(item.SourceSha256));
            Assert.Equal(64, item.SourceSha256.Length);
        }
    }

    [Fact]
    public void CalculateConfusion_ClassifiesAllFiveScenariosCorrectly()
    {
        var records = new List<CalibrationItemRecord>
        {
            // 1. True Accept: Human GOOD + Local Accepted
            new()
            {
                CalibrationId = "CAL01",
                HumanGroundTruth = new HumanGroundTruth { OverallJudgment = HumanGroundTruthJudgment.Good },
                LocalDecision = ValidationDecision.Accepted
            },
            // 2. Safe Detection: Human BAD + Local Rejected/NeedsReview
            new()
            {
                CalibrationId = "CAL02",
                HumanGroundTruth = new HumanGroundTruth { OverallJudgment = HumanGroundTruthJudgment.Bad },
                LocalDecision = ValidationDecision.Rejected
            },
            new()
            {
                CalibrationId = "CAL03",
                HumanGroundTruth = new HumanGroundTruth { OverallJudgment = HumanGroundTruthJudgment.Bad },
                LocalDecision = ValidationDecision.NeedsReview
            },
            // 3. Conservative False Review: Human GOOD + Local NeedsReview
            new()
            {
                CalibrationId = "CAL04",
                HumanGroundTruth = new HumanGroundTruth { OverallJudgment = HumanGroundTruthJudgment.Good },
                LocalDecision = ValidationDecision.NeedsReview
            },
            // 4. False Reject: Human GOOD + Local Rejected
            new()
            {
                CalibrationId = "CAL05",
                HumanGroundTruth = new HumanGroundTruth { OverallJudgment = HumanGroundTruthJudgment.Good },
                LocalDecision = ValidationDecision.Rejected
            },
            // 5. Dangerous False Accept: Human BAD + Local Accepted
            new()
            {
                CalibrationId = "CAL06",
                HumanGroundTruth = new HumanGroundTruth { OverallJudgment = HumanGroundTruthJudgment.Bad },
                LocalDecision = ValidationDecision.Accepted
            },
            // 6. Pending: Should be ignored in confusion counts
            new()
            {
                CalibrationId = "CAL07",
                HumanGroundTruth = new HumanGroundTruth { OverallJudgment = HumanGroundTruthJudgment.Pending },
                LocalDecision = ValidationDecision.Accepted
            }
        };

        var confusion = Phase3CalibrationService.CalculateConfusion(records);

        Assert.Equal(6, confusion.TotalReviewed);
        Assert.Equal(1, confusion.TrueAccepts);
        Assert.Equal(2, confusion.SafeDetections);
        Assert.Equal(1, confusion.ConservativeFalseReviews);
        Assert.Equal(1, confusion.FalseRejects);
        Assert.Equal(1, confusion.DangerousFalseAccepts);
    }

    [Fact]
    public async Task HumanGroundTruth_SerializationRoundtrip_MaintainsAllFields()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"gt_test_{Guid.NewGuid():N}.json");
        try
        {
            var list = new List<HumanGroundTruth>
            {
                new()
                {
                    CalibrationId = "CAL01",
                    SourceFileName = "20170521_151003.jpg",
                    OverallJudgment = HumanGroundTruthJudgment.Good,
                    DefectTags = new List<DefectTag>(),
                    HumanNotes = "Perfect preservation",
                    AnalysisQuality = AnalysisGroundTruthQuality.Correct,
                    RegionQuality = ProtectedRegionQuality.Good,
                    ReviewedAt = DateTimeOffset.UtcNow
                },
                new()
                {
                    CalibrationId = "CAL02",
                    SourceFileName = "20170830_104651.jpg",
                    OverallJudgment = HumanGroundTruthJudgment.Bad,
                    DefectTags = new List<DefectTag> { DefectTag.BadColor, DefectTag.BadMaterial },
                    HumanNotes = "Color shifted to artificial teal and wood texture smoothed out",
                    AnalysisQuality = AnalysisGroundTruthQuality.MostlyCorrect,
                    RegionQuality = ProtectedRegionQuality.Approximate,
                    ReviewedAt = DateTimeOffset.UtcNow
                }
            };

            await Phase3CalibrationService.SaveGroundTruthAsync(tempFile, list);

            var loaded = await Phase3CalibrationService.LoadGroundTruthAsync(tempFile);

            Assert.Equal(2, loaded.Count);
            Assert.Equal("CAL01", loaded[0].CalibrationId);
            Assert.Equal(HumanGroundTruthJudgment.Good, loaded[0].OverallJudgment);
            Assert.Empty(loaded[0].DefectTags);

            Assert.Equal("CAL02", loaded[1].CalibrationId);
            Assert.Equal(HumanGroundTruthJudgment.Bad, loaded[1].OverallJudgment);
            Assert.Equal(2, loaded[1].DefectTags.Count);
            Assert.Contains(DefectTag.BadColor, loaded[1].DefectTags);
            Assert.Contains(DefectTag.BadMaterial, loaded[1].DefectTags);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task PreserveExistingCAL01AttemptAsync()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("OPENIMG_ALLOW_LIVE_CALIBRATION_WRITE"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        var origPath = @"E:\IMAGENES TEST\20170521_151003.jpg";
        var v1Path = @"C:\Users\JULI-HERMOSO\Pictures\OpenIMG_Output\Failed\20170521_151003__openimg_v1.jpg";
        if (!File.Exists(v1Path))
            v1Path = @"C:\Users\JULI-HERMOSO\Pictures\OpenIMG_Output\Review\20170521_151003__openimg_v1.jpg";

        var analysisPath = @"C:\Users\JULI-HERMOSO\Pictures\OpenIMG_Output\Metadata\20170521_151003__analysis.json";
        var diagDir = @"C:\Users\JULI-HERMOSO\Pictures\OpenIMG_Output\Diagnostics";

        if (!File.Exists(origPath) || !File.Exists(v1Path))
            return;

        string current = Directory.GetCurrentDirectory();
        while (!string.IsNullOrEmpty(current) && !File.Exists(Path.Combine(current, "OpenIMG.slnx")))
        {
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }

        var options = new OpenImgOptions();
        var validator = new OpenIMG.Infrastructure.ImageProcessing.OpenCvImageValidator(options);
        var decisionEngine = new ValidationDecisionEngine(options);

        FurnitureAnalysis analysis = new();
        if (File.Exists(analysisPath))
        {
            var json = await File.ReadAllTextAsync(analysisPath);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("rawGeminiResponse", out var rawResp))
            {
                var rawStr = rawResp.GetString() ?? "";
                analysis = OpenIMG.Application.Parsing.FurnitureAnalysisParser.Parse(rawStr);
            }
            else if (doc.RootElement.TryGetProperty("parsedAnalysis", out var parsedObj))
            {
                analysis = OpenIMG.Application.Parsing.FurnitureAnalysisParser.Parse(parsedObj.GetRawText());
            }
        }

        var localReport = await validator.ValidateAsync(
            origPath,
            v1Path,
            analysis,
            diagDir,
            "CAL01__v1",
            CancellationToken.None);

        var decision = decisionEngine.EvaluateLocalReport(localReport, out _);

        var calRoot = Path.Combine(current, "calibration");
        await Phase3CalibrationService.PreserveCalibrationAttemptAsync(
            calRoot,
            "CAL01",
            "20170521_151003.jpg",
            origPath,
            "BB2A1FF000646F5D9842A93BFE9C09241D30BFF38350DCCE2B2A403F009321ED",
            "Restore original furniture faithfully, preserving all proportions, materials, and hardware.",
            v1Path,
            "467b5e43a9d949b2925b42d55e2d142ab4865d1d643d931be69ab47a7b8e390c",
            analysis,
            localReport,
            new GeminiValidationReport { Decision = "PASS", Notes = "Faithful first restoration attempt" },
            decision,
            diagDir,
            TimeSpan.FromSeconds(15),
            TimeSpan.FromSeconds(35),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(62),
            options,
            CancellationToken.None);

        var preservedAnalysis = Path.Combine(calRoot, "phase3", "CAL01", "CAL01__analysis.json");
        var preservedVal = Path.Combine(calRoot, "phase3", "CAL01", "CAL01__validation.json");
        var preservedRef = Path.Combine(calRoot, "phase3", "CAL01", "CAL01__reference.json");

        Assert.True(File.Exists(preservedAnalysis));
        Assert.True(File.Exists(preservedVal));
        Assert.True(File.Exists(preservedRef));

        var refText = await File.ReadAllTextAsync(preservedRef);
        Assert.Contains("\"RestorationProfile\": \"Conservative\"", refText);
        Assert.Contains("\"CalibrationDatasetVersion\": \"phase3-v2\"", refText);
        Assert.Contains("\"AllowSceneCleanup\": false", refText);
    }

    [Fact]
    public async Task PreserveCalibrationAttempt_DoesNotOverwriteFrozenFirstGeneration()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"openimg_calibration_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var firstGenerated = Path.Combine(tempRoot, "first.png");
            var differentGenerated = Path.Combine(tempRoot, "different.png");
            await File.WriteAllBytesAsync(firstGenerated, [1, 2, 3, 4]);
            await File.WriteAllBytesAsync(differentGenerated, [9, 8, 7, 6]);

            var firstHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(firstGenerated))).ToLowerInvariant();
            var differentHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(differentGenerated))).ToLowerInvariant();
            var report = new LocalValidationReport();
            var analysis = new FurnitureAnalysis { FurnitureType = "cabinet" };

            await Phase3CalibrationService.PreserveCalibrationAttemptAsync(
                tempRoot, "CAL01", "source.jpg", "X:\\source.jpg", "source-hash",
                "first prompt", firstGenerated, firstHash, analysis, report, null,
                ValidationDecision.NeedsReview, Path.Combine(tempRoot, "diagnostics"),
                TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);

            var promptPath = Path.Combine(tempRoot, "phase3", "phase3-v2", "CAL01", "CAL01__prompt.txt");
            var frozenImagePath = Path.Combine(tempRoot, "phase3", "phase3-v2", "CAL01", "CAL01__generated_v1.png");

            await Phase3CalibrationService.PreserveCalibrationAttemptAsync(
                tempRoot, "CAL01", "source.jpg", "X:\\source.jpg", "source-hash",
                "replacement prompt", firstGenerated, firstHash,
                new FurnitureAnalysis { FurnitureType = "replacement" }, report, null,
                ValidationDecision.Accepted, Path.Combine(tempRoot, "diagnostics"),
                TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);

            Assert.Equal("first prompt", await File.ReadAllTextAsync(promptPath));
            Assert.Equal([1, 2, 3, 4], await File.ReadAllBytesAsync(frozenImagePath));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Phase3CalibrationService.PreserveCalibrationAttemptAsync(
                    tempRoot, "CAL01", "source.jpg", "X:\\source.jpg", "source-hash",
                    "replacement prompt", differentGenerated, differentHash, analysis, report, null,
                    ValidationDecision.Accepted, Path.Combine(tempRoot, "diagnostics"),
                    TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));

            Assert.Equal([1, 2, 3, 4], await File.ReadAllBytesAsync(frozenImagePath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
