using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using OpenIMG.Application.Configuration;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

public class CalibrationItemRecord
{
    public string CalibrationId { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public HumanGroundTruth? HumanGroundTruth { get; set; }
    public ValidationDecision? LocalDecision { get; set; }
    public string? RemoteDecision { get; set; }
    public ValidationDecision? CombinedDecision { get; set; }
    public LocalValidationReport? LocalReport { get; set; }
    public string Notes { get; set; } = string.Empty;
}

public class ConfusionAnalysisResult
{
    public int TrueAccepts { get; set; }
    public int SafeDetections { get; set; }
    public int ConservativeFalseReviews { get; set; }
    public int FalseRejects { get; set; }
    public int DangerousFalseAccepts { get; set; }
    public int TotalReviewed { get; set; }
}

public static class Phase3CalibrationService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static async Task SaveManifestAsync(string manifestPath, IEnumerable<CalibrationManifestItem> items, CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(manifestPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var stream = File.Create(manifestPath);
        await JsonSerializer.SerializeAsync(stream, items, JsonOptions, cancellationToken);
    }

    public static async Task<List<CalibrationManifestItem>> LoadManifestAsync(string manifestPath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(manifestPath))
            return new List<CalibrationManifestItem>();

        using var stream = File.OpenRead(manifestPath);
        var items = await JsonSerializer.DeserializeAsync<List<CalibrationManifestItem>>(stream, JsonOptions, cancellationToken);
        return items ?? new List<CalibrationManifestItem>();
    }

    public static async Task SaveGroundTruthAsync(string filePath, IEnumerable<HumanGroundTruth> groundTruthList, CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var stream = File.Create(filePath);
        await JsonSerializer.SerializeAsync(stream, groundTruthList, JsonOptions, cancellationToken);
    }

    public static async Task<List<HumanGroundTruth>> LoadGroundTruthAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
            return new List<HumanGroundTruth>();

        using var stream = File.OpenRead(filePath);
        var items = await JsonSerializer.DeserializeAsync<List<HumanGroundTruth>>(stream, JsonOptions, cancellationToken);
        return items ?? new List<HumanGroundTruth>();
    }

    public static ConfusionAnalysisResult CalculateConfusion(IEnumerable<CalibrationItemRecord> records)
    {
        var result = new ConfusionAnalysisResult();

        foreach (var r in records)
        {
            if (r.HumanGroundTruth == null || r.HumanGroundTruth.OverallJudgment == HumanGroundTruthJudgment.Pending)
                continue;

            result.TotalReviewed++;

            var humanGood = r.HumanGroundTruth.OverallJudgment == HumanGroundTruthJudgment.Good;
            var humanBad = r.HumanGroundTruth.OverallJudgment == HumanGroundTruthJudgment.Bad;

            if (humanGood)
            {
                if (r.LocalDecision == ValidationDecision.Accepted)
                    result.TrueAccepts++;
                else if (r.LocalDecision == ValidationDecision.NeedsReview)
                    result.ConservativeFalseReviews++;
                else if (r.LocalDecision == ValidationDecision.Rejected)
                    result.FalseRejects++;
            }
            else if (humanBad)
            {
                if (r.LocalDecision == ValidationDecision.Accepted)
                    result.DangerousFalseAccepts++;
                else
                    result.SafeDetections++;
            }
        }

        return result;
    }

    public static string GenerateCalibrationReportMarkdown(IEnumerable<CalibrationItemRecord> records, ConfusionAnalysisResult confusion)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Phase 3 Controlled Real-Archive Calibration Report");
        sb.AppendLine();
        sb.AppendLine("## Summary & Confusion Matrix");
        sb.AppendLine();
        sb.AppendLine($"- **Total Reviewed**: {confusion.TotalReviewed}");
        sb.AppendLine($"- **Dangerous False Accepts (Critical Safety Metric)**: {confusion.DangerousFalseAccepts}");
        sb.AppendLine($"- **True Accepts**: {confusion.TrueAccepts}");
        sb.AppendLine($"- **Safe Detections**: {confusion.SafeDetections}");
        sb.AppendLine($"- **Conservative False Reviews**: {confusion.ConservativeFalseReviews}");
        sb.AppendLine($"- **False Rejects**: {confusion.FalseRejects}");
        sb.AppendLine();
        sb.AppendLine("## Calibration Matrix");
        sb.AppendLine();
        sb.AppendLine("| ID | Category | Human Truth | Local Dec. | Gemini Dec. | Comb. Dec. | SSIM | Silh. | Edge Prec. | Edge Rec. | Edge F1 | Mean Edge Dist | Unexp. Ratio | Med. Unexp. | Largest Cluster | Prot. Area | Norm Color | Reg. Model | Notes |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |");

        foreach (var r in records)
        {
            var rep = r.LocalReport;
            var human = r.HumanGroundTruth?.OverallJudgment.ToString() ?? "Pending";
            var local = r.LocalDecision?.ToString() ?? "-";
            var remote = r.RemoteDecision ?? "-";
            var combined = r.CombinedDecision?.ToString() ?? "-";

            if (rep == null)
            {
                sb.AppendLine($"| {r.CalibrationId} | {r.Category} | {human} | {local} | {remote} | {combined} | - | - | - | - | - | - | - | - | - | - | - | - | {r.Notes} |");
                continue;
            }

            sb.AppendLine($"| {r.CalibrationId} | {r.Category} | {human} | {local} | {remote} | {combined} | {rep.StructuralSimilarity:F3} | {rep.SilhouetteSimilarity:F3} | {rep.EdgePrecision:F4} | {rep.EdgeRecall:F4} | {rep.EdgeF1:F4} | {rep.MeanEdgeDistance:F2} | {rep.UnexpectedEdgeRatio:F4} | {rep.MediumUnexpectedEdgeRatio:F4} | {rep.LargestUnexpectedEdgeClusterRatio:F4} | {rep.ProtectedAreaChangedPercentage:F4} | {rep.NormalizedColorDistributionDifference:F4} | {rep.RegistrationModel} | {r.Notes} |");
        }

        return sb.ToString();
    }

    public static async Task PreserveCalibrationAttemptAsync(
        string calibrationRoot,
        string calibrationId,
        string sourceFileName,
        string sourceOriginalPath,
        string sourceSha256,
        string prompt,
        string generatedImagePath,
        string generatedSha256,
        FurnitureAnalysis analysis,
        LocalValidationReport localReport,
        GeminiValidationReport? remoteReport,
        ValidationDecision automatedDecision,
        string sourceDiagnosticsDir,
        TimeSpan analysisDuration,
        TimeSpan restorationDuration,
        TimeSpan localValidationDuration,
        TimeSpan remoteValidationDuration,
        TimeSpan totalDuration,
        OpenImgOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var localDecision = localReport.Passed ? ValidationDecision.Accepted : (localReport.FailureReasons.Count > 0 ? ValidationDecision.Rejected : ValidationDecision.NeedsReview);
        await PreserveCalibrationAttemptAsync(
            calibrationRoot,
            calibrationId,
            sourceFileName,
            sourceOriginalPath,
            sourceSha256,
            prompt,
            generatedImagePath,
            generatedSha256,
            analysis,
            localReport,
            remoteReport,
            localDecision,
            automatedDecision,
            sourceDiagnosticsDir,
            analysisDuration,
            restorationDuration,
            localValidationDuration,
            remoteValidationDuration,
            totalDuration,
            options,
            cancellationToken);
    }

    public static async Task PreserveCalibrationAttemptAsync(
        string calibrationRoot,
        string calibrationId,
        string sourceFileName,
        string sourceOriginalPath,
        string sourceSha256,
        string prompt,
        string generatedImagePath,
        string generatedSha256,
        FurnitureAnalysis analysis,
        LocalValidationReport localReport,
        GeminiValidationReport? remoteReport,
        ValidationDecision localDecision,
        ValidationDecision combinedDecision,
        string sourceDiagnosticsDir,
        TimeSpan analysisDuration,
        TimeSpan restorationDuration,
        TimeSpan localValidationDuration,
        TimeSpan remoteValidationDuration,
        TimeSpan totalDuration,
        OpenImgOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var targetDir = Path.Combine(calibrationRoot, "phase3", "phase3-v2", calibrationId);
        Directory.CreateDirectory(targetDir);

        var ext = Path.GetExtension(generatedImagePath);
        if (string.IsNullOrEmpty(ext)) ext = ".jpg";

        // Deterministic generated attempt persistence
        var generatedDestPath = Path.Combine(targetDir, $"generated_v1{ext}");
        var existingGeneratedPath = Directory
            .EnumerateFiles(targetDir, "generated_v1.*", SearchOption.TopDirectoryOnly)
            .FirstOrDefault()
            ?? Directory
            .EnumerateFiles(targetDir, $"{calibrationId}__generated_v1.*", SearchOption.TopDirectoryOnly)
            .FirstOrDefault();

        if (existingGeneratedPath != null)
        {
            var existingHash = await ComputeSha256Async(existingGeneratedPath, cancellationToken);
            if (!string.Equals(existingHash, generatedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Calibration sample {calibrationId} is already frozen with a different generated image. " +
                    "The first attempt was preserved and will not be overwritten.");
            }

            generatedDestPath = existingGeneratedPath;
        }
        else if (File.Exists(generatedImagePath))
        {
            File.Copy(generatedImagePath, generatedDestPath, overwrite: false);
            var prefixedDest = Path.Combine(targetDir, $"{calibrationId}__generated_v1{ext}");
            if (!File.Exists(prefixedDest))
            {
                File.Copy(generatedImagePath, prefixedDest, overwrite: false);
            }
        }
        else
        {
            throw new FileNotFoundException("Generated calibration image does not exist.", generatedImagePath);
        }

        // 1. analysis_raw.txt
        var rawAnalysisPath = Path.Combine(targetDir, "analysis_raw.txt");
        await WriteTextIfMissingAsync(rawAnalysisPath, analysis.RawAnalysisJson ?? string.Empty, cancellationToken);

        // 2. analysis.json and prefixed CALxx__analysis.json
        var analysisPath = Path.Combine(targetDir, "analysis.json");
        var analysisJson = JsonSerializer.Serialize(analysis, JsonOptions);
        await WriteTextIfMissingAsync(analysisPath, analysisJson, cancellationToken);
        await WriteTextIfMissingAsync(Path.Combine(targetDir, $"{calibrationId}__analysis.json"), analysisJson, cancellationToken);

        // 3. restoration_prompt.txt and prefixed CALxx__prompt.txt
        var promptPath = Path.Combine(targetDir, "restoration_prompt.txt");
        await WriteTextIfMissingAsync(promptPath, prompt, cancellationToken);
        await WriteTextIfMissingAsync(Path.Combine(targetDir, $"{calibrationId}__prompt.txt"), prompt, cancellationToken);

        // 4. validation_local.json and prefixed CALxx__validation.json
        var valPath = Path.Combine(targetDir, "validation_local.json");
        var valJson = JsonSerializer.Serialize(localReport, JsonOptions);
        await WriteTextIfMissingAsync(valPath, valJson, cancellationToken);
        await WriteTextIfMissingAsync(Path.Combine(targetDir, $"{calibrationId}__validation.json"), valJson, cancellationToken);

        // 5. validation_remote_calibration.json
        var calibRemotePath = Path.Combine(targetDir, "validation_remote_calibration.json");
        var calibRemoteJson = remoteReport != null
            ? JsonSerializer.Serialize(remoteReport, JsonOptions)
            : JsonSerializer.Serialize(new { Decision = "NONE", Notes = "No remote validation report" }, JsonOptions);
        await WriteTextIfMissingAsync(calibRemotePath, calibRemoteJson, cancellationToken);

        // 6. diagnostics/ and CALxx__diagnostics/
        var diagDestDir = Path.Combine(targetDir, "diagnostics");
        var diagPrefixedDestDir = Path.Combine(targetDir, $"{calibrationId}__diagnostics");
        Directory.CreateDirectory(diagDestDir);
        Directory.CreateDirectory(diagPrefixedDestDir);
        if (Directory.Exists(sourceDiagnosticsDir))
        {
            foreach (var diagFile in Directory.GetFiles(sourceDiagnosticsDir))
            {
                var fname = Path.GetFileName(diagFile);
                var d1 = Path.Combine(diagDestDir, fname);
                if (!File.Exists(d1)) File.Copy(diagFile, d1, overwrite: false);
                var d2 = Path.Combine(diagPrefixedDestDir, fname);
                if (!File.Exists(d2)) File.Copy(diagFile, d2, overwrite: false);
            }
        }

        // 7. timings.json
        var timingsPath = Path.Combine(targetDir, "timings.json");
        var timingsData = new
        {
            AnalysisDurationSeconds = analysisDuration.TotalSeconds,
            RestorationDurationSeconds = restorationDuration.TotalSeconds,
            LocalValidationDurationSeconds = localValidationDuration.TotalSeconds,
            RemoteValidationDurationSeconds = remoteValidationDuration.TotalSeconds,
            TotalDurationSeconds = totalDuration.TotalSeconds
        };
        var timingsJson = JsonSerializer.Serialize(timingsData, JsonOptions);
        await WriteTextIfMissingAsync(timingsPath, timingsJson, cancellationToken);

        // 8. reference.json and prefixed CALxx__reference.json
        var refPath = Path.Combine(targetDir, "reference.json");
        var refData = new
        {
            CalibrationId = calibrationId,
            SourceFileName = sourceFileName,
            SourceOriginalPath = sourceOriginalPath,
            SourceSha256 = sourceSha256,
            GeneratedSha256 = generatedSha256,
            LocalDecision = localDecision.ToString(),
            CalibrationRemoteDecision = remoteReport?.Decision ?? "NONE",
            CombinedAutomatedObservation = combinedDecision.ToString(),
            RestorationProfile = options?.RestorationProfile ?? "Conservative",
            AllowSceneCleanup = options?.AllowSceneCleanup ?? false,
            AllowPersonRemoval = options?.AllowPersonRemoval ?? false,
            AllowReflectionCleanup = options?.AllowReflectionCleanup ?? false,
            AllowZoomOut = options?.AllowZoomOut ?? false,
            AllowOutpainting = options?.AllowOutpainting ?? false,
            MaxAutomaticAttempts = options?.MaxAutomaticAttempts ?? 1,
            PromptVersion = options?.RestorationPromptVersion ?? "restoration-v4",
            ValidationVersion = options?.ValidationPromptVersion ?? "validation-v4",
            CalibrationDatasetVersion = "phase3-v2",
            Timings = timingsData,
            PreservedAt = DateTimeOffset.UtcNow
        };
        var refJson = JsonSerializer.Serialize(refData, JsonOptions);
        await WriteTextIfMissingAsync(refPath, refJson, cancellationToken);
        await WriteTextIfMissingAsync(Path.Combine(targetDir, $"{calibrationId}__reference.json"), refJson, cancellationToken);

        // 9. result.json (All unrounded metrics and component entries)
        var resultPath = Path.Combine(targetDir, "result.json");
        var resultData = new
        {
            CalibrationId = calibrationId,
            SourceFileName = sourceFileName,
            SourceOriginalPath = sourceOriginalPath,
            SourceSha256 = sourceSha256,
            GeneratedSha256 = generatedSha256,
            LocalDecision = localDecision.ToString(),
            CalibrationRemoteDecision = remoteReport?.Decision ?? "NONE",
            CombinedAutomatedObservation = combinedDecision.ToString(),
            HumanGroundTruth = "Pending",

            // Registration
            RegistrationModel = localReport.RegistrationModel.ToString(),
            RegistrationConfidence = localReport.RegistrationConfidence,

            // Structure & Silhouette
            StructuralSimilarity = localReport.StructuralSimilarity,
            SilhouetteSimilarity = localReport.SilhouetteSimilarity,

            // Edges
            EdgePrecision = localReport.EdgePrecision,
            EdgeRecall = localReport.EdgeRecall,
            EdgeF1 = localReport.EdgeF1,
            CoarseEdgeF1 = localReport.CoarseEdgeF1,
            MediumEdgeF1 = localReport.MediumEdgeF1,
            MeanEdgeDistance = localReport.MeanEdgeDistance,
            UnexpectedEdgeRatio = localReport.UnexpectedEdgeRatio,
            MissingEdgeRatio = localReport.MissingEdgeRatio,
            CoarseUnexpectedEdgeRatio = localReport.CoarseUnexpectedEdgeRatio,
            MediumUnexpectedEdgeRatio = localReport.MediumUnexpectedEdgeRatio,
            UnexpectedEdgeClusterCount = localReport.UnexpectedEdgeClusterCount,
            LargestUnexpectedEdgeClusterPixels = localReport.LargestUnexpectedEdgeClusterPixels,
            LargestUnexpectedEdgeClusterRatio = localReport.LargestUnexpectedEdgeClusterRatio,

            // Color & Materials
            GlobalLightingNormalizedColorDifference = localReport.GlobalLightingNormalizedColorDifference,
            FurnitureStructuralRegionColorDifference = localReport.FurnitureStructuralRegionColorDifference,
            MaterialSensitiveColorDifference = localReport.MaterialSensitiveColorDifference,
            AccentColorRegionPreservation = localReport.AccentColorRegionPreservation,

            // Area Changes
            ChangedAreaPercentage = localReport.ChangedAreaPercentage,
            LargestChangedRegionPercentage = localReport.LargestChangedRegionPercentage,
            ProtectedAreaChangedPercentage = localReport.ProtectedAreaChangedPercentage,

            // Boundaries & Cleanups
            FurnitureBoundaryContinuity = localReport.BoundaryContinuityScore,
            UncertainRegionIntrusion = localReport.SceneCleanupIntrusionPercentage,

            // Framing & Reframing
            OriginalFrameCoverage = localReport.OriginalFrameCoverage,
            ExpandedCanvasPercentage = localReport.ExpandedCanvasPercentage,
            FurnitureScaleWithinOverlap = localReport.FurnitureScaleWithinOverlap,
            FurnitureAspectConsistency = localReport.FurnitureAspectConsistency,
            FurniturePerspectiveConsistency = localReport.FurniturePerspectiveConsistency,

            ComponentResults = localReport.ComponentResults,
            Timings = timingsData,
            PreservedAt = DateTimeOffset.UtcNow
        };
        var resultJson = JsonSerializer.Serialize(resultData, JsonOptions);
        await WriteTextIfMissingAsync(resultPath, resultJson, cancellationToken);
    }

    public static async Task GeneratePhase3V2CollectionReportAsync(string calibrationRoot, CancellationToken cancellationToken = default)
    {
        var manifestPath = Path.Combine(calibrationRoot, "phase3", "calibration_manifest.json");
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("Manifest not found", manifestPath);

        var manifestItems = await LoadManifestAsync(manifestPath, cancellationToken);
        var phase3V2Dir = Path.Combine(calibrationRoot, "phase3", "phase3-v2");

        var sb = new StringBuilder();
        sb.AppendLine("# Phase 3-v2 Calibration Dataset Collection Report");
        sb.AppendLine();
        sb.AppendLine($"**Dataset Version:** phase3-v2  ");
        sb.AppendLine($"**Generated At:** {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss} UTC  ");
        sb.AppendLine($"**Restoration Profile:** Conservative  ");
        sb.AppendLine();
        sb.AppendLine("> [!IMPORTANT]");
        sb.AppendLine("> DO NOT calculate Dangerous False Accepts yet. That requires human ground truth.");
        sb.AppendLine();
        sb.AppendLine("## Per-Item Calibration Evidence");
        sb.AppendLine();
        sb.AppendLine("| CalibrationId | Filename | Category | Analysis | Generation | Source Hash Intact | LocalDecision | CalibrationRemoteDecision | RegistrationModel | SSIM | EdgePrecision | EdgeRecall | EdgeF1 | MeanEdgeDistance | UnexpectedEdgeRatio | MediumUnexpectedEdgeRatio | ProtectedAreaChanged | ColorDiff | TotalTime |");
        sb.AppendLine("| :--- | :--- | :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |");

        int totalCompleted = 0;
        int genFailures = 0;
        int localAccepted = 0;
        int localNeedsReview = 0;
        int localRejected = 0;
        int remotePass = 0;
        int remoteFail = 0;
        int remoteUncertain = 0;
        double totalSecondsSum = 0;

        foreach (var item in manifestItems)
        {
            var itemDir = Path.Combine(phase3V2Dir, item.CalibrationId);
            var resultFile = Path.Combine(itemDir, "result.json");

            bool analysisSuccess = File.Exists(Path.Combine(itemDir, "analysis.json"));
            bool genSuccess = Directory.Exists(itemDir) && Directory.EnumerateFiles(itemDir, "generated_v1.*").Any();
            bool hashIntact = true;
            if (File.Exists(item.SourcePath))
            {
                var curHash = await ComputeSha256Async(item.SourcePath, cancellationToken);
                hashIntact = string.Equals(curHash, item.SourceSha256, StringComparison.OrdinalIgnoreCase);
            }

            if (!genSuccess) genFailures++;

            string localDec = "-";
            string remoteDec = "-";
            string regModel = "-";
            string ssim = "-";
            string edgePrec = "-";
            string edgeRec = "-";
            string edgeF1 = "-";
            string meanDist = "-";
            string unexpRatio = "-";
            string medUnexpRatio = "-";
            string protChanged = "-";
            string colorDiff = "-";
            string totalTimeStr = "-";

            if (File.Exists(resultFile))
            {
                totalCompleted++;
                using var stream = File.OpenRead(resultFile);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                var root = doc.RootElement;

                localDec = root.TryGetProperty("LocalDecision", out var ld) ? ld.GetString() ?? "-" : "-";
                remoteDec = root.TryGetProperty("CalibrationRemoteDecision", out var rd) ? rd.GetString() ?? "-" : "-";
                regModel = root.TryGetProperty("RegistrationModel", out var rm) ? rm.GetString() ?? "-" : "-";

                if (localDec == "Accepted") localAccepted++;
                else if (localDec == "NeedsReview") localNeedsReview++;
                else if (localDec == "Rejected") localRejected++;

                if (remoteDec == "PASS") remotePass++;
                else if (remoteDec == "FAIL") remoteFail++;
                else remoteUncertain++;

                if (root.TryGetProperty("StructuralSimilarity", out var ssimVal)) ssim = $"{ssimVal.GetDouble():F3}";
                if (root.TryGetProperty("EdgePrecision", out var epVal)) edgePrec = $"{epVal.GetDouble():F4}";
                if (root.TryGetProperty("EdgeRecall", out var erVal)) edgeRec = $"{erVal.GetDouble():F4}";
                if (root.TryGetProperty("EdgeF1", out var efVal)) edgeF1 = $"{efVal.GetDouble():F4}";
                if (root.TryGetProperty("MeanEdgeDistance", out var mdVal)) meanDist = $"{mdVal.GetDouble():F2}px";
                if (root.TryGetProperty("UnexpectedEdgeRatio", out var ueVal)) unexpRatio = $"{ueVal.GetDouble():P1}";
                if (root.TryGetProperty("MediumUnexpectedEdgeRatio", out var mueVal)) medUnexpRatio = $"{mueVal.GetDouble():P1}";
                if (root.TryGetProperty("ProtectedAreaChangedPercentage", out var pacVal)) protChanged = $"{pacVal.GetDouble():P1}";
                if (root.TryGetProperty("GlobalLightingNormalizedColorDifference", out var cdVal)) colorDiff = $"{cdVal.GetDouble():F4}";

                if (root.TryGetProperty("Timings", out var tObj) && tObj.TryGetProperty("TotalDurationSeconds", out var tdVal))
                {
                    var secs = tdVal.GetDouble();
                    totalSecondsSum += secs;
                    totalTimeStr = $"{secs:F1}s";
                }
            }

            sb.AppendLine($"| {item.CalibrationId} | `{item.SourceFileName}` | {item.Category} | {(analysisSuccess ? "YES" : "NO")} | {(genSuccess ? "YES" : "NO")} | {(hashIntact ? "YES" : "NO")} | **{localDec}** | **{remoteDec}** | {regModel} | {ssim} | {edgePrec} | {edgeRec} | {edgeF1} | {meanDist} | {unexpRatio} | {medUnexpRatio} | {protChanged} | {colorDiff} | {totalTimeStr} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Calibration Run Summary");
        sb.AppendLine();
        sb.AppendLine($"- **Total Completed**: {totalCompleted} / {manifestItems.Count}");
        sb.AppendLine($"- **Generation Failures**: {genFailures}");
        sb.AppendLine($"- **Barrier 3 Accepted**: {localAccepted}");
        sb.AppendLine($"- **Barrier 3 NeedsReview**: {localNeedsReview}");
        sb.AppendLine($"- **Barrier 3 Rejected**: {localRejected}");
        sb.AppendLine($"- **Calibration Gemini PASS**: {remotePass}");
        sb.AppendLine($"- **Calibration Gemini FAIL**: {remoteFail}");
        sb.AppendLine($"- **Calibration Gemini UNCERTAIN**: {remoteUncertain}");
        var avgDuration = totalCompleted > 0 ? (totalSecondsSum / totalCompleted) : 0;
        sb.AppendLine($"- **Average Processing Duration**: {avgDuration:F1}s per item");
        sb.AppendLine();
        sb.AppendLine("## Next Steps");
        sb.AppendLine();
        sb.AppendLine("1. Launch Review UI for human visual inspection of CAL01 through CAL10.");
        sb.AppendLine("2. Collect blind human ground truth (GOOD / BAD / UNCERTAIN) without AI bias.");
        sb.AppendLine("3. Calculate confusion matrix and evaluate Dangerous False Accepts once ground truth is recorded.");

        var reportPath = Path.Combine(calibrationRoot, "phase3", "phase3_v2_collection_report.md");
        var tempReportPath = $"{reportPath}.tmp";
        await File.WriteAllTextAsync(tempReportPath, sb.ToString(), cancellationToken);
        if (File.Exists(reportPath))
        {
            File.Move(tempReportPath, reportPath, overwrite: true);
        }
        else
        {
            File.Move(tempReportPath, reportPath);
        }
    }

    private static async Task WriteTextIfMissingAsync(
        string path,
        string contents,
        CancellationToken cancellationToken)
    {
        if (File.Exists(path))
            return;

        await using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            useAsync: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync(contents.AsMemory(), cancellationToken);
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToUpperInvariant();
    }

    public static async Task PreserveLocalAnalysisAsync(
        string calibrationRoot,
        string calibrationId,
        LocalFurnitureContract localContract,
        AnalysisComparisonReport? comparisonReport,
        CancellationToken cancellationToken = default)
    {
        var targetDir = Path.Combine(calibrationRoot, "phase3", "phase3-v2", calibrationId);
        Directory.CreateDirectory(targetDir);

        var localAnalysisJson = JsonSerializer.Serialize(localContract, JsonOptions);
        await File.WriteAllTextAsync(Path.Combine(targetDir, "local_analysis.json"), localAnalysisJson, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(targetDir, $"{calibrationId}__local_analysis.json"), localAnalysisJson, cancellationToken);

        if (comparisonReport != null)
        {
            var comparisonJson = JsonSerializer.Serialize(comparisonReport, JsonOptions);
            await File.WriteAllTextAsync(Path.Combine(targetDir, "analysis_comparison.json"), comparisonJson, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(targetDir, $"{calibrationId}__analysis_comparison.json"), comparisonJson, cancellationToken);
        }

        var legacyDir = Path.Combine(calibrationRoot, "phase3", calibrationId);
        if (Directory.Exists(legacyDir) && !string.Equals(legacyDir, targetDir, StringComparison.OrdinalIgnoreCase))
        {
            await File.WriteAllTextAsync(Path.Combine(legacyDir, "local_analysis.json"), localAnalysisJson, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(legacyDir, $"{calibrationId}__local_analysis.json"), localAnalysisJson, cancellationToken);
            if (comparisonReport != null)
            {
                var comparisonJson = JsonSerializer.Serialize(comparisonReport, JsonOptions);
                await File.WriteAllTextAsync(Path.Combine(legacyDir, "analysis_comparison.json"), comparisonJson, cancellationToken);
                await File.WriteAllTextAsync(Path.Combine(legacyDir, $"{calibrationId}__analysis_comparison.json"), comparisonJson, cancellationToken);
            }
        }
    }
}
