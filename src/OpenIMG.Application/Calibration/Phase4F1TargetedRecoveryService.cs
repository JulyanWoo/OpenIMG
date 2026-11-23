using System.Security.Cryptography;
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

public sealed class Phase4F1TargetedRecoveryService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly ILocalImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly IRemoteValidationPolicy _remotePolicy;
    private readonly ILocalAnalysisEngine _localAnalysis;
    private readonly ILocalToFurnitureAnalysisAdapter _adapter;
    private readonly ILocalPromptCompactor _compactor;
    private readonly IImageGenerationProvider _generationProvider;
    private readonly IImageValidationProvider _validationProvider;
    private readonly OpenImgOptions _options;
    private readonly Phase4F1PreflightService _preflightService;
    private readonly ILogger<Phase4F1TargetedRecoveryService> _logger;

    public Phase4F1TargetedRecoveryService(
        ILocalImageValidator validator,
        ValidationDecisionEngine decisionEngine,
        IRemoteValidationPolicy remotePolicy,
        ILocalAnalysisEngine localAnalysis,
        ILocalToFurnitureAnalysisAdapter adapter,
        ILocalPromptCompactor compactor,
        IImageGenerationProvider generationProvider,
        IImageValidationProvider validationProvider,
        OpenImgOptions options,
        Phase4F1PreflightService preflightService,
        ILogger<Phase4F1TargetedRecoveryService> logger)
    {
        _validator = validator;
        _decisionEngine = decisionEngine;
        _remotePolicy = remotePolicy;
        _localAnalysis = localAnalysis;
        _adapter = adapter;
        _compactor = compactor;
        _generationProvider = generationProvider;
        _validationProvider = validationProvider;
        _options = options;
        _preflightService = preflightService;
        _logger = logger;
    }

    public async Task<Phase4F1RecoverySummary> ExecuteAsync(
        string repoRoot,
        Action<string>? statusCallback = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Starting Phase 4F.1 — Confidence-Gated Local Contract and Targeted Recovery");
        statusCallback?.Invoke("[Phase 4F.1] Executing Preflight Gate check for CAL02, CAL04, CAL05, CAL07, CAL08...");

        // Enforce Phase 4F.1 Profiles
        _options.RestorationProfile = "HighQualityConservative";
        _options.StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict;
        _options.PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong;
        _options.SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly;
        _options.ComparativeValidationMode = ComparativeValidationMode.Conditional;
        _options.MaxAutomaticAttempts = 1;

        // Part 14 & 15: Run Preflight Gate Check
        var targetIds = new[] { "CAL02", "CAL04", "CAL05", "CAL07", "CAL08" };
        var preflightResult = await _preflightService.ExecutePreflightAsync(repoRoot, targetIds, cancellationToken);
        if (!preflightResult.ReadyForTargetedLiveRerun)
        {
            _logger.LogError("Pre-live gate failed! Targeted live rerun aborted.");
            throw new InvalidOperationException("Pre-live gate returned false. Aborting live rerun per Part 15 requirement.");
        }

        statusCallback?.Invoke("[Phase 4F.1] Pre-live gate PASSED (ReadyForTargetedLiveRerun = true). Proceeding with targeted rerun...");

        var outputRoot = Path.Combine(repoRoot, "calibration", "phase4f1");
        Directory.CreateDirectory(outputRoot);

        var manifestPath = Path.Combine(repoRoot, "calibration", "phase3", "calibration_manifest.json");
        var manifest = await Phase3CalibrationService.LoadManifestAsync(manifestPath, cancellationToken);

        var items = targetIds.Select(id => manifest.Single(m => m.CalibrationId == id)).ToList();

        var itemSummaries = new List<Phase4F1ItemSummary>();
        var tempRoot = Path.Combine(outputRoot, "temp");
        Directory.CreateDirectory(tempRoot);

        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[i];
            var calDir = Path.Combine(outputRoot, item.CalibrationId);
            Directory.CreateDirectory(calDir);

            statusCallback?.Invoke($"[Phase 4F.1] [{i + 1}/{items.Count}] {item.CalibrationId}: Running targeted Gemini restoration...");

            // 1. Verify frozen source SHA
            if (!File.Exists(item.SourcePath))
                throw new FileNotFoundException($"Source image missing for {item.CalibrationId}", item.SourcePath);
            var sourceSha = await Sha256Async(item.SourcePath, cancellationToken);
            if (!string.Equals(sourceSha, item.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Source SHA mismatch for {item.CalibrationId}!");

            // 2. Perform fresh local deterministic analysis
            var contract = await _localAnalysis.AnalyzeAsync(item.SourcePath, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(calDir, "local_analysis.json"), JsonSerializer.Serialize(contract, JsonOptions), cancellationToken);

            var analysis = _adapter.Adapt(contract);
            var compacted = _compactor.Compact(contract, analysis);

            // 3. Compile prompt with Part 7 sections and supremacy clause
            var prompt = PromptCompiler.BuildRestorationPrompt(
                analysis,
                attemptNumber: 1,
                failureFeedback: null,
                version: _options.RestorationPromptVersion,
                options: _options,
                analysisSource: AnalysisSource.Local,
                assemblies: compacted.Assemblies,
                individualCriticalRegionIds: compacted.IndividualCriticalRegionIds);
            await File.WriteAllTextAsync(Path.Combine(calDir, "restoration_prompt.txt"), prompt, cancellationToken);

            // Part 13: Auditable contract authority record
            var authorityReport = new LocalContractAuthorityReport
            {
                CalibrationId = item.CalibrationId,
                SourceFileName = item.SourceFileName,
                HasLowCoverageEnvelope = contract.Conflicts.Any(c => c.ConflictType == "LowCoverageFurnitureEnvelope") || contract.FurnitureEnvelopeAuthority != ConstraintAuthority.Strict,
                HasColorConflict = contract.Conflicts.Any(c => c.ConflictType == "SemanticColorConflict"),
                HasClutterCandidate = contract.AuthorityRecords.Any(a => a.Authority is ConstraintAuthority.StrictCleanupAllowed or ConstraintAuthority.AdvisoryCleanupAllowed),
                Conflicts = contract.Conflicts,
                Constraints = contract.AuthorityRecords,
                StrictConstraints = contract.AuthorityRecords.Where(r => r.Authority == ConstraintAuthority.Strict).Select(r => r.PromptStatement).ToList(),
                AdvisoryObservations = contract.AuthorityRecords.Where(r => r.Authority is ConstraintAuthority.Advisory or ConstraintAuthority.AdvisoryCleanupAllowed).Select(r => r.PromptStatement).ToList(),
                UncertainConstraints = contract.AuthorityRecords.Where(r => r.Authority == ConstraintAuthority.Uncertain).Select(r => r.PromptStatement).ToList()
            };
            await File.WriteAllTextAsync(Path.Combine(calDir, "local_contract_authority.json"), JsonSerializer.Serialize(authorityReport, JsonOptions), cancellationToken);

            // 4. Scoped single Gemini generation with operation ownership
            var operation = new GenerationOwnershipContext
            {
                GenerationOperationId = $"phase4f1_{item.CalibrationId}_{Guid.NewGuid():N}",
                CalibrationId = item.CalibrationId,
                ExpectedSourcePath = item.SourcePath,
                ExpectedSourceSha256 = sourceSha
            };

            var restorationStart = DateTimeOffset.UtcNow;
            var downloadedCandidate = await _generationProvider.GenerateRestorationScopedAsync(item.SourcePath, prompt, tempRoot, operation, cancellationToken);
            var restorationEnd = DateTimeOffset.UtcNow;

            var candidatePath = Path.Combine(calDir, "generated_candidate.png");
            if (File.Exists(candidatePath)) File.Delete(candidatePath);
            File.Copy(downloadedCandidate, candidatePath, overwrite: false);
            var candidateSha = await Sha256Async(candidatePath, cancellationToken);

            operation.PersistedCandidatePath = candidatePath;
            operation.PersistedCandidateSha256 = candidateSha;
            operation.PersistedCandidateOperationId = operation.GenerationOperationId;
            operation.AssertPersistenceOwnership(candidatePath, candidateSha, item.CalibrationId);

            await File.WriteAllTextAsync(Path.Combine(calDir, "generation_operation.json"), JsonSerializer.Serialize(operation, JsonOptions), cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(calDir, "source_reference.json"), JsonSerializer.Serialize(new
            {
                item.CalibrationId,
                item.Category,
                item.SourcePath,
                SourceSha256 = sourceSha,
                CandidatePath = candidatePath,
                CandidateSha256 = candidateSha,
                operation.GenerationOperationId
            }, JsonOptions), cancellationToken);

            // 5. Barrier 3 local deterministic validation
            var diagnosticsDir = Path.Combine(calDir, "diagnostics");
            Directory.CreateDirectory(diagnosticsDir);
            var validation = await _validator.ValidateAsync(item.SourcePath, candidatePath, analysis, diagnosticsDir, item.CalibrationId, cancellationToken);
            var barrier3Decision = _decisionEngine.EvaluateLocalReport(validation, out var localEvidence);
            await File.WriteAllTextAsync(Path.Combine(calDir, "local_validation.json"), JsonSerializer.Serialize(validation, JsonOptions), cancellationToken);

            // 6. Barrier 4 conditional remote validation routing
            var routing = _remotePolicy.Evaluate(validation, barrier3Decision);
            var comparativeCalled = false;
            GeminiValidationReport? comparative = null;
            var finalDecision = barrier3Decision;

            if (routing.Requirement == RemoteValidationRequirement.Required)
            {
                comparativeCalled = true;
                statusCallback?.Invoke($"[Phase 4F.1] {item.CalibrationId}: Barrier 4 comparative validation required ({string.Join(", ", routing.Reasons)})...");
            comparative = await _validationProvider.ValidateRestorationAsync(item.SourcePath, candidatePath,
                    PromptCompiler.BuildComparativeValidationPrompt(_options.ValidationPromptVersion), cancellationToken);
                await File.WriteAllTextAsync(Path.Combine(calDir, "comparative_validation.json"), JsonSerializer.Serialize(comparative, JsonOptions), cancellationToken);
                finalDecision = _decisionEngine.CombineDecisions(barrier3Decision, comparative, out _, localEvidence, allowSemanticResolution: true);
            }

            await File.WriteAllTextAsync(Path.Combine(calDir, "routing_decision.json"), JsonSerializer.Serialize(new
            {
                item.CalibrationId,
                Barrier3Decision = barrier3Decision.ToString(),
                RemoteValidationRequirement = routing.Requirement.ToString(),
                RemoteValidationReasons = routing.Reasons.Select(r => r.ToString()).ToArray(),
                Barrier4Called = comparativeCalled,
                FinalDecision = finalDecision.ToString()
            }, JsonOptions), cancellationToken);

            await File.WriteAllTextAsync(Path.Combine(calDir, "operation_telemetry.json"), JsonSerializer.Serialize(new
            {
                item.CalibrationId,
                GeminiOperationsTotal = 1 + (comparativeCalled ? 1 : 0),
                RestorationDurationMs = (restorationEnd - restorationStart).TotalMilliseconds,
                Barrier3Decision = barrier3Decision.ToString(),
                FinalDecision = finalDecision.ToString()
            }, JsonOptions), cancellationToken);

            // Part 19: Human review pending record
            await File.WriteAllTextAsync(Path.Combine(calDir, "human_review.json"), JsonSerializer.Serialize(new
            {
                HumanReviewStatus = "Pending",
                CalibrationId = item.CalibrationId,
                OriginalImagePath = item.SourcePath,
                CandidateImagePath = candidatePath,
                Fidelity = (string?)null, // GOOD / BAD / UNCERTAIN
                PhotographicImprovement = (string?)null, // INSUFFICIENT / MODERATE / STRONG / EXCELLENT
                SceneCleanup = (string?)null, // GOOD / INCOMPLETE / UNSAFE / NOT_APPLICABLE
                Publishable = (bool?)null,
                Notes = (string?)null
            }, JsonOptions), cancellationToken);

            itemSummaries.Add(new Phase4F1ItemSummary
            {
                CalibrationId = item.CalibrationId,
                CandidatePath = candidatePath,
                CandidateSha256 = candidateSha,
                Barrier3Decision = barrier3Decision.ToString(),
                FinalDecision = finalDecision.ToString(),
                Barrier4Called = comparativeCalled,
                EnvelopeAuthority = contract.FurnitureEnvelopeAuthority.ToString(),
                HasColorConflict = authorityReport.HasColorConflict,
                PhotographicImprovement = validation.PhotographicImprovement.ToString()
            });
        }

        var summary = new Phase4F1RecoverySummary
        {
            Phase = "Phase 4F.1 — Confidence-Gated Local Contract and Targeted Recovery",
            TargetCandidatesGenerated = itemSummaries.Count,
            ReadyForTargetedLiveRerun = true,
            HumanReviewPending = true,
            ReadyFor50ImagePilot = false,
            ItemSummaries = itemSummaries
        };

        await File.WriteAllTextAsync(Path.Combine(outputRoot, "phase4f1_summary.json"), JsonSerializer.Serialize(summary, JsonOptions), cancellationToken);
        return summary;
    }

    private static async Task<string> Sha256Async(string filePath, CancellationToken cancellationToken)
    {
        using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }
}

public sealed class Phase4F1ItemSummary
{
    public string CalibrationId { get; set; } = string.Empty;
    public string CandidatePath { get; set; } = string.Empty;
    public string CandidateSha256 { get; set; } = string.Empty;
    public string Barrier3Decision { get; set; } = string.Empty;
    public string FinalDecision { get; set; } = string.Empty;
    public bool Barrier4Called { get; set; }
    public string EnvelopeAuthority { get; set; } = string.Empty;
    public bool HasColorConflict { get; set; }
    public string PhotographicImprovement { get; set; } = string.Empty;
}

public sealed class Phase4F1RecoverySummary
{
    public string Phase { get; set; } = string.Empty;
    public int TargetCandidatesGenerated { get; set; }
    public bool ReadyForTargetedLiveRerun { get; set; }
    public bool HumanReviewPending { get; set; }
    public bool ReadyFor50ImagePilot { get; set; }
    public List<Phase4F1ItemSummary> ItemSummaries { get; set; } = new();
}
