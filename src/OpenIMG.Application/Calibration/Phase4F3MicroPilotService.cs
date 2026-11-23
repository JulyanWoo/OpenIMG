using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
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
/// Phase 4F.3 Micro-Pilot Service.
/// Runs exactly four target cases: CAL01, CAL05, CAL06, CAL10.
/// Frozen positive regressions (CAL02, CAL03, CAL04, CAL07, CAL08, CAL09) are strictly frozen and never regenerated.
/// One fresh Gemini restoration maximum per case; no automatic retry.
/// </summary>
public sealed class Phase4F3MicroPilotService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string[] MicroPilotTargetIds = { "CAL01", "CAL05", "CAL06", "CAL10" };
    private static readonly string[] FrozenPositiveRegressionIds = { "CAL02", "CAL03", "CAL04", "CAL07", "CAL08", "CAL09" };

    private readonly ILocalImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly IRemoteValidationPolicy _remotePolicy;
    private readonly ILocalAnalysisEngine _localAnalysis;
    private readonly ILocalToFurnitureAnalysisAdapter _adapter;
    private readonly ILocalPromptCompactor _compactor;
    private readonly IImageAnalysisProvider _analysisProvider;
    private readonly IImageGenerationProvider _generationProvider;
    private readonly IImageValidationProvider _validationProvider;
    private readonly Phase4F3PreflightService _preflightService;
    private readonly OpenImgOptions _options;
    private readonly ILogger<Phase4F3MicroPilotService> _logger;

    public Phase4F3MicroPilotService(
        ILocalImageValidator validator,
        ValidationDecisionEngine decisionEngine,
        IRemoteValidationPolicy remotePolicy,
        ILocalAnalysisEngine localAnalysis,
        ILocalToFurnitureAnalysisAdapter adapter,
        ILocalPromptCompactor compactor,
        IImageAnalysisProvider analysisProvider,
        IImageGenerationProvider generationProvider,
        IImageValidationProvider validationProvider,
        Phase4F3PreflightService preflightService,
        OpenImgOptions options,
        ILogger<Phase4F3MicroPilotService> logger)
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
        _preflightService = preflightService;
        _options = options;
        _logger = logger;
    }

    public async Task<Phase4F3MicroPilotSummary> ExecuteAsync(
        string repoRoot,
        Action<string>? statusCallback = null,
        CancellationToken cancellationToken = default)
    {
        // 1. Preflight Safety Gate: Verify all historical requirements before touching Gemini
        statusCallback?.Invoke("[Phase 4F.3] Running preflight historical validation gate...");
        var preflightResult = await _preflightService.ExecutePreflightAsync(repoRoot, cancellationToken);
        if (!preflightResult.ReadyForMicroPilot)
        {
            throw new InvalidOperationException(
                "Pre-live safety gate FAILED. ReadyForMicroPilot is false. Live Gemini operations are strictly blocked.");
        }

        statusCallback?.Invoke("[Phase 4F.3] Pre-live safety gate passed (ReadyForMicroPilot=true). Initializing micro-pilot...");

        // 2. Ensure frozen settings
        FreezePilotConfiguration();

        var outputRoot = Path.Combine(repoRoot, "calibration", "phase4f3");
        Directory.CreateDirectory(outputRoot);

        var manifestPath = Path.Combine(repoRoot, "calibration", "phase3", "calibration_manifest.json");
        var manifest = await Phase3CalibrationService.LoadManifestAsync(manifestPath, cancellationToken);

        var targetItems = MicroPilotTargetIds
            .Select(id => manifest.SingleOrDefault(x => x.CalibrationId == id)
                ?? throw new InvalidOperationException($"Frozen manifest missing target item {id}."))
            .ToList();

        await WriteJsonAsync(Path.Combine(outputRoot, "micro_pilot_manifest.json"), targetItems, cancellationToken);
        await WriteJsonAsync(Path.Combine(outputRoot, "micro_pilot_config.json"), new
        {
            PilotPhase = "Phase 4F.3 — Unsupported Physical Additions, Protected Negative Space & Cleanup Separation",
            Targets = MicroPilotTargetIds,
            FrozenRegressions = FrozenPositiveRegressionIds,
            StructuralFidelityProfile = _options.StructuralFidelityProfile.ToString(),
            PhotographicEnhancementProfile = _options.PhotographicEnhancementProfile.ToString(),
            SceneCleanupMode = _options.SceneCleanupMode.ToString(),
            ComparativeValidationMode = _options.ComparativeValidationMode.ToString(),
            MaxAttemptsPerCase = 1,
            StartedAt = DateTimeOffset.UtcNow
        }, cancellationToken);

        var summaries = new List<Phase4F3MicroPilotCaseResult>();

        for (var index = 0; index < targetItems.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = targetItems[index];
            var calDir = Path.Combine(outputRoot, item.CalibrationId);
            Directory.CreateDirectory(calDir);

            statusCallback?.Invoke($"[Phase 4F.3] [{index + 1}/{targetItems.Count}] {item.CalibrationId}: starting live operation...");

            if (!File.Exists(item.SourcePath))
                throw new FileNotFoundException($"Required frozen source missing for {item.CalibrationId}.", item.SourcePath);

            var sourceSha = await Sha256Async(item.SourcePath, cancellationToken);
            if (!string.Equals(sourceSha, item.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Source SHA-256 mismatch for {item.CalibrationId}; aborting before upload.");

            // Local analysis & contract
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
                statusCallback?.Invoke($"[Phase 4F.3] {item.CalibrationId}: local authority uncertain; requesting structured-analysis fallback...");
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
            var prompt = PromptCompiler.BuildRestorationPrompt(analysis, 1, null, _options.RestorationPromptVersion,
                _options, analysisSource, compacted?.Assemblies, compacted?.IndividualCriticalRegionIds);
            await File.WriteAllTextAsync(Path.Combine(calDir, "restoration_prompt.txt"), prompt, cancellationToken);

            // Fresh explicit generation context (Part 22: fresh chat, source SHA ownership, GenerationOperationId, download ownership)
            var operation = new GenerationOwnershipContext
            {
                GenerationOperationId = $"phase4f3_{item.CalibrationId}_{Guid.NewGuid():N}",
                CalibrationId = item.CalibrationId,
                ExpectedSourcePath = item.SourcePath,
                ExpectedSourceSha256 = sourceSha
            };

            var restorationStarted = DateTimeOffset.UtcNow;
            var tempRoot = Path.Combine(outputRoot, "temp");
            var downloaded = await _generationProvider.GenerateRestorationScopedAsync(item.SourcePath, prompt, tempRoot, operation, cancellationToken);
            var restorationEnded = DateTimeOffset.UtcNow;

            var candidatePath = Path.Combine(calDir, "generated_candidate.png");
            File.Copy(downloaded, candidatePath, overwrite: true);
            var candidateSha = await Sha256Async(candidatePath, cancellationToken);

            operation.PersistedCandidatePath = candidatePath;
            operation.PersistedCandidateSha256 = candidateSha;
            operation.PersistedCandidateOperationId = operation.GenerationOperationId;
            operation.AssertPersistenceOwnership(candidatePath, candidateSha, item.CalibrationId);

            await WriteJsonAsync(Path.Combine(calDir, "generation_operation.json"), operation, cancellationToken);
            await WriteJsonAsync(Path.Combine(calDir, "source_reference.json"), new
            {
                item.CalibrationId,
                item.Category,
                item.SourcePath,
                SourceSha256 = sourceSha,
                CandidatePath = candidatePath,
                CandidateSha256 = candidateSha,
                operation.GenerationOperationId
            }, cancellationToken);

            // Local Validation (Barrier 3) including Negative Space & Unsupported Physical Addition Detection
            var diagnostics = Path.Combine(calDir, "diagnostics");
            var validation = await _validator.ValidateAsync(item.SourcePath, candidatePath, analysis, diagnostics, item.CalibrationId, cancellationToken);
            var barrier3 = _decisionEngine.EvaluateLocalReport(validation, out var localEvidence, out var explanation);
            await WriteJsonAsync(Path.Combine(calDir, "local_validation.json"), validation, cancellationToken);

            // Remote Validation Policy (Barrier 4)
            var route = _remotePolicy.Evaluate(validation, barrier3);
            var comparativeCalled = false;
            GeminiValidationReport? comparative = null;
            DateTimeOffset? comparativeStarted = null;
            DateTimeOffset? comparativeEnded = null;
            var finalDecision = barrier3;

            if (route.Requirement == RemoteValidationRequirement.Required)
            {
                statusCallback?.Invoke($"[Phase 4F.3] {item.CalibrationId}: Barrier 3 is NeedsReview; escalating to Barrier 4 comparative validation...");
                comparativeCalled = true;
                comparativeStarted = DateTimeOffset.UtcNow;
                comparative = await _validationProvider.ValidateRestorationAsync(
                    item.SourcePath,
                    candidatePath,
                    PromptCompiler.BuildComparativeValidationPrompt(_options.ValidationPromptVersion),
                    cancellationToken);
                comparativeEnded = DateTimeOffset.UtcNow;
                await WriteJsonAsync(Path.Combine(calDir, "comparative_validation.json"), comparative, cancellationToken);
                finalDecision = _decisionEngine.CombineDecisions(barrier3, comparative, out _, localEvidence, allowSemanticResolution: true);
            }
            else
            {
                statusCallback?.Invoke($"[Phase 4F.3] {item.CalibrationId}: Barrier 4 {route.Requirement} ({string.Join(", ", route.Reasons)})");
            }

            await WriteJsonAsync(Path.Combine(calDir, "routing_decision.json"), new
            {
                item.CalibrationId,
                Barrier3Decision = barrier3.ToString(),
                RemoteValidationRequirement = route.Requirement.ToString(),
                RemoteValidationReasons = route.Reasons.Select(x => x.ToString()).ToArray(),
                Barrier4Called = comparativeCalled,
                FinalDecision = finalDecision.ToString(),
                Explanation = explanation.PrimaryDecisionReasons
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
                ComparativeDuration = comparativeEnded.HasValue && comparativeStarted.HasValue ? comparativeEnded - comparativeStarted : null
            };
            await WriteJsonAsync(Path.Combine(calDir, "telemetry.json"), telemetry, cancellationToken);

            summaries.Add(new Phase4F3MicroPilotCaseResult
            {
                CalibrationId = item.CalibrationId,
                CandidatePath = candidatePath,
                CandidateSha256 = candidateSha,
                Barrier3Decision = barrier3,
                Barrier4Called = comparativeCalled,
                FinalDecision = finalDecision,
                HasUnsupportedPhysicalAddition = validation.HasUnsupportedPhysicalAddition,
                HasProtectedNegativeSpaceViolation = validation.HasProtectedNegativeSpaceViolation,
                UnsupportedAdditionsCount = validation.UnsupportedAdditions.Count,
                NegativeSpaceViolationsCount = validation.NegativeSpaceViolations.Count,
                CleanupCompletionStatus = validation.CleanupCompletionStatus,
                GeminiOperationsCount = telemetry.GeminiOperationsTotal
            });

            statusCallback?.Invoke($"[Phase 4F.3] {item.CalibrationId} complete. Barrier3={barrier3}, Barrier4Called={comparativeCalled}, Final={finalDecision}.");
        }

        var overallSummary = new Phase4F3MicroPilotSummary
        {
            Cases = summaries,
            TotalGeminiOperations = summaries.Sum(s => s.GeminiOperationsCount),
            CompletedAt = DateTimeOffset.UtcNow,
            HumanReviewPending = true,
            ReadyFor50ImagePilot = false
        };

        await WriteJsonAsync(Path.Combine(outputRoot, "micro_pilot_summary.json"), overallSummary, cancellationToken);
        return overallSummary;
    }

    private void FreezePilotConfiguration()
    {
        _options.RestorationProfile = "HighQualityConservative";
        _options.StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict;
        _options.PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong;
        _options.SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly;
        _options.ComparativeValidationMode = ComparativeValidationMode.Conditional;
        _options.ProcessingConcurrency = 1;
        _options.MaxAutomaticAttempts = 1;
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        var bytes = await sha.ComputeHashAsync(stream, ct);
        return Convert.ToHexString(bytes);
    }

    private static async Task WriteJsonAsync(string path, object value, CancellationToken ct)
    {
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions, ct);
    }
}

public class Phase4F3MicroPilotCaseResult
{
    public string CalibrationId { get; set; } = "";
    public string CandidatePath { get; set; } = "";
    public string CandidateSha256 { get; set; } = "";
    public ValidationDecision Barrier3Decision { get; set; }
    public bool Barrier4Called { get; set; }
    public ValidationDecision FinalDecision { get; set; }
    public bool HasUnsupportedPhysicalAddition { get; set; }
    public bool HasProtectedNegativeSpaceViolation { get; set; }
    public int UnsupportedAdditionsCount { get; set; }
    public int NegativeSpaceViolationsCount { get; set; }
    public CleanupCompletionStatus CleanupCompletionStatus { get; set; }
    public int GeminiOperationsCount { get; set; }
}

public class Phase4F3MicroPilotSummary
{
    public List<Phase4F3MicroPilotCaseResult> Cases { get; set; } = new();
    public int TotalGeminiOperations { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
    public bool HumanReviewPending { get; set; } = true;
    public bool ReadyFor50ImagePilot { get; set; } = false;
}
