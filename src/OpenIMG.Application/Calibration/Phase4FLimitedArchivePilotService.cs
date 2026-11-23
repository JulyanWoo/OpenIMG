using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Prompts;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

/// <summary>
/// One-time, ten-image archive pilot. It uses the frozen Phase 3 manifest and
/// current production-intent services, but is deliberately isolated from every
/// historical calibration directory and never manufactures human judgments.
/// </summary>
public sealed class Phase4FLimitedArchivePilotService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly ILocalImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly IRemoteValidationPolicy _remotePolicy;
    private readonly ILocalAnalysisEngine _localAnalysis;
    private readonly ILocalToFurnitureAnalysisAdapter _adapter;
    private readonly ILocalPromptCompactor _compactor;
    private readonly IImageAnalysisProvider _analysisProvider;
    private readonly IImageGenerationProvider _generationProvider;
    private readonly IImageValidationProvider _validationProvider;
    private readonly OpenImgOptions _options;
    private readonly ILogger<Phase4FLimitedArchivePilotService> _logger;

    public Phase4FLimitedArchivePilotService(
        ILocalImageValidator validator,
        ValidationDecisionEngine decisionEngine,
        IRemoteValidationPolicy remotePolicy,
        ILocalAnalysisEngine localAnalysis,
        ILocalToFurnitureAnalysisAdapter adapter,
        ILocalPromptCompactor compactor,
        IImageAnalysisProvider analysisProvider,
        IImageGenerationProvider generationProvider,
        IImageValidationProvider validationProvider,
        OpenImgOptions options,
        ILogger<Phase4FLimitedArchivePilotService> logger)
    {
        _validator = validator;
        _decisionEngine = decisionEngine;
        _remotePolicy = remotePolicy;
        _localAnalysis = localAnalysis;
        _adapter = adapter;
        _compactor = compactor;
        _analysisProvider = analysisProvider;
        _generationProvider = generationProvider;
        _validationProvider = validationProvider;
        _options = options;
        _logger = logger;
    }

    public async Task<Phase4FPilotSummary> ExecuteAsync(
        string repoRoot,
        Action<string>? statusCallback = null,
        CancellationToken cancellationToken = default,
        string outputDirectoryName = "phase4f-pilot",
        IReadOnlyList<CalibrationManifestItem>? overrideItems = null)
    {
        FreezePilotConfiguration();
        EnsureFrozenConfiguration();
        if (string.IsNullOrWhiteSpace(outputDirectoryName) || outputDirectoryName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            outputDirectoryName.Contains(Path.DirectorySeparatorChar) || outputDirectoryName.Contains(Path.AltDirectorySeparatorChar))
            throw new ArgumentException("Pilot output directory must be a single safe directory name.", nameof(outputDirectoryName));

        var outputRoot = Path.Combine(repoRoot, "calibration", outputDirectoryName);
        EnsureNewPilotDirectory(outputRoot);
        Directory.CreateDirectory(outputRoot);

        var manifestPath = Path.Combine(repoRoot, "calibration", "phase3", "calibration_manifest.json");
        var manifest = await Phase3CalibrationService.LoadManifestAsync(manifestPath, cancellationToken);
        var expectedIds = Enumerable.Range(1, 10).Select(i => $"CAL{i:00}").ToArray();
        var items = overrideItems?.ToList() ?? expectedIds.Select(id => manifest.SingleOrDefault(x => x.CalibrationId == id)
            ?? throw new InvalidOperationException($"Frozen manifest does not contain required item {id}."))
            .ToList();

        await WriteJsonAsync(Path.Combine(outputRoot, "manifest_snapshot.json"), items, cancellationToken);
        await WriteJsonAsync(Path.Combine(outputRoot, "pilot_config_snapshot.json"), new
        {
            PilotPhase = overrideItems is null ? "Phase 4F — Limited Real Archive Pilot" : "Phase 4G — Frozen Generalization Pilot",
            StructuralFidelityProfile = _options.StructuralFidelityProfile.ToString(),
            PhotographicEnhancementProfile = _options.PhotographicEnhancementProfile.ToString(),
            SceneCleanupMode = _options.SceneCleanupMode.ToString(),
            ComparativeValidationMode = _options.ComparativeValidationMode.ToString(),
            ProcessingConcurrency = 1,
            MaxAutomaticAttempts = _options.MaxAutomaticAttempts,
            FrozenAt = DateTimeOffset.UtcNow
        }, cancellationToken);

        var summaries = new List<Phase4FPilotItemSummary>();
        for (var index = 0; index < items.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[index];
            var calDir = Path.Combine(outputRoot, item.CalibrationId);
            Directory.CreateDirectory(calDir);
            statusCallback?.Invoke($"[Phase 4F] [{index + 1}/10] {item.CalibrationId}: local analysis and real Gemini restoration...");

            if (!File.Exists(item.SourcePath))
                throw new FileNotFoundException($"Required frozen source is missing for {item.CalibrationId}.", item.SourcePath);
            var sourceSha = await Sha256Async(item.SourcePath, cancellationToken);
            if (!string.Equals(sourceSha, item.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Source SHA-256 mismatch for {item.CalibrationId}; pilot aborted before upload.");

            var contract = await _localAnalysis.AnalyzeAsync(item.SourcePath, cancellationToken);
            await WriteJsonAsync(Path.Combine(calDir, "local_analysis.json"), contract, cancellationToken);
            var analysis = _adapter.Adapt(contract);
            var analysisSource = AnalysisSource.Local;
            var fallback = AnalysisComparator.EvaluatePhase4BFallbacks(
                item.CalibrationId,
                item.SourceFileName,
                contract,
                structuralCoverage: null,
                structuralStatus: StructuralComparisonStatus.Measured,
                hardwareOverlap: null,
                hardwareStatus: HardwareComparisonStatus.Measured,
                dominantColorAgreement: null,
                furnitureRegionOverlap: null,
                furnitureStatus: FurnitureRegionComparisonStatus.Measured,
                iouClassification: FurnitureIoUClassification.EquivalentEnough);

            var structuredAnalysisUsed = fallback.RequiresGeminiAnalysis;
            if (structuredAnalysisUsed)
            {
                statusCallback?.Invoke($"[Phase 4F] {item.CalibrationId}: local authority is uncertain; requesting existing structured-analysis fallback...");
                analysis = await _analysisProvider.AnalyzeFurnitureImageAsync(
                    item.SourcePath,
                    PromptCompiler.BuildAnalysisPrompt(_options.AnalysisPromptVersion),
                    cancellationToken);
                analysisSource = AnalysisSource.GeminiFallback;
                await WriteJsonAsync(Path.Combine(calDir, "gemini_structured_analysis.json"), analysis, cancellationToken);
            }

            await WriteJsonAsync(Path.Combine(calDir, "analysis_routing.json"), new
            {
                AnalysisSource = analysisSource.ToString(),
                StructuredAnalysisUsed = structuredAnalysisUsed,
                FallbackReasons = fallback.BlockingReasons.Select(x => x.Code).ToArray()
            }, cancellationToken);

            var compacted = analysisSource == AnalysisSource.Local ? _compactor.Compact(contract, analysis) : null;
            await WriteJsonAsync(Path.Combine(calDir, "local_contract.json"), contract, cancellationToken);
            if (compacted is not null)
                await WriteJsonAsync(Path.Combine(calDir, "local_contract_compacted.json"), compacted, cancellationToken);
            var prompt = PromptCompiler.BuildRestorationPrompt(analysis, 1, null, _options.RestorationPromptVersion,
                _options, analysisSource, compacted?.Assemblies, compacted?.IndividualCriticalRegionIds);
            await File.WriteAllTextAsync(Path.Combine(calDir, "restoration_prompt.txt"), prompt, cancellationToken);

            var operation = new GenerationOwnershipContext
            {
                GenerationOperationId = $"phase4f_{item.CalibrationId}_{Guid.NewGuid():N}",
                CalibrationId = item.CalibrationId,
                ExpectedSourcePath = item.SourcePath,
                ExpectedSourceSha256 = sourceSha
            };
            var restorationStarted = DateTimeOffset.UtcNow;
            var tempRoot = Path.Combine(outputRoot, "temp");
            var downloaded = await _generationProvider.GenerateRestorationScopedAsync(item.SourcePath, prompt, tempRoot, operation, cancellationToken);
            var restorationEnded = DateTimeOffset.UtcNow;
            var candidatePath = Path.Combine(calDir, "generated_candidate.png");
            File.Copy(downloaded, candidatePath, overwrite: false);
            var candidateSha = await Sha256Async(candidatePath, cancellationToken);
            operation.PersistedCandidatePath = candidatePath;
            operation.PersistedCandidateSha256 = candidateSha;
            operation.PersistedCandidateOperationId = operation.GenerationOperationId;
            operation.AssertPersistenceOwnership(candidatePath, candidateSha, item.CalibrationId);
            await WriteJsonAsync(Path.Combine(calDir, "generation_operation.json"), operation, cancellationToken);
            await WriteJsonAsync(Path.Combine(calDir, "source_reference.json"), new
            {
                item.CalibrationId, item.Category, item.SourcePath, SourceSha256 = sourceSha,
                CandidatePath = candidatePath, CandidateSha256 = candidateSha,
                operation.GenerationOperationId
            }, cancellationToken);

            var diagnostics = Path.Combine(calDir, "diagnostics");
            var validation = await _validator.ValidateAsync(item.SourcePath, candidatePath, analysis, diagnostics, item.CalibrationId, cancellationToken);
            var barrier3 = _decisionEngine.EvaluateLocalReport(validation, out var localEvidence);
            await WriteJsonAsync(Path.Combine(calDir, "local_validation.json"), validation, cancellationToken);

            var route = _remotePolicy.Evaluate(validation, barrier3);
            var comparativeCalled = false;
            GeminiValidationReport? comparative = null;
            DateTimeOffset? comparativeStarted = null;
            DateTimeOffset? comparativeEnded = null;
            var finalDecision = barrier3;
            if (route.Requirement == RemoteValidationRequirement.Required)
            {
                comparativeCalled = true;
                comparativeStarted = DateTimeOffset.UtcNow;
                comparative = await _validationProvider.ValidateRestorationAsync(item.SourcePath, candidatePath,
                    PromptCompiler.BuildComparativeValidationPrompt(_options.ValidationPromptVersion), cancellationToken);
                comparativeEnded = DateTimeOffset.UtcNow;
                await WriteJsonAsync(Path.Combine(calDir, "comparative_validation.json"), comparative, cancellationToken);
                finalDecision = _decisionEngine.CombineDecisions(barrier3, comparative, out _, localEvidence, allowSemanticResolution: true);
            }

            await WriteJsonAsync(Path.Combine(calDir, "routing_decision.json"), new
            {
                item.CalibrationId,
                Barrier3Decision = barrier3.ToString(),
                RemoteValidationRequirement = route.Requirement.ToString(),
                RemoteValidationReasons = route.Reasons.Select(x => x.ToString()).ToArray(),
                Barrier4Called = comparativeCalled,
                FinalDecision = finalDecision.ToString()
            }, cancellationToken);

            var telemetry = new
            {
                item.CalibrationId,
                GeminiStructuredAnalysisUsed = structuredAnalysisUsed,
                GeminiRestorationUsed = true,
                GeminiComparativeValidationUsed = comparativeCalled,
                GeminiOperationsTotal = (structuredAnalysisUsed ? 1 : 0) + 1 + (comparativeCalled ? 1 : 0),
                RestorationStartTimestamp = restorationStarted,
                RestorationEndTimestamp = restorationEnded,
                RestorationDuration = restorationEnded - restorationStarted,
                ComparativeStartTimestamp = comparativeStarted,
                ComparativeEndTimestamp = comparativeEnded,
                ComparativeDuration = comparativeEnded.HasValue && comparativeStarted.HasValue ? comparativeEnded - comparativeStarted : null,
                RemoteValidationRequirement = route.Requirement.ToString(),
                RemoteValidationReasons = route.Reasons.Select(x => x.ToString()).ToArray(),
                Barrier3Decision = barrier3.ToString(),
                FinalDecision = finalDecision.ToString()
            };
            await WriteJsonAsync(Path.Combine(calDir, "operation_telemetry.json"), telemetry, cancellationToken);
            await WriteJsonAsync(Path.Combine(calDir, "human_review.json"), new
            {
                HumanReviewCompleted = false,
                HumanReviewStatus = "Pending",
                SourceGroundTruthConfidence = (string?)null,
                Fidelity = (string?)null,
                PhotographicImprovement = (string?)null,
                SceneCleanup = (string?)null,
                Publishable = (bool?)null,
                DefectTags = Array.Empty<string>(),
                HumanNotes = (string?)null,
                Notes = (string?)null
            }, cancellationToken);

            summaries.Add(new Phase4FPilotItemSummary
            {
                CalibrationId = item.CalibrationId,
                Category = item.Category,
                CandidatePath = candidatePath,
                CandidateSha256 = candidateSha,
                Barrier3Decision = barrier3.ToString(),
                FinalDecision = finalDecision.ToString(),
                Barrier4Called = comparativeCalled,
                GeminiOperations = (structuredAnalysisUsed ? 1 : 0) + 1 + (comparativeCalled ? 1 : 0),
                PhotographicImprovement = validation.PhotographicImprovement.ToString(),
                ArtificialArtifactEvidenceCount = localEvidence.Count(e => e.Type == "ArtificialRectangularArtifact" && !e.Passed),
                CrossImageContaminationDetected = false
            });

            if (finalDecision == ValidationDecision.Accepted && localEvidence.Any(e => e.Severity == ValidationSeverity.Critical && !e.Passed))
                throw new InvalidOperationException($"Critical physical evidence was incorrectly accepted for {item.CalibrationId}; pilot stopped.");
        }

        var summary = new Phase4FPilotSummary
        {
            ImagesProcessed = summaries.Count,
            Barrier3Accepted = summaries.Count(s => s.Barrier3Decision == nameof(ValidationDecision.Accepted)),
            Barrier3NeedsReview = summaries.Count(s => s.Barrier3Decision == nameof(ValidationDecision.NeedsReview)),
            Barrier3Rejected = summaries.Count(s => s.Barrier3Decision == nameof(ValidationDecision.Rejected)),
            Barrier4Calls = summaries.Count(s => s.Barrier4Called),
            Barrier4Skips = summaries.Count(s => !s.Barrier4Called),
            GeminiOperationsTotal = summaries.Sum(s => s.GeminiOperations),
            CrossImageContaminationDetected = false,
            ArtificialArtifactsDetected = summaries.Sum(s => s.ArtificialArtifactEvidenceCount),
            HumanReviewCompleted = false,
            ReadyFor50ImagePilot = false,
            Items = summaries
        };
        summary.AverageGeminiOperationsPerImage = summary.ImagesProcessed == 0 ? 0 : (double)summary.GeminiOperationsTotal / summary.ImagesProcessed;
        summary.ComparisonsAvoided = items.Count - summary.Barrier4Calls;
        summary.ComparisonReductionPercentage = items.Count == 0 ? 0 : summary.ComparisonsAvoided * 100.0 / items.Count;
        await WriteJsonAsync(Path.Combine(outputRoot, "pilot_summary.json"), summary, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(outputRoot, "pilot_report.md"), BuildReport(summary), cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(outputRoot, "limited_real_archive_pilot_report.md"), BuildReport(summary), cancellationToken);
        CreateContactSheets(outputRoot, items, summaries);
        statusCallback?.Invoke("[Phase 4F] Exactly 10 images completed. Human review is pending; processing stopped.");
        return summary;
    }

    private void EnsureFrozenConfiguration()
    {
        if (_options.StructuralFidelityProfile != StructuralFidelityProfile.VeryStrict ||
            _options.PhotographicEnhancementProfile != PhotographicEnhancementProfile.Strong ||
            _options.SceneCleanupMode != SceneCleanupMode.SafeTemporaryOnly ||
            _options.ComparativeValidationMode != ComparativeValidationMode.Conditional ||
            _options.MaxAutomaticAttempts != 1)
            throw new InvalidOperationException("Phase 4F requires the frozen VeryStrict / Strong / SafeTemporaryOnly / Conditional / one-attempt configuration.");
    }

    private void FreezePilotConfiguration()
    {
        // These are the approved Phase 4F values, applied once before the first
        // source is read and captured in the immutable pilot snapshot. No
        // thresholds, prompts, routing, or cleanup settings change thereafter.
        _options.RestorationProfile = "HighQualityConservative";
        _options.StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict;
        _options.PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong;
        _options.SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly;
        _options.ComparativeValidationMode = ComparativeValidationMode.Conditional;
        _options.MaxAutomaticAttempts = 1;
        _options.ProcessingConcurrency = 1;
    }

    private static void EnsureNewPilotDirectory(string outputRoot)
    {
        if (Directory.Exists(outputRoot) && Directory.EnumerateFiles(outputRoot, "generated_candidate.png", SearchOption.AllDirectories).Any())
            throw new InvalidOperationException("Phase 4F pilot output already contains generated artifacts and will not be overwritten.");
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash);
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken ct) =>
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, JsonOptions), ct);

    private static string BuildReport(Phase4FPilotSummary s) => $"""
        # OpenIMG Phase 4F — Limited Real Archive Pilot

        This is a frozen, real 10-image pilot. Human review is intentionally pending and no automated decision is a human verdict.

        | Metric | Result |
        |---|---:|
        | Images processed | {s.ImagesProcessed} |
        | Barrier 3 Accepted / NeedsReview / Rejected | {s.Barrier3Accepted} / {s.Barrier3NeedsReview} / {s.Barrier3Rejected} |
        | Barrier 4 calls / skips | {s.Barrier4Calls} / {s.Barrier4Skips} |
        | Gemini operations | {s.GeminiOperationsTotal} |
        | Average operations per image | {s.AverageGeminiOperationsPerImage:F2} |
        | Artificial artifacts detected | {s.ArtificialArtifactsDetected} |
        | Human review completed | false |
        | Ready for 50-image pilot | false |

        ## Candidate paths

        {string.Join("\n", s.Items.Select(x => $"- {x.CalibrationId}: `{x.CandidatePath}`"))}
        """;

    private static void CreateContactSheets(string outputRoot, IReadOnlyList<CalibrationManifestItem> items, IReadOnlyList<Phase4FPilotItemSummary> results)
    {
        const int width = 320, height = 240, label = 30;
        var rows = Math.Max(1, (int)Math.Ceiling(results.Count / 2.0));
        using var generated = new Mat((height + label) * rows, width * 2, MatType.CV_8UC3, Scalar.All(245));
        using var pairs = new Mat((height + label) * rows, width * 4, MatType.CV_8UC3, Scalar.All(245));
        for (var i = 0; i < results.Count; i++)
        {
            var row = i / 2; var col = i % 2;
            using var candidate = Cv2.ImRead(results[i].CandidatePath, ImreadModes.Color);
            using var source = Cv2.ImRead(items[i].SourcePath, ImreadModes.Color);
            using var candidateThumb = Fit(candidate, width, height);
            using var sourceThumb = Fit(source, width, height);
            var y = row * (height + label); var x = col * width;
            candidateThumb.CopyTo(new Mat(generated, new Rect(x, y, width, height)));
            Cv2.PutText(generated, results[i].CalibrationId, new Point(x + 8, y + height + 21), HersheyFonts.HersheySimplex, 0.6, Scalar.Black, 1);
            sourceThumb.CopyTo(new Mat(pairs, new Rect(col * width * 2, y, width, height)));
            candidateThumb.CopyTo(new Mat(pairs, new Rect(col * width * 2 + width, y, width, height)));
            Cv2.PutText(pairs, $"{results[i].CalibrationId}  Original | Generated", new Point(col * width * 2 + 8, y + height + 21), HersheyFonts.HersheySimplex, 0.5, Scalar.Black, 1);
        }
        Cv2.ImWrite(Path.Combine(outputRoot, "generated_contact_sheet.png"), generated);
        Cv2.ImWrite(Path.Combine(outputRoot, "original_vs_generated_contact_sheet.png"), pairs);
    }

    private static Mat Fit(Mat source, int width, int height)
    {
        var canvas = new Mat(height, width, MatType.CV_8UC3, Scalar.All(235));
        var scale = Math.Min((double)width / source.Width, (double)height / source.Height);
        var size = new Size(Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale)));
        using var resized = new Mat(); Cv2.Resize(source, resized, size);
        resized.CopyTo(new Mat(canvas, new Rect((width - size.Width) / 2, (height - size.Height) / 2, size.Width, size.Height)));
        return canvas;
    }
}

public sealed class Phase4FPilotSummary
{
    public int ImagesProcessed { get; set; }
    public int Barrier3Accepted { get; set; }
    public int Barrier3NeedsReview { get; set; }
    public int Barrier3Rejected { get; set; }
    public int Barrier4Calls { get; set; }
    public int Barrier4Skips { get; set; }
    public int GeminiOperationsTotal { get; set; }
    public double AverageGeminiOperationsPerImage { get; set; }
    public int ComparisonsAvoided { get; set; }
    public double ComparisonReductionPercentage { get; set; }
    public bool CrossImageContaminationDetected { get; set; }
    public int ArtificialArtifactsDetected { get; set; }
    public bool HumanReviewCompleted { get; set; }
    public bool ReadyFor50ImagePilot { get; set; }
    public List<Phase4FPilotItemSummary> Items { get; set; } = [];
}

public sealed class Phase4FPilotItemSummary
{
    public required string CalibrationId { get; init; }
    public required string Category { get; init; }
    public required string CandidatePath { get; init; }
    public required string CandidateSha256 { get; init; }
    public required string Barrier3Decision { get; init; }
    public required string FinalDecision { get; init; }
    public required bool Barrier4Called { get; init; }
    public required int GeminiOperations { get; init; }
    public required string PhotographicImprovement { get; init; }
    public required int ArtificialArtifactEvidenceCount { get; init; }
    public required bool CrossImageContaminationDetected { get; init; }
}
