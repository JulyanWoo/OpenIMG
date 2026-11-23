using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenCvSharp;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Prompts;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Policies;
using OpenIMG.Application.Restoration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

/// <summary>
/// Deterministic, resumable verification runner for the GPT corrective stage.
/// It consumes only the frozen Gemini drafts from one explicit run and never
/// invokes Gemini or Barrier 4.
/// </summary>
public sealed class GptCorrectiveVerificationService
{
    private const string SourceRunName = "phase4f2-general-authority-pilot-rerun6-20261001";
    private static readonly string[] CaseIds = ["CAL01", "CAL02", "CAL03", "CAL04", "CAL05", "CAL06", "CAL07", "CAL08", "CAL09", "CAL10"];

    private readonly ILocalAnalysisEngine _localAnalysis;
    private readonly IFurnitureAnalysisContractAdapter _contractAdapter;
    private readonly ICorrectiveRestorationPromptCompiler _promptCompiler;
    private readonly CorrectiveDifferenceAnalyzer _differenceAnalyzer;
    private readonly ICorrectiveImageGenerationProvider _gptProvider;
    private readonly IGptWebClient _gptClient;
    private readonly ILocalImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly ProviderUsageBudget _budget;
    private readonly OpenImgOptions _options;

    public GptCorrectiveVerificationService(
        ILocalAnalysisEngine localAnalysis,
        IFurnitureAnalysisContractAdapter contractAdapter,
        ICorrectiveRestorationPromptCompiler promptCompiler,
        CorrectiveDifferenceAnalyzer differenceAnalyzer,
        ICorrectiveImageGenerationProvider gptProvider,
        IGptWebClient gptClient,
        ILocalImageValidator validator,
        ValidationDecisionEngine decisionEngine,
        ProviderUsageBudget budget,
        OpenImgOptions options)
    {
        _localAnalysis = localAnalysis;
        _contractAdapter = contractAdapter;
        _promptCompiler = promptCompiler;
        _differenceAnalyzer = differenceAnalyzer;
        _gptProvider = gptProvider;
        _gptClient = gptClient;
        _validator = validator;
        _decisionEngine = decisionEngine;
        _budget = budget;
        _options = options;
    }

    public async Task<GptCorrectiveVerificationSummary> RunAsync(
        string repoRoot,
        bool retryFailed = false,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? selectedCaseIds = null,
        string? outputDirectoryName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        var caseIds = ValidateCaseSelection(selectedCaseIds);
        var runRoot = Path.Combine(repoRoot, "calibration", SourceRunName);
        var isFullRun = caseIds.Count == CaseIds.Length && caseIds.SequenceEqual(CaseIds, StringComparer.OrdinalIgnoreCase);
        var outputName = outputDirectoryName ?? (isFullRun
            ? "gpt-corrective-verification-20261001"
            : "gpt-corrective-verification-selected");
        if (string.IsNullOrWhiteSpace(outputName) ||
            outputName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            outputName.Contains(Path.DirectorySeparatorChar) ||
            outputName.Contains(Path.AltDirectorySeparatorChar) ||
            outputName is "." or "..")
            throw new ArgumentException("Output directory must be one safe directory name.", nameof(outputDirectoryName));

        var outputRoot = Path.Combine(repoRoot, "calibration", outputName);
        Directory.CreateDirectory(outputRoot);

        var results = new List<GptCorrectiveCaseResult>();
        var paused = false;
        foreach (var caseId in caseIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await ProcessCaseAsync(runRoot, outputRoot, caseId, retryFailed, cancellationToken);
            results.Add(result);
            if (result.Status == "GptCorrectionPending")
            {
                paused = true;
                break;
            }
        }

        // A resumed invocation must still report all previously completed cases.
        foreach (var caseId in caseIds.Except(results.Select(r => r.CaseId), StringComparer.OrdinalIgnoreCase))
        {
            var existing = await TryReadExistingResultAsync(outputRoot, caseId, cancellationToken);
            if (existing != null) results.Add(existing);
        }

        results = results.OrderBy(r => Array.IndexOf(caseIds.ToArray(), r.CaseId)).ToList();
        var contactSheet = CreateContactSheet(outputRoot, results, caseIds);
        var reportPath = await WriteReportAsync(outputRoot, results, paused, contactSheet, caseIds, cancellationToken);
        return new GptCorrectiveVerificationSummary
        {
            OutputRoot = outputRoot,
            ReportPath = reportPath,
            ContactSheetPath = contactSheet,
            CasesRequested = caseIds.Count,
            CasesCompleted = results.Count(r => r.Status == "Completed" && r.GptBarrier3Decision != null),
            CasesIncomplete = caseIds.Count - results.Count(r => r.Status == "Completed" && r.GptBarrier3Decision != null),
            GptOperationsTotal = results.Count(r => r.OperationId != null) + results.Count(r => r.RetryAttempted),
            Barrier3Accepted = results.Count(r => string.Equals(r.GptBarrier3Decision, ValidationDecision.Accepted.ToString(), StringComparison.OrdinalIgnoreCase)),
            Barrier3NeedsReview = results.Count(r => string.Equals(r.GptBarrier3Decision, ValidationDecision.NeedsReview.ToString(), StringComparison.OrdinalIgnoreCase)),
            Barrier3Rejected = results.Count(r => string.Equals(r.GptBarrier3Decision, ValidationDecision.Rejected.ToString(), StringComparison.OrdinalIgnoreCase)),
            Barrier4Calls = 0,
            Retries = results.Count(r => r.RetryAttempted)
        };
    }

    public static IReadOnlyList<string> ValidateCaseSelection(IReadOnlyCollection<string>? selectedCaseIds)
    {
        if (selectedCaseIds == null) return CaseIds;
        if (selectedCaseIds.Count == 0)
            throw new ArgumentException("At least one known calibration case must be selected.", nameof(selectedCaseIds));

        var normalized = selectedCaseIds
            .Select(id => id?.Trim().ToUpperInvariant() ?? string.Empty)
            .ToArray();
        if (normalized.Any(id => !CaseIds.Contains(id, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("Case selection contains an unknown calibration ID.", nameof(selectedCaseIds));
        if (normalized.Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Length)
            throw new ArgumentException("Case selection cannot contain duplicate calibration IDs.", nameof(selectedCaseIds));
        return normalized;
    }

    private async Task<GptCorrectiveCaseResult> ProcessCaseAsync(string runRoot, string outputRoot, string caseId, bool retryFailed, CancellationToken ct)
    {
        var caseRoot = Path.Combine(outputRoot, caseId);
        Directory.CreateDirectory(caseRoot);
        var input = await LoadAndVerifyInputsAsync(runRoot, caseId, caseRoot, ct);
        if (input.Error != null)
            return await CompleteIncompleteAsync(caseId, caseRoot, null, "InputOwnershipFailed", input.Error, ct);

        var original = input.OriginalPath!;
        var draft = input.DraftPath!;
        var finalPath = Path.Combine(caseRoot, "gpt_final.png");
        var telemetryPath = Path.Combine(caseRoot, "gpt_operation_telemetry.json");
        var barrierPath = Path.Combine(caseRoot, "barrier3_validation.json");
        var resultPath = Path.Combine(caseRoot, "automated_result.json");
        var placeholderPath = Path.Combine(caseRoot, "human_review.json");

        await EnsureHumanReviewPlaceholderAsync(placeholderPath, ct);

        var existingTelemetry = await TryReadJsonAsync(telemetryPath, ct);
        string? retryOfOperationId = null;
        if (existingTelemetry != null && existingTelemetry.RootElement.TryGetProperty("Status", out var statusElement))
        {
            var status = statusElement.GetString();
            if (string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase) && File.Exists(finalPath))
            {
                var resumed = await ValidateExistingFinalAsync(caseId, caseRoot, original, draft, finalPath, input, barrierPath, resultPath, ct);
                return resumed;
            }

            // Generation may have completed in GPT while the provider failed
            // to persist the owned download. If the reserved final path is now
            // populated and the checkpoint proves a submitted, canonical
            // two-image operation, resume at local validation. Never generate
            // another GPT candidate for a recovered final artifact.
            if (string.Equals(status, "GptCorrectionFailed", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(finalPath) && IsSubmittedTwoImageCheckpoint(existingTelemetry.RootElement))
            {
                var finalHash = await HashFileAsync(finalPath, ct);
                if (!string.Equals(finalHash, input.OriginalSha256, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(finalHash, input.DraftSha256, StringComparison.OrdinalIgnoreCase))
                {
                    var resumed = await ValidateExistingFinalAsync(caseId, caseRoot, original, draft, finalPath, input, barrierPath, resultPath, ct);
                    await MarkRecoveredCheckpointCompletedAsync(telemetryPath, finalPath, finalHash, ct);
                    return resumed;
                }
            }

            if (string.Equals(status, "GptCorrectionFailed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "GptCorrectionPending", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "InputOwnershipFailed", StringComparison.OrdinalIgnoreCase))
            {
                var checkpointOperationId = existingTelemetry.RootElement.TryGetProperty("GptOperationId", out var operationElement)
                    ? operationElement.GetString()
                    : null;
                if (retryFailed && (string.Equals(status, "GptCorrectionFailed", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(status, "GptCorrectionPending", StringComparison.OrdinalIgnoreCase)))
                    retryOfOperationId = checkpointOperationId;
                else
                {
                var checkpointFailure = existingTelemetry.RootElement.TryGetProperty("Failure", out var failureElement)
                    ? failureElement.GetString()
                    : "Existing checkpoint prevents a retry.";
                return new GptCorrectiveCaseResult(caseId, status!, checkpointOperationId, input.OriginalPath, input.DraftPath, null, null, checkpointFailure);
                }
            }
        }

        var history = await LoadUsageHistoryAsync(outputRoot, ct);
        var budgetDecision = _budget.Evaluate("GPT", _options.DualModelRestoration.GptBudget, history, DateTimeOffset.UtcNow);
        if (!budgetDecision.Allowed)
        {
            var pending = new
            {
                Status = "GptCorrectionPending",
                CaseId = caseId,
                Reason = budgetDecision.Reason,
                NextEligibleAt = budgetDecision.NextEligibleAt,
                CreatedAt = DateTimeOffset.UtcNow
            };
            await WriteJsonAsync(telemetryPath, pending, ct);
            return new GptCorrectiveCaseResult(caseId, "GptCorrectionPending", null, null, null, null, null, null);
        }

        var local = await _localAnalysis.AnalyzeAsync(original, ct);
        var canonical = _contractAdapter.FromLocal(local);
        var legacy = _contractAdapter.ToLegacy(canonical);
        var draftValidation = await _validator.ValidateAsync(
            original,
            draft,
            legacy,
            Path.Combine(caseRoot, "gemini-draft-validation"),
            $"{caseId}_gemini_draft",
            ct);
        var draftDecision = _decisionEngine.EvaluateLocalReport(draftValidation, out var classifiedDraftEvidence);
        draftValidation = draftValidation with
        {
            Decision = draftDecision,
            Evidences = draftValidation.Evidences.Concat(classifiedDraftEvidence)
                .DistinctBy(e => (e.Type, e.Region, e.Severity, e.Message))
                .ToList()
        };
        await WriteJsonAsync(Path.Combine(caseRoot, "gemini_draft_validation.json"), draftValidation, ct);

        var correctiveContract = _differenceAnalyzer.Analyze(canonical, draftValidation);
        await WriteJsonAsync(Path.Combine(caseRoot, "corrective_contract.json"), correctiveContract, ct);
        if (correctiveContract.Route == CorrectiveRestorationRoute.NeedsReview)
        {
            await WriteJsonAsync(telemetryPath, new
            {
                Status = "NeedsReviewBeforeGpt",
                CaseId = caseId,
                OriginalSha256 = input.OriginalSha256,
                GeminiDraftSha256 = input.DraftSha256,
                CorrectiveRoute = correctiveContract.Route,
                CorrectiveRouteReason = correctiveContract.RouteReason,
                StructuralEvidenceCount = draftValidation.Evidences.Count(e => !e.Passed && e.Category is ValidationEvidenceCategory.Structural or ValidationEvidenceCategory.Component or ValidationEvidenceCategory.ProtectedRegion),
                GptInvoked = false,
                HumanGroundTruthUsed = false
            }, ct);
            return new GptCorrectiveCaseResult(caseId, "NeedsReviewBeforeGpt", null, original, draft, null, null, correctiveContract.RouteReason);
        }

        var prompt = _promptCompiler.Compile(correctiveContract);
        await File.WriteAllTextAsync(Path.Combine(caseRoot, "gpt_delta_prompt.txt"), prompt, Encoding.UTF8, ct);

        var operationId = $"gpt_corrective_{caseId}_{Guid.NewGuid():N}";
        var context = new GenerationOwnershipContext
        {
            GenerationOperationId = operationId,
            CalibrationId = caseId,
            AssetId = caseId,
            ProviderName = "GPT",
            ExpectedSourcePath = original,
            ExpectedSourceSha256 = input.OriginalSha256!,
            ExpectedSecondarySourcePath = draft,
            ExpectedSecondarySourceSha256 = input.DraftSha256,
            ExpectedAttachmentCount = 2
        };
        var startedAt = DateTimeOffset.UtcNow;
        string? downloaded = null;
        Exception? failure = null;
        try
        {
            downloaded = await _gptProvider.GenerateCorrectedAsync(original, draft, prompt, Path.Combine(caseRoot, "temp"), context, ct);
            await VerifyAndPersistGeneratedFileAsync(downloaded, finalPath, context, operationId, ct);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        var completedAt = DateTimeOffset.UtcNow;
        var diagnostics = await GetDiagnosticsSafelyAsync(ct);
        var telemetry = new
        {
            Status = failure == null ? "Completed" : "GptCorrectionFailed",
            GptOperationId = operationId,
            CaseId = caseId,
            OriginalSha256 = input.OriginalSha256,
            GeminiDraftSha256 = input.DraftSha256,
            ExpectedAttachmentCount = 2,
            ObservedAttachmentCount = context.AttachmentCountAfterUpload,
            AttachmentUploadDiagnostics = context.AttachmentUploadDiagnostics,
            PromptSha256 = await HashTextAsync(prompt, ct),
            CanonicalCompiledSha256 = context.CanonicalCompiledPromptSha256,
            CanonicalComposerSha256 = context.CanonicalComposerPromptSha256,
            CanonicalContentMatches = context.CanonicalPromptContentMatches,
            PromptContentVerified = context.PromptContentVerified,
            InputEventObserved = context.PromptInputEventObserved,
            SendButtonDetected = context.PromptSendButtonDetected,
            SendButtonEnabled = context.PromptSendButtonEnabled,
            PromptSubmittedAt = context.PromptSentAt,
            SendClickedExactlyOnce = context.SendClickedExactlyOnce,
            SubmissionAcknowledgedAt = context.SubmissionAcknowledgedAt,
            SubmissionAcknowledgementSignal = context.SubmissionAcknowledgementSignal,
            ConversationPathAfterSubmit = context.ConversationPathAfterSubmit,
            SubmissionDiagnostics = context.SubmissionDiagnostics,
            ProviderFailureStage = context.ProviderFailureStage,
            StartedAt = startedAt,
            CompletedAt = completedAt,
            DurationSeconds = (completedAt - startedAt).TotalSeconds,
            DownloadedFile = File.Exists(finalPath) ? finalPath : null,
            GptFinalSha256 = context.DownloadedCandidateSha256,
            FileSizeBytes = File.Exists(finalPath) ? new FileInfo(finalPath).Length : (long?)null,
            Failure = failure?.ToString(),
            RetryAuthorized = retryFailed,
            RetryOfOperationId = retryOfOperationId,
            DomDiagnostics = diagnostics
        };
        await WriteJsonAsync(telemetryPath, telemetry, ct);
        if (failure != null)
        {
            // Session/DOM failures are persisted as pending; an explicitly
            // authorized retry may resume them on a later command.
            var isSessionUnavailable = failure.Message.Contains("AuthenticationRequired", StringComparison.OrdinalIgnoreCase) ||
                                       failure.Message.Contains("DOM contract", StringComparison.OrdinalIgnoreCase);
            if (isSessionUnavailable)
            return new GptCorrectiveCaseResult(caseId, "GptCorrectionPending", operationId, original, draft, null, null, failure.Message, retryOfOperationId != null);
            return new GptCorrectiveCaseResult(caseId, "GptCorrectionFailed", operationId, original, draft, null, null, failure.Message, retryOfOperationId != null);
        }

        var validation = await ValidateAndPersistAsync(caseId, caseRoot, original, draft, finalPath, legacy, input, barrierPath, resultPath, ct);
        return validation with { OperationId = operationId, Status = "Completed", RetryAttempted = retryOfOperationId != null };
    }

    private async Task<GptCorrectiveCaseResult> ValidateExistingFinalAsync(
        string caseId, string caseRoot, string original, string draft, string finalPath, InputOwnership input,
        string barrierPath, string resultPath, CancellationToken ct)
    {
        var local = await _localAnalysis.AnalyzeAsync(original, ct);
        var canonical = _contractAdapter.FromLocal(local);
        var legacy = _contractAdapter.ToLegacy(canonical);
        var result = await ValidateAndPersistAsync(caseId, caseRoot, original, draft, finalPath, legacy, input, barrierPath, resultPath, ct);
        var telemetry = await TryReadJsonAsync(Path.Combine(caseRoot, "gpt_operation_telemetry.json"), ct);
        var operationId = telemetry?.RootElement.TryGetProperty("GptOperationId", out var id) == true ? id.GetString() : null;
        return result with { OperationId = operationId, Status = "Completed" };
    }

    private static bool IsSubmittedTwoImageCheckpoint(JsonElement telemetry) =>
        telemetry.TryGetProperty("GptOperationId", out var operationId) &&
        !string.IsNullOrWhiteSpace(operationId.GetString()) &&
        telemetry.TryGetProperty("PromptSubmittedAt", out var submittedAt) &&
        submittedAt.ValueKind == JsonValueKind.String &&
        telemetry.TryGetProperty("ObservedAttachmentCount", out var attachmentCount) &&
        attachmentCount.TryGetInt32(out var count) && count == 2 &&
        telemetry.TryGetProperty("CanonicalContentMatches", out var canonicalMatch) &&
        canonicalMatch.ValueKind == JsonValueKind.True;

    private static async Task MarkRecoveredCheckpointCompletedAsync(string telemetryPath, string finalPath, string finalHash, CancellationToken ct)
    {
        var checkpoint = JsonNode.Parse(await File.ReadAllTextAsync(telemetryPath, ct)) as JsonObject
            ?? throw new InvalidDataException("GPT operation checkpoint is not a JSON object.");
        checkpoint["Status"] = "Completed";
        checkpoint["DownloadedFile"] = finalPath;
        checkpoint["GptFinalSha256"] = finalHash;
        checkpoint["FileSizeBytes"] = new FileInfo(finalPath).Length;
        checkpoint["RecoveredDownloadAt"] = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(telemetryPath, checkpoint.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
    }

    private async Task<GptCorrectiveCaseResult> ValidateAndPersistAsync(
        string caseId, string caseRoot, string original, string draft, string finalPath, FurnitureAnalysis legacy,
        InputOwnership input, string barrierPath, string resultPath, CancellationToken ct)
    {
        var diagnostics = Path.Combine(caseRoot, "barrier3-diagnostics");
        var report = await _validator.ValidateAsync(original, finalPath, legacy, diagnostics, $"GPT_CORRECTIVE_{caseId}", ct);
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidence, out var explanation);
        await WriteJsonAsync(barrierPath, new
        {
            CandidatePath = finalPath,
            CandidateSha256 = await HashFileAsync(finalPath, ct),
            AutomatedDecision = decision.ToString(),
            LocalValidationReport = report,
            EvaluatedEvidence = evidence,
            DecisionExplanation = explanation,
            Barrier4Called = false
        }, ct);

        await WriteJsonAsync(resultPath, new
        {
            CaseId = caseId,
            OriginalPath = original,
            OriginalSha256 = input.OriginalSha256,
            GeminiDraftPath = draft,
            GeminiDraftSha256 = input.DraftSha256,
            GeminiBarrier3Decision = input.GeminiBarrier3Decision,
            GeminiHistoricalFinalDecision = input.GeminiHistoricalFinalDecision,
            GptFinalPath = finalPath,
            GptFinalSha256 = await HashFileAsync(finalPath, ct),
            GptBarrier3Decision = decision.ToString(),
            Barrier4Called = false,
            HumanReviewPending = true
        }, ct);

        return new GptCorrectiveCaseResult(caseId, "Completed", null, original, draft, finalPath, decision.ToString(), null);
    }

    private async Task<InputOwnership> LoadAndVerifyInputsAsync(string runRoot, string caseId, string caseRoot, CancellationToken ct)
    {
        var sourceRefPath = Path.Combine(runRoot, caseId, "source_reference.json");
        var draft = Path.Combine(runRoot, caseId, "generated_candidate.png");
        if (!File.Exists(sourceRefPath)) return InputOwnership.Fail($"Missing source_reference.json: {sourceRefPath}");
        if (!File.Exists(draft)) return InputOwnership.Fail($"Missing Gemini draft: {draft}");

        using var sourceRef = JsonDocument.Parse(await File.ReadAllTextAsync(sourceRefPath, ct));
        var root = sourceRef.RootElement;
        var original = root.TryGetProperty("SourcePath", out var sourcePath) ? sourcePath.GetString() : null;
        var expectedSourceSha = root.TryGetProperty("SourceSha256", out var sourceSha) ? sourceSha.GetString() : null;
        var expectedDraftSha = root.TryGetProperty("CandidateSha256", out var draftSha) ? draftSha.GetString() : null;
        if (string.IsNullOrWhiteSpace(original)) return InputOwnership.Fail($"SourcePath missing in {sourceRefPath}");
        if (!File.Exists(original)) return InputOwnership.Fail($"Missing original source: {original}");

        var actualSourceSha = await HashFileAsync(original, ct);
        var actualDraftSha = await HashFileAsync(draft, ct);
        var ownership = new
        {
            CaseId = caseId,
            SourceRun = SourceRunName,
            OriginalPath = original,
            OriginalSha256 = actualSourceSha,
            ExpectedOriginalSha256 = expectedSourceSha,
            GeminiDraftPath = draft,
            GeminiDraftSha256 = actualDraftSha,
            ExpectedGeminiDraftSha256 = expectedDraftSha,
            OriginalHashMatches = string.IsNullOrWhiteSpace(expectedSourceSha) || string.Equals(expectedSourceSha, actualSourceSha, StringComparison.OrdinalIgnoreCase),
            GeminiDraftHashMatches = string.IsNullOrWhiteSpace(expectedDraftSha) || string.Equals(expectedDraftSha, actualDraftSha, StringComparison.OrdinalIgnoreCase),
            VerifiedAt = DateTimeOffset.UtcNow
        };
        await WriteJsonAsync(Path.Combine(caseRoot, "input_ownership.json"), ownership, ct);

        if (!ownership.OriginalHashMatches || !ownership.GeminiDraftHashMatches)
            return InputOwnership.Fail("Input SHA-256 does not match the frozen source-run manifest.");

        var summary = await ReadBaselineItemAsync(runRoot, caseId, ct);
        await WriteJsonAsync(Path.Combine(caseRoot, "original_reference.json"), new
        {
            CaseId = caseId,
            OriginalPath = original,
            OriginalSha256 = actualSourceSha,
            GeminiDraftPath = draft,
            GeminiDraftSha256 = actualDraftSha,
            SourceRun = SourceRunName,
            Baseline = summary
        }, ct);
        return new InputOwnership(original, draft, actualSourceSha, actualDraftSha, summary?.Barrier3Decision, summary?.FinalDecision, null);
    }

    private async Task<BaselineItem?> ReadBaselineItemAsync(string runRoot, string caseId, CancellationToken ct)
    {
        var path = Path.Combine(runRoot, "pilot_summary.json");
        if (!File.Exists(path)) return null;
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
        if (!doc.RootElement.TryGetProperty("Items", out var items)) return null;
        foreach (var item in items.EnumerateArray())
        {
            if (!string.Equals(item.GetProperty("CalibrationId").GetString(), caseId, StringComparison.OrdinalIgnoreCase)) continue;
            return new BaselineItem(
                item.TryGetProperty("Barrier3Decision", out var b3) ? b3.GetString() : null,
                item.TryGetProperty("FinalDecision", out var final) ? final.GetString() : null);
        }
        return null;
    }

    private async Task<GptCorrectiveCaseResult> CompleteIncompleteAsync(string caseId, string caseRoot, string? operationId, string status, string error, CancellationToken ct)
    {
        await EnsureHumanReviewPlaceholderAsync(Path.Combine(caseRoot, "human_review.json"), ct);
        await WriteJsonAsync(Path.Combine(caseRoot, "gpt_operation_telemetry.json"), new
        {
            Status = status,
            CaseId = caseId,
            GptOperationId = operationId,
            Failure = error,
            Barrier4Called = false,
            Retry = false,
            CompletedAt = DateTimeOffset.UtcNow
        }, ct);
        return new GptCorrectiveCaseResult(caseId, status, operationId, null, null, null, null, error);
    }

    private async Task<IReadOnlyList<ProviderUsageEntry>> LoadUsageHistoryAsync(string outputRoot, CancellationToken ct)
    {
        var list = new List<ProviderUsageEntry>();
        foreach (var path in Directory.EnumerateFiles(outputRoot, "gpt_operation_telemetry.json", SearchOption.AllDirectories))
        {
            try
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
                if (!doc.RootElement.TryGetProperty("StartedAt", out var started)) continue;
                if (DateTimeOffset.TryParse(started.GetString(), out var timestamp))
                    list.Add(new ProviderUsageEntry("GPT", timestamp));
            }
            catch (JsonException) { }
        }
        return list;
    }

    private async Task<GptCorrectiveCaseResult?> TryReadExistingResultAsync(string outputRoot, string caseId, CancellationToken ct)
    {
        var path = Path.Combine(outputRoot, caseId, "automated_result.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
            var finalPath = doc.RootElement.TryGetProperty("GptFinalPath", out var fp) ? fp.GetString() : null;
            var decision = doc.RootElement.TryGetProperty("GptBarrier3Decision", out var d) ? d.GetString() : null;
            var original = doc.RootElement.TryGetProperty("OriginalPath", out var op) ? op.GetString() : null;
            var draft = doc.RootElement.TryGetProperty("GeminiDraftPath", out var dp) ? dp.GetString() : null;
            var telemetry = await TryReadJsonAsync(Path.Combine(outputRoot, caseId, "gpt_operation_telemetry.json"), ct);
            var operation = telemetry?.RootElement.TryGetProperty("GptOperationId", out var id) == true ? id.GetString() : null;
            return new GptCorrectiveCaseResult(caseId, "Completed", operation, original, draft, finalPath, decision, null);
        }
        catch (JsonException) { return null; }
    }

    private async Task VerifyAndPersistGeneratedFileAsync(string downloaded, string target, GenerationOwnershipContext context, string operationId, CancellationToken ct)
    {
        if (!File.Exists(downloaded)) throw new FileNotFoundException("GPT download does not exist.", downloaded);
        using (var image = Cv2.ImRead(downloaded, ImreadModes.Unchanged))
        {
            if (image.Empty()) throw new InvalidDataException("GPT downloaded file is not a decodable image.");
            if (image.Width < 32 || image.Height < 32) throw new InvalidDataException("GPT downloaded image dimensions are invalid.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(downloaded, target, overwrite: false);
        }
        context.PersistedCandidateOperationId = operationId;
        context.PersistedCandidatePath = target;
        context.PersistedCandidateSha256 = await HashFileAsync(target, ct);
    }

    private async Task EnsureHumanReviewPlaceholderAsync(string path, CancellationToken ct)
    {
        if (File.Exists(path)) return;
        await WriteJsonAsync(path, new
        {
            HumanReviewCompleted = false,
            StructuralFidelity = (string?)null,
            PhotographicImprovement = (string?)null,
            CleanupPreserved = (bool?)null,
            TemporaryObjectsReintroduced = (bool?)null,
            GeminiValidWorkPreserved = (bool?)null,
            GptFixedGeminiDefect = (bool?)null,
            GptIntroducedNewDefect = (bool?)null,
            Publishable = (bool?)null,
            Notes = (string?)null
        }, ct);
    }

    private async Task<string> WriteReportAsync(string outputRoot, IReadOnlyList<GptCorrectiveCaseResult> results, bool paused, string contactSheet, IReadOnlyList<string> caseIds, CancellationToken ct)
    {
        var reportPath = Path.Combine(outputRoot, "GPT_DELTA_CORRECTION_PILOT_REPORT.md");
        var recordedOperations = 0;
        var linkedPriorOperations = 0;
        var authorizedRetries = 0;
        var submittedGenerations = 0;
        foreach (var id in caseIds)
        {
            using var checkpoint = await TryReadJsonAsync(Path.Combine(outputRoot, id, "gpt_operation_telemetry.json"), ct);
            if (checkpoint == null) continue;
            var root = checkpoint.RootElement;
            if (root.TryGetProperty("GptOperationId", out var operationId) && !string.IsNullOrWhiteSpace(operationId.GetString()))
                recordedOperations++;
            if (root.TryGetProperty("RetryOfOperationId", out var priorId) && !string.IsNullOrWhiteSpace(priorId.GetString()))
                linkedPriorOperations++;
            if (root.TryGetProperty("RetryAuthorized", out var retryAuthorized) && retryAuthorized.ValueKind == JsonValueKind.True)
                authorizedRetries++;
            if (root.TryGetProperty("PromptSubmittedAt", out var submittedAt) && submittedAt.ValueKind == JsonValueKind.String)
                submittedGenerations++;
        }
        var sb = new StringBuilder();
        sb.AppendLine("# GPT Delta-Correction Pilot — Existing Gemini Drafts");
        sb.AppendLine();
        sb.AppendLine($"- Source run: `{SourceRunName}`");
        sb.AppendLine("- Gemini regeneration: **0**");
        sb.AppendLine("- Barrier 4 calls: **0**");
        sb.AppendLine("- Barrier 3 input: original source vs GPT final");
        sb.AppendLine("- GPT role: preserve the Gemini draft by default; use the original only to correct proven permanent physical discrepancies");
        sb.AppendLine($"- Retries authorized and recorded: **{authorizedRetries}**");
        sb.AppendLine($"- Paused: **{paused}**");
        sb.AppendLine();
        sb.AppendLine("| Case | Gemini B3 | Gemini historical final | GPT B3 | GPT status | GPT duration | Human review |");
        sb.AppendLine("|---|---|---|---|---|---:|---|");
        foreach (var id in caseIds)
        {
            var result = results.FirstOrDefault(r => r.CaseId == id);
            var caseRoot = Path.Combine(outputRoot, id);
            var baseline = await ReadBaselineItemAsync(Path.Combine(Path.GetDirectoryName(outputRoot)!, SourceRunName), id, ct);
            var duration = await ReadNumberPropertyAsync(Path.Combine(caseRoot, "gpt_operation_telemetry.json"), "DurationSeconds", ct);
            sb.AppendLine($"| {id} | {baseline?.Barrier3Decision ?? "unknown"} | {baseline?.FinalDecision ?? "unknown"} | {result?.GptBarrier3Decision ?? "pending"} | {result?.Status ?? "incomplete"} | {(duration?.ToString("F1") ?? "-")} | pending |");
        }
        sb.AppendLine();
        sb.AppendLine("## Per-case ownership and artifacts");
        sb.AppendLine();
        foreach (var id in caseIds)
        {
            var caseRoot = Path.Combine(outputRoot, id);
            var ownership = await ReadStringPropertiesAsync(Path.Combine(caseRoot, "input_ownership.json"), ct, "OriginalSha256", "GeminiDraftSha256");
            var telemetry = await ReadStringPropertiesAsync(Path.Combine(caseRoot, "gpt_operation_telemetry.json"), ct, "GptFinalSha256", "DownloadedFile", "GptOperationId");
            sb.AppendLine($"- **{id}** — original SHA `{ownership.GetValueOrDefault("OriginalSha256", "-")}`, Gemini SHA `{ownership.GetValueOrDefault("GeminiDraftSha256", "-")}`, GPT SHA `{telemetry.GetValueOrDefault("GptFinalSha256", "-")}`, operation `{telemetry.GetValueOrDefault("GptOperationId", "-")}`.");
        }
        sb.AppendLine();
        sb.AppendLine("## Metrics");
        sb.AppendLine();
        sb.AppendLine($"- Cases requested: {caseIds.Count}");
        sb.AppendLine($"- Cases completed: {results.Count(r => r.Status == "Completed" && r.GptBarrier3Decision != null)}");
        sb.AppendLine($"- Cases incomplete: {caseIds.Count - results.Count(r => r.Status == "Completed" && r.GptBarrier3Decision != null)}");
        sb.AppendLine($"- GPT operation IDs recorded: {recordedOperations + linkedPriorOperations} ({recordedOperations} latest checkpoints + {linkedPriorOperations} linked prior attempts)");
        sb.AppendLine($"- GPT prompt submissions recorded for selected cases: {submittedGenerations}");
        sb.AppendLine($"- Authorized retries: {authorizedRetries}");
        sb.AppendLine($"- Barrier 3 Accepted / NeedsReview / Rejected: {results.Count(r => r.GptBarrier3Decision == "Accepted")} / {results.Count(r => r.GptBarrier3Decision == "NeedsReview")} / {results.Count(r => r.GptBarrier3Decision == "Rejected")}");
        sb.AppendLine($"- Contact sheet: `{contactSheet}`");
        sb.AppendLine();
        sb.AppendLine("Human review remains pending for every GPT result.");
        await File.WriteAllTextAsync(reportPath, sb.ToString(), Encoding.UTF8, ct);
        return reportPath;
    }

    private static string CreateContactSheet(string outputRoot, IReadOnlyList<GptCorrectiveCaseResult> results, IReadOnlyList<string> caseIds)
    {
        const int width = 320, height = 240, label = 28, gap = 6;
        var rows = Math.Max(1, caseIds.Count);
        using var sheet = new Mat(rows * (height + label), width * 3 + gap * 2, MatType.CV_8UC3, Scalar.All(245));
        for (var i = 0; i < caseIds.Count; i++)
        {
            var id = caseIds[i];
            var caseRoot = Path.Combine(outputRoot, id);
            var paths = new[]
            {
                TryPathFromResult(results, id, r => r.OriginalPath) ?? string.Empty,
                TryPathFromResult(results, id, r => r.DraftPath) ?? string.Empty,
                TryPathFromResult(results, id, r => r.FinalPath) ?? string.Empty
            };
            for (var col = 0; col < 3; col++)
            {
                using var thumb = LoadOrPlaceholder(paths[col], width, height);
                var x = col * (width + gap);
                var y = i * (height + label);
                thumb.CopyTo(new Mat(sheet, new Rect(x, y, width, height)));
                Cv2.PutText(sheet, col switch { 0 => "Original", 1 => "Gemini", _ => "GPT" }, new Point(x + 8, y + height + 20), HersheyFonts.HersheySimplex, 0.55, Scalar.Black, 1);
            }
            Cv2.PutText(sheet, id, new Point(8, i * (height + label) + 16), HersheyFonts.HersheySimplex, 0.5, new Scalar(40, 40, 40), 1);
        }
        var path = Path.Combine(outputRoot, "original_gemini_gpt_contact_sheet.png");
        Cv2.ImWrite(path, sheet);
        return path;
    }

    private static string? TryPathFromResult(IReadOnlyList<GptCorrectiveCaseResult> results, string caseId, Func<GptCorrectiveCaseResult, string?> selector)
        => selector(results.FirstOrDefault(r => r.CaseId == caseId) ?? new GptCorrectiveCaseResult(caseId, "Incomplete", null, null, null, null, null, null));

    private static Mat LoadOrPlaceholder(string path, int width, int height)
    {
        using var source = File.Exists(path) ? Cv2.ImRead(path, ImreadModes.Color) : new Mat();
        if (source.Empty()) return new Mat(height, width, MatType.CV_8UC3, new Scalar(225, 225, 225));
        var canvas = new Mat(height, width, MatType.CV_8UC3, new Scalar(235, 235, 235));
        var scale = Math.Min((double)width / source.Width, (double)height / source.Height);
        var size = new Size(Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale)));
        using var resized = new Mat();
        Cv2.Resize(source, resized, size);
        resized.CopyTo(new Mat(canvas, new Rect((width - size.Width) / 2, (height - size.Height) / 2, size.Width, size.Height)));
        return canvas;
    }

    private async Task<string?> GetDiagnosticsSafelyAsync(CancellationToken ct)
    {
        try { return await _gptClient.GetOperationDiagnosticsJsonAsync(ct); }
        catch (Exception ex) { return JsonSerializer.Serialize(new { Error = ex.Message }); }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    private static async Task<string> HashTextAsync(string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToHexString(await SHA256.HashDataAsync(new MemoryStream(bytes), ct));
    }

    private static async Task<JsonDocument?> TryReadJsonAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        try { return JsonDocument.Parse(await File.ReadAllTextAsync(path, ct)); }
        catch (JsonException) { return null; }
    }

    private static async Task WriteJsonAsync(string path, object value, CancellationToken ct)
        => await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8, ct);

    private static async Task<double?> ReadNumberPropertyAsync(string path, string property, CancellationToken ct)
    {
        using var doc = await TryReadJsonAsync(path, ct);
        return doc?.RootElement.TryGetProperty(property, out var element) == true && element.TryGetDouble(out var value) ? value : null;
    }

    private static async Task<Dictionary<string, string>> ReadStringPropertiesAsync(string path, CancellationToken ct, params string[] properties)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = await TryReadJsonAsync(path, ct);
        if (doc == null) return result;
        foreach (var property in properties)
        {
            if (doc.RootElement.TryGetProperty(property, out var element) && element.ValueKind != JsonValueKind.Null)
                result[property] = element.ToString();
        }
        return result;
    }

    private sealed record BaselineItem(string? Barrier3Decision, string? FinalDecision);
    private sealed record InputOwnership(string? OriginalPath, string? DraftPath, string? OriginalSha256, string? DraftSha256, string? GeminiBarrier3Decision, string? GeminiHistoricalFinalDecision, string? Error)
    {
        public static InputOwnership Fail(string error) => new(null, null, null, null, null, null, error);
    }
}

public sealed record GptCorrectiveCaseResult(
    string CaseId,
    string Status,
    string? OperationId,
    string? OriginalPath,
    string? DraftPath,
    string? FinalPath,
    string? GptBarrier3Decision,
    string? Error,
    bool RetryAttempted = false);

public sealed class GptCorrectiveVerificationSummary
{
    public string OutputRoot { get; init; } = string.Empty;
    public string ReportPath { get; init; } = string.Empty;
    public string ContactSheetPath { get; init; } = string.Empty;
    public int CasesRequested { get; init; }
    public int CasesCompleted { get; init; }
    public int CasesIncomplete { get; init; }
    public int GptOperationsTotal { get; init; }
    public int Barrier3Accepted { get; init; }
    public int Barrier3NeedsReview { get; init; }
    public int Barrier3Rejected { get; init; }
    public int Barrier4Calls { get; init; }
    public int Retries { get; init; }
}
