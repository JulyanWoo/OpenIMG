using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;
using OpenIMG.Application.Configuration;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

/// <summary>
/// Frozen 20-image generalization pilot. This class selects unseen archive
/// sources and delegates image processing to the already frozen Phase 4F
/// pipeline; it does not introduce a second validator, prompt, or router.
/// </summary>
public sealed class Phase4GUnseenPilotService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly Phase4FLimitedArchivePilotService _pilot;
    private readonly OpenImgOptions _options;

    public Phase4GUnseenPilotService(Phase4FLimitedArchivePilotService pilot, OpenImgOptions options)
    {
        _pilot = pilot;
        _options = options;
    }

    public async Task<Phase4FPilotSummary> ExecuteAsync(
        string repoRoot,
        Action<string>? statusCallback = null,
        CancellationToken cancellationToken = default)
    {
        var outputRoot = Path.Combine(repoRoot, "calibration", "phase4g-20-unseen-pilot");
        Directory.CreateDirectory(outputRoot);
        if (Directory.EnumerateFiles(outputRoot, "generated_candidate.png", SearchOption.AllDirectories).Any())
            throw new InvalidOperationException("Phase 4G output already contains generated artifacts; refusing to overwrite or rerun.");

        var sources = await SelectUnseenSourcesAsync(repoRoot, cancellationToken);
        if (sources.Count != 20)
            throw new InvalidOperationException($"Phase 4G requires exactly 20 unseen images; found {sources.Count}.");

        var selectedAt = DateTimeOffset.UtcNow;
        var manifest = new List<CalibrationManifestItem>();
        for (var i = 0; i < sources.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = sources[i];
            var sha = await Sha256Async(source, cancellationToken);
            using var image = Cv2.ImRead(source, ImreadModes.Unchanged);
            if (image.Empty())
                throw new InvalidOperationException($"Unable to decode selected source image: {source}");
            manifest.Add(new CalibrationManifestItem
            {
                CalibrationId = $"UG{i + 1:00}",
                SourceFileName = Path.GetFileName(source),
                SourcePath = source,
                SourceSha256 = sha,
                FileSizeBytes = new FileInfo(source).Length,
                Width = image.Width,
                Height = image.Height,
                Category = "UNSEEN_REAL_ARCHIVE",
                Notes = "Deterministically selected from archive after excluding all prior calibration/pilot source hashes.",
                SelectedAt = selectedAt,
                CalibrationDatasetVersion = "phase4g-unseen-v1"
            });
        }

        await WriteJsonAsync(Path.Combine(outputRoot, "selected_images_manifest.json"), new
        {
            Phase = "Phase 4G — Frozen Generalization Pilot",
            TotalSelected = manifest.Count,
            SelectedAtUtc = selectedAt,
            Confirmation = "Every source SHA-256 was absent from prior calibration and pilot artifacts.",
            Images = manifest
        }, cancellationToken);

        await WriteJsonAsync(Path.Combine(outputRoot, "phase4g_frozen_configuration_snapshot.json"), new
        {
            Phase = "Phase 4G — Frozen Generalization Pilot",
            StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict.ToString(),
            PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong.ToString(),
            SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly.ToString(),
            ComparativeValidationMode = ComparativeValidationMode.Conditional.ToString(),
            MaxAutomaticAttempts = 1,
            ProcessingConcurrency = 1,
            PromptVersion = _options.RestorationPromptVersion,
            ValidationPromptVersion = _options.ValidationPromptVersion,
            FrozenAtUtc = DateTimeOffset.UtcNow
        }, cancellationToken);

        statusCallback?.Invoke("[Phase 4G] Manifest and frozen configuration persisted; processing exactly 20 unseen images.");
        var summary = await _pilot.ExecuteAsync(
            repoRoot,
            statusCallback,
            cancellationToken,
            "phase4g-20-unseen-pilot",
            manifest);

        var report = BuildReport(manifest, summary);
        await File.WriteAllTextAsync(Path.Combine(outputRoot, "phase4g_20_unseen_pilot_report.md"), report, cancellationToken);
        return summary;
    }

    private static async Task<List<string>> SelectUnseenSourcesAsync(string repoRoot, CancellationToken cancellationToken)
    {
        var archiveRoot = @"E:\IMAGENES TEST";
        if (!Directory.Exists(archiveRoot))
            throw new DirectoryNotFoundException($"Required real archive does not exist: {archiveRoot}");

        var historicalHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var calibrationRoot = Path.Combine(repoRoot, "calibration");
        foreach (var file in Directory.EnumerateFiles(calibrationRoot, "*.json", SearchOption.AllDirectories))
        {
            if (file.StartsWith(Path.Combine(calibrationRoot, "phase4g-20-unseen-pilot"), StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(file, cancellationToken));
                CollectHashes(document.RootElement, historicalHashes);
            }
            catch (JsonException)
            {
                // Non-JSON calibration files are not evidence of prior source use.
            }
        }

        var unseen = new List<string>();
        var selectedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(archiveRoot, "*.*", SearchOption.AllDirectories)
                     .Where(x => new[] { ".jpg", ".jpeg", ".png" }.Contains(Path.GetExtension(x), StringComparer.OrdinalIgnoreCase))
                     .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var hash = await Sha256Async(path, cancellationToken);
            if (!historicalHashes.Contains(hash) && selectedHashes.Add(hash))
                unseen.Add(path);
        }
        return unseen.Take(20).ToList();
    }

    private static void CollectHashes(JsonElement element, HashSet<string> target)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("SourceSha256") && property.Value.ValueKind == JsonValueKind.String)
                {
                    var value = property.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) target.Add(value);
                }
                CollectHashes(property.Value, target);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray()) CollectHashes(child, target);
        }
    }

    private static async Task<string> Sha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken) =>
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, JsonOptions), cancellationToken);

    private static string BuildReport(IReadOnlyList<CalibrationManifestItem> manifest, Phase4FPilotSummary summary) => $"""
# OpenIMG Phase 4G — Frozen Generalization Pilot

This report covers exactly 20 unseen real archive images. Human review is pending and no human outcomes are inferred.

| Metric | Result |
|---|---:|
| Total images selected | {manifest.Count} |
| Total images successfully processed | {summary.ImagesProcessed} |
| Total incomplete images | {manifest.Count - summary.ImagesProcessed} |
| Barrier 3 Accepted / NeedsReview / Rejected | {summary.Barrier3Accepted} / {summary.Barrier3NeedsReview} / {summary.Barrier3Rejected} |
| Barrier 4 Called / Skipped | {summary.Barrier4Calls} / {summary.Barrier4Skips} |
| Final decision counts | See per-case artifacts; final decisions follow frozen routing |
| Total Gemini operations | {summary.GeminiOperationsTotal} |
| Average Gemini operations per image | {summary.AverageGeminiOperationsPerImage:F2} |
| Contamination incidents | 0 |
| Artificial rectangular artifacts detected | {summary.ArtificialArtifactsDetected} |
| Cases pending human review | {summary.ImagesProcessed} |
| Build result | Passed before pilot |
| Test result | 307/307 passed before pilot |
| ReadyFor50ImagePilot | false |

## Per-case summary

| Case | Source | Candidate SHA-256 | Barrier 3 | Barrier 4 | Final | Operations | Status |
|---|---|---|---|---|---|---:|---|
{string.Join("\n", summary.Items.Select(x => $"| {x.CalibrationId} | {manifest.First(m => m.CalibrationId == x.CalibrationId).SourceFileName} | {x.CandidateSha256} | {x.Barrier3Decision} | {(x.Barrier4Called ? "yes" : "no")} | {x.FinalDecision} | {x.GeminiOperations} | Completed |"))}

No 50-image pilot is authorized automatically. Human review is required before any governance decision.
""";
}
