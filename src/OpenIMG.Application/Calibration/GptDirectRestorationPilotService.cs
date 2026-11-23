using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Policies;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

/// <summary>
/// Frozen-input, GPT-only comparison pilot. It reuses the exact source image,
/// local contract and restoration prompt from the selected Gemini run, but
/// sends only the original image and prompt to GPT. It has no Gemini dependency.
/// </summary>
public sealed class GptDirectRestorationPilotService
{
    private const string SourceRunName = "phase4f2-general-authority-pilot-rerun6-20261001";
    private const string OutputRunName = "gpt-direct-restoration-pilot-20261010";
    private const int DirectGenerationTimeoutSeconds = 240;
    private static readonly string[] FrozenCaseIds = ["CAL01", "CAL02", "CAL03", "CAL04", "CAL05", "CAL06", "CAL07", "CAL08", "CAL09", "CAL10"];
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private readonly IGptWebClient _gptClient;
    private readonly IFurnitureAnalysisContractAdapter _contractAdapter;
    private readonly ILocalImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly ProviderUsageBudget _usageBudget;
    private readonly OpenImgOptions _options;

    public GptDirectRestorationPilotService(
        IGptWebClient gptClient,
        IFurnitureAnalysisContractAdapter contractAdapter,
        ILocalImageValidator validator,
        ValidationDecisionEngine decisionEngine,
        ProviderUsageBudget usageBudget,
        OpenImgOptions options)
    {
        _gptClient = gptClient ?? throw new ArgumentNullException(nameof(gptClient));
        _contractAdapter = contractAdapter ?? throw new ArgumentNullException(nameof(contractAdapter));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _decisionEngine = decisionEngine ?? throw new ArgumentNullException(nameof(decisionEngine));
        _usageBudget = usageBudget ?? throw new ArgumentNullException(nameof(usageBudget));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<GptDirectRestorationPilotSummary> RunAsync(
        string repoRoot,
        IReadOnlyCollection<string>? selectedCaseIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        var caseIds = ValidateCaseSelection(selectedCaseIds);
        var calibrationRoot = Path.Combine(Path.GetFullPath(repoRoot), "calibration");
        var sourceRunRoot = Path.Combine(calibrationRoot, SourceRunName);
        var outputRoot = Path.Combine(calibrationRoot, OutputRunName);
        Directory.CreateDirectory(outputRoot);

        var results = new List<GptDirectPilotCaseResult>();
        var stopForProvider = false;
        foreach (var caseId in caseIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stopForProvider)
            {
                results.Add(new GptDirectPilotCaseResult(caseId, "NotAttempted", null, null, null, null, "Pilot paused after a shared GPT readiness/provider failure."));
                continue;
            }

            var result = await ProcessCaseAsync(sourceRunRoot, outputRoot, calibrationRoot, caseId, cancellationToken);
            results.Add(result);
            stopForProvider = result.Status is "ReadinessFailed" or "ProviderUnavailable" or "RateLimited" or "GptCorrectionPending";
        }

        var contactSheetPath = CreateContactSheet(outputRoot, results, caseIds);
        var reportPath = await WriteReportAsync(outputRoot, results, contactSheetPath, caseIds, cancellationToken);
        return new GptDirectRestorationPilotSummary
        {
            OutputRoot = outputRoot,
            ReportPath = reportPath,
            ContactSheetPath = contactSheetPath,
            CasesRequested = caseIds.Count,
            CasesCompleted = results.Count(result => result.Status == "Completed" && result.Barrier3Decision != null),
            CasesIncomplete = results.Count(result => result.Status != "Completed" || result.Barrier3Decision == null),
            GptOperationsTotal = results.Count(result => result.OperationId != null),
            GeminiOperationsTotal = 0,
            Barrier4Calls = 0,
            Retries = 0,
            Barrier3Accepted = results.Count(result => result.Barrier3Decision == ValidationDecision.Accepted.ToString()),
            Barrier3NeedsReview = results.Count(result => result.Barrier3Decision == ValidationDecision.NeedsReview.ToString()),
            Barrier3Rejected = results.Count(result => result.Barrier3Decision == ValidationDecision.Rejected.ToString()),
            CaseResults = results
        };
    }

    public static IReadOnlyList<string> ValidateCaseSelection(IReadOnlyCollection<string>? selectedCaseIds)
    {
        if (selectedCaseIds == null)
            return FrozenCaseIds;
        if (selectedCaseIds.Count == 0)
            throw new ArgumentException("At least one frozen CAL case must be selected.", nameof(selectedCaseIds));

        var normalized = selectedCaseIds.Select(id => id?.Trim().ToUpperInvariant() ?? string.Empty).ToArray();
        if (normalized.Any(id => !FrozenCaseIds.Contains(id, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("Only frozen CAL01-CAL10 cases are allowed.", nameof(selectedCaseIds));
        if (normalized.Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Length)
            throw new ArgumentException("Case selection cannot contain duplicates.", nameof(selectedCaseIds));
        return normalized;
    }

    private async Task<GptDirectPilotCaseResult> ProcessCaseAsync(
        string sourceRunRoot,
        string outputRoot,
        string calibrationRoot,
        string caseId,
        CancellationToken ct)
    {
        var caseRoot = Path.Combine(outputRoot, caseId);
        Directory.CreateDirectory(caseRoot);
        var input = await LoadAndVerifyInputAsync(sourceRunRoot, caseId, ct);
        if (input.Error != null)
        {
            await WriteJsonAsync(Path.Combine(caseRoot, "case_status.json"), new
            {
                CaseId = caseId,
                Status = "InputOwnershipFailed",
                Error = input.Error,
                GeminiOperationsTotal = 0,
                RecordedAt = DateTimeOffset.UtcNow
            }, ct);
            return new GptDirectPilotCaseResult(caseId, "InputOwnershipFailed", null, input.OriginalPath, null, null, input.Error);
        }

        var finalPath = Path.Combine(caseRoot, "gpt_direct.png");
        var telemetryPath = Path.Combine(caseRoot, "gpt_operation_telemetry.json");
        var validationPath = Path.Combine(caseRoot, "barrier3_validation.json");
        var resultPath = Path.Combine(caseRoot, "automated_result.json");
        var humanReviewPath = Path.Combine(caseRoot, "human_review.json");
        await EnsureHumanReviewPlaceholderAsync(humanReviewPath, ct);
        try
        {
            await PersistInputArtifactsAsync(caseRoot, caseId, input, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new GptDirectPilotCaseResult(caseId, "InputOwnershipFailed", null, input.OriginalPath, null, null, SafeFailureReason(ex.Message));
        }

        if (File.Exists(telemetryPath))
        {
            using var existing = await TryReadTelemetryAsync(telemetryPath, ct);
            if (existing == null)
                return new GptDirectPilotCaseResult(caseId, "CheckpointUnreadable", input.OriginalPath, finalPath, null, null, "Existing operation checkpoint is not valid JSON; no new GPT call was made.");

            var existingStatus = existing.RootElement.TryGetProperty("Status", out var statusElement) ? statusElement.GetString() : null;
            if (string.Equals(existingStatus, "Completed", StringComparison.OrdinalIgnoreCase) && File.Exists(finalPath))
                return await ValidateExistingFinalAsync(caseId, caseRoot, input, finalPath, validationPath, resultPath, telemetryPath, ct);

            if (string.Equals(existingStatus, "GptFinalReady", StringComparison.OrdinalIgnoreCase) && File.Exists(finalPath))
                return await ValidateExistingFinalAsync(caseId, caseRoot, input, finalPath, validationPath, resultPath, telemetryPath, ct);

            var existingOperation = existing.RootElement.TryGetProperty("OperationId", out var operationElement) ? operationElement.GetString() : null;
            return new GptDirectPilotCaseResult(caseId, existingStatus ?? "Incomplete", existingOperation, input.OriginalPath, finalPath,
                null, "An operation checkpoint already exists; no retry or second generation was started.");
        }

        if (File.Exists(finalPath))
            return new GptDirectPilotCaseResult(caseId, "OutputOwnershipFailed", null, input.OriginalPath, finalPath, null,
                "A GPT output path exists without an operation checkpoint; it was not overwritten or treated as owned.");

        var usageHistory = await LoadUsageHistoryAsync(calibrationRoot, ct);
        var budget = _usageBudget.Evaluate("GPT", _options.DualModelRestoration.GptBudget, usageHistory, DateTimeOffset.UtcNow);
        if (!budget.Allowed)
        {
            await WriteJsonAsync(telemetryPath, new DirectOperationTelemetry
            {
                CaseId = caseId,
                Status = "GptCorrectionPending",
                FailureStage = "UsageBudget",
                FailureReason = budget.Reason,
                NextEligibleAt = budget.NextEligibleAt,
                GeminiOperationsTotal = 0
            }, ct);
            return new GptDirectPilotCaseResult(caseId, "GptCorrectionPending", null, input.OriginalPath, finalPath, null, budget.Reason);
        }

        var operationId = $"gpt_direct_{caseId}_{Guid.NewGuid():N}";
        var startedAt = DateTimeOffset.UtcNow;
        var telemetry = new DirectOperationTelemetry
        {
            OperationId = operationId,
            CaseId = caseId,
            Status = "Started",
            OriginalPath = input.OriginalPath,
            OriginalSha256 = input.OriginalSha256,
            PromptSha256 = input.PromptSha256,
            PromptPath = Path.Combine(caseRoot, "restoration_prompt.txt"),
            StartedAt = startedAt,
            ExpectedAttachmentCount = 1,
            InitialAttachmentCount = null,
            GeminiOperationsTotal = 0,
            Barrier4Called = false,
            RetryCount = 0
        };
        await WriteJsonAsync(telemetryPath, telemetry, ct);

        var context = new GenerationOwnershipContext
        {
            GenerationOperationId = operationId,
            CalibrationId = caseId,
            AssetId = caseId,
            ProviderName = "GPT",
            ExpectedSourcePath = input.OriginalPath!,
            ExpectedSourceSha256 = input.OriginalSha256!,
            ExpectedAttachmentCount = 1,
            GenerationTimeoutOverrideSeconds = DirectGenerationTimeoutSeconds
        };

        var stage = "Readiness";
        string? downloadedPath = null;
        try
        {
            using var browserLock = await _gptClient.AcquireBrowserLockAsync(ct);
            var readiness = await _gptClient.AssessReadinessAsync(ct);
            telemetry.ReadinessPassed = readiness.IsReady;
            telemetry.AuthenticationState = readiness.AuthenticationState;
            telemetry.ComposerDetected = readiness.ComposerDetected;
            if (!readiness.IsReady)
                throw new GptPilotOperationException("ReadinessFailed", readiness.FailureStage,
                    readiness.FailureReason ?? "The shared GPT readiness gate did not pass.");
            context.ProviderReadinessConfirmed = true;

            stage = "FreshChat";
            if (!await _gptClient.StartNewChatAsync(ct))
                throw new GptPilotOperationException("FreshChatFailed", stage, "A clean GPT chat could not be established.");
            var initialAttachments = await _gptClient.GetAttachmentCountAsync(ct);
            telemetry.InitialAttachmentCount = initialAttachments;
            if (initialAttachments != 0)
                throw new GptPilotOperationException("FreshChatFailed", stage, $"Expected zero initial attachments, observed {initialAttachments}.");
            context.AttachmentCountBeforeUpload = 0;
            context.FreshChatConfirmed = true;

            var baselineUserMessages = await _gptClient.GetUserMessageCountAsync(ct);
            var baselineAssistantResponses = await _gptClient.GetAssistantResponseCountAsync(ct);
            var baselineImages = await _gptClient.GetGeneratedImageCountAsync(ct);
            telemetry.BaselineUserMessageCount = baselineUserMessages;
            telemetry.BaselineAssistantResponseCount = baselineAssistantResponses;
            telemetry.BaselineGeneratedImageCount = baselineImages;

            stage = "AttachmentUpload";
            var upload = await _gptClient.RunSingleImageAttachmentUploadSpikeAsync(input.OriginalPath!, ct);
            telemetry.AttachmentUiActivated = upload.AttachmentUiActivated;
            telemetry.AttachmentUploadSucceeded = upload.AttachmentReady && upload.ObservedAttachmentCount == 1;
            telemetry.AttachmentCountAfterUpload = upload.ObservedAttachmentCount;
            telemetry.AttachmentFailureStage = upload.FailureStage;
            if (!telemetry.AttachmentUploadSucceeded || await _gptClient.GetAttachmentCountAsync(ct) != 1)
                throw new GptPilotOperationException("AttachmentUploadFailed", upload.FailureStage,
                    upload.FailureReason ?? "One source image was not visibly confirmed as the only attachment.");
            context.AttachmentCountAfterUpload = 1;

            stage = "PromptSubmission";
            telemetry.PromptSubmittedAt = DateTimeOffset.UtcNow;
            var submission = await _gptClient.SubmitPromptOnceAsync(
                input.Prompt!, baselineUserMessages, baselineAssistantResponses,
                TimeSpan.FromSeconds(Math.Clamp(_options.SubmissionAcknowledgementTimeoutSeconds, 3, 60)), ct);
            telemetry.PromptSubmitted = submission.Submitted;
            telemetry.SubmissionAcknowledged = submission.SubmissionAcknowledged;
            telemetry.SubmissionAcknowledgementSignal = submission.SubmissionAcknowledgementSignal;
            telemetry.CanonicalContentMatches = submission.CanonicalContentMatches;
            telemetry.PromptContentVerified = submission.PromptContentVerified;
            telemetry.InputEventObserved = submission.InputEventObserved;
            telemetry.SendClickedExactlyOnce = submission.SendClickedExactlyOnce;
            telemetry.CanonicalCompiledSha256 = submission.CanonicalCompiledSha256;
            telemetry.CanonicalComposerSha256 = submission.CanonicalComposerSha256;
            if (!submission.Submitted || !submission.SubmissionAcknowledged || !submission.SendClickedExactlyOnce ||
                !submission.PromptContentVerified || !submission.CanonicalContentMatches || !submission.InputEventObserved)
                throw new GptPilotOperationException("PromptSubmissionFailed", submission.FailureStage,
                    submission.FailureReason ?? "Prompt verification or one-click submission acknowledgement failed.");
            context.PromptSentAt = submission.SubmittedAt;
            context.SubmissionAcknowledgedAt = submission.SubmissionAcknowledgedAt;
            context.SubmissionAcknowledgementSignal = submission.SubmissionAcknowledgementSignal;
            context.SendClickedExactlyOnce = submission.SendClickedExactlyOnce;
            context.PromptContentVerified = true;
            context.CanonicalPromptContentMatches = true;
            context.CanonicalCompiledPromptSha256 = submission.CanonicalCompiledSha256;
            context.CanonicalComposerPromptSha256 = submission.CanonicalComposerSha256;
            telemetry.Status = "Submitted";
            telemetry.SubmissionAcknowledgedAt = submission.SubmissionAcknowledgedAt;
            await WriteJsonAsync(telemetryPath, telemetry, ct);

            stage = "Generation";
            var generation = await _gptClient.WaitForCurrentResponseImageAsync(
                baselineAssistantResponses, TimeSpan.FromSeconds(DirectGenerationTimeoutSeconds), ct);
            telemetry.GenerationStarted = generation.GenerationStarted;
            telemetry.GenerationCompleted = generation.GenerationCompleted;
            telemetry.GeneratedImageDetected = generation.GeneratedImageDetected;
            telemetry.CurrentAssistantResponseOwned = generation.CurrentAssistantResponseOwned;
            telemetry.GenerationStartedAt = generation.GenerationStartedAt;
            telemetry.GenerationCompletedAt = generation.GenerationCompletedAt;
            telemetry.GenerationFailureStage = generation.FailureStage;
            telemetry.GenerationFailureReason = generation.FailureReason;
            if (!generation.GenerationStarted || !generation.GenerationCompleted ||
                !generation.GeneratedImageDetected || !generation.CurrentAssistantResponseOwned)
            {
                var status = generation.FailureStage.Contains("Rate", StringComparison.OrdinalIgnoreCase) ? "RateLimited" : "ProviderUnavailable";
                throw new GptPilotOperationException(status, generation.FailureStage,
                    generation.FailureReason ?? "No owned completed image was detected in the current GPT response.");
            }
            context.GenerationStartedAt = generation.GenerationStartedAt;
            context.GenerationCompletedAt = generation.GenerationCompletedAt;
            context.NewResponseDetected = generation.AssistantResponseCount > baselineAssistantResponses;
            context.NewGeneratedImageDetected = generation.GeneratedImageDetected;
            context.GeneratedImageCreatedAfterPrompt = generation.CurrentAssistantResponseOwned;

            stage = "Download";
            var downloadDirectory = Path.Combine(caseRoot, "temp", operationId);
            Directory.CreateDirectory(downloadDirectory);
            var downloadTarget = Path.Combine(downloadDirectory, "gpt-direct.png");
            telemetry.DownloadStartedAt = DateTimeOffset.UtcNow;
            downloadedPath = await _gptClient.DownloadLatestGeneratedImageAsync(
                operationId, downloadTarget, TimeSpan.FromSeconds(_options.DownloadTimeoutSeconds), ct);
            if (string.IsNullOrWhiteSpace(downloadedPath) || !File.Exists(downloadedPath))
                throw new GptPilotOperationException("DownloadFailed", stage, "The operation-owned GPT image download was not found.");
            telemetry.DownloadCompletedAt = DateTimeOffset.UtcNow;
            telemetry.DownloadedFile = downloadedPath;
            telemetry.GeneratedSha256 = await HashFileAsync(downloadedPath, ct);
            if (string.Equals(telemetry.GeneratedSha256, input.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new GptPilotOperationException("DownloadOwnershipFailed", stage, "Downloaded output hash equals the immutable original hash.");

            File.Copy(downloadedPath, finalPath, overwrite: false);
            telemetry.GptFinalPath = finalPath;
            telemetry.GptFinalSha256 = await HashFileAsync(finalPath, ct);
            telemetry.DownloadOwnedByCurrentOperation = true;
            if (!string.Equals(telemetry.GeneratedSha256, telemetry.GptFinalSha256, StringComparison.OrdinalIgnoreCase))
                throw new GptPilotOperationException("DownloadOwnershipFailed", stage, "Persisted GPT output hash differs from its operation-owned download.");

            telemetry.Status = "GptFinalReady";
            telemetry.DurationSeconds = (DateTimeOffset.UtcNow - startedAt).TotalSeconds;
            await WriteJsonAsync(telemetryPath, telemetry, ct);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                telemetry.Status = "Cancelled";
                telemetry.FailureStage = stage;
                telemetry.FailureReason = "Operation cancelled; this case will not be retried automatically.";
                telemetry.CompletedAt = DateTimeOffset.UtcNow;
                await WriteJsonAsync(telemetryPath, telemetry, CancellationToken.None);
                throw;
            }

            telemetry.Status = ex is GptPilotOperationException pilotException ? pilotException.Status : StatusFromStage(stage);
            telemetry.FailureStage = ex is GptPilotOperationException tagged ? tagged.Stage : stage;
            telemetry.FailureReason = SafeFailureReason(ex is GptPilotOperationException operationException ? operationException.Message : ex.Message);
            telemetry.CompletedAt = DateTimeOffset.UtcNow;
            telemetry.DurationSeconds = (DateTimeOffset.UtcNow - startedAt).TotalSeconds;
            await WriteJsonAsync(telemetryPath, telemetry, ct);
            return new GptDirectPilotCaseResult(caseId, telemetry.Status, operationId, input.OriginalPath, finalPath, null, telemetry.FailureReason);
        }

        try
        {
            return await ValidateAndCompleteAsync(caseId, caseRoot, input, finalPath, validationPath, resultPath, telemetryPath, telemetry, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            telemetry.Status = "Barrier3Failed";
            telemetry.FailureStage = "Barrier3";
            telemetry.FailureReason = SafeFailureReason(ex.Message);
            telemetry.CompletedAt = DateTimeOffset.UtcNow;
            await WriteJsonAsync(telemetryPath, telemetry, ct);
            return new GptDirectPilotCaseResult(caseId, "Barrier3Failed", operationId, input.OriginalPath, finalPath, null, telemetry.FailureReason);
        }
    }

    private async Task<GptDirectPilotCaseResult> ValidateAndCompleteAsync(
        string caseId, string caseRoot, PilotInput input, string finalPath,
        string validationPath, string resultPath, string telemetryPath,
        DirectOperationTelemetry telemetry, CancellationToken ct)
    {
        var localContract = input.LocalContract!;
        var canonical = _contractAdapter.FromLocal(localContract);
        var legacy = _contractAdapter.ToLegacy(canonical);
        var localReport = await _validator.ValidateAsync(
            input.OriginalPath!, finalPath, legacy,
            Path.Combine(caseRoot, "barrier3-diagnostics"), $"GPT_DIRECT_{caseId}", ct);
        var decision = _decisionEngine.EvaluateLocalReport(localReport, out var evaluatedEvidence, out var explanation);
        localReport = localReport with
        {
            Decision = decision,
            Evidences = localReport.Evidences.Concat(evaluatedEvidence)
                .DistinctBy(evidence => (evidence.Type, evidence.Region, evidence.Severity, evidence.Message)).ToList()
        };
        await WriteJsonAsync(validationPath, new
        {
            CaseId = caseId,
            OriginalPath = input.OriginalPath,
            GptFinalPath = finalPath,
            OriginalSha256 = input.OriginalSha256,
            GptFinalSha256 = telemetry.GptFinalSha256,
            AutomatedDecision = decision.ToString(),
            LocalValidationReport = localReport,
            EvaluatedEvidence = evaluatedEvidence,
            DecisionExplanation = explanation,
            Barrier4Called = false,
            GeminiOperationsTotal = 0
        }, ct);
        await WriteJsonAsync(resultPath, new
        {
            CaseId = caseId,
            OriginalPath = input.OriginalPath,
            OriginalSha256 = input.OriginalSha256,
            PromptSha256 = input.PromptSha256,
            GptFinalPath = finalPath,
            GptFinalSha256 = telemetry.GptFinalSha256,
            Barrier3Decision = decision.ToString(),
            HumanReviewPending = true,
            Barrier4Called = false,
            GeminiOperationsTotal = 0
        }, ct);

        telemetry.Status = "Completed";
        telemetry.Barrier3Decision = decision.ToString();
        telemetry.Barrier3CompletedAt = DateTimeOffset.UtcNow;
        telemetry.CompletedAt = DateTimeOffset.UtcNow;
        await WriteJsonAsync(telemetryPath, telemetry, ct);
        return new GptDirectPilotCaseResult(caseId, "Completed", telemetry.OperationId, input.OriginalPath, finalPath, decision.ToString(), null);
    }

    private static async Task<PilotInput> LoadAndVerifyInputAsync(string sourceRunRoot, string caseId, CancellationToken ct)
    {
        var manifestPath = Path.Combine(sourceRunRoot, "manifest_snapshot.json");
        var sourceReferencePath = Path.Combine(sourceRunRoot, caseId, "source_reference.json");
        var promptPath = Path.Combine(sourceRunRoot, caseId, "restoration_prompt.txt");
        var contractPath = Path.Combine(sourceRunRoot, caseId, "local_contract.json");
        if (!File.Exists(manifestPath)) return PilotInput.Failed($"Frozen manifest is missing: {manifestPath}");
        if (!File.Exists(sourceReferencePath)) return PilotInput.Failed($"Source reference is missing: {sourceReferencePath}");
        if (!File.Exists(promptPath)) return PilotInput.Failed($"Frozen Gemini restoration prompt is missing: {promptPath}");
        if (!File.Exists(contractPath)) return PilotInput.Failed($"Frozen source-side local contract is missing: {contractPath}");

        string? sourcePath;
        string? expectedHash;
        try
        {
            await using var stream = File.OpenRead(manifestPath);
            using var manifest = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var item = manifest.RootElement.EnumerateArray().FirstOrDefault(entry =>
                entry.TryGetProperty("CalibrationId", out var id) && string.Equals(id.GetString(), caseId, StringComparison.OrdinalIgnoreCase));
            if (item.ValueKind == JsonValueKind.Undefined) return PilotInput.Failed($"Frozen manifest has no entry for {caseId}.");
            sourcePath = GetString(item, "SourcePath");
            expectedHash = GetString(item, "SourceSha256");
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        { return PilotInput.Failed($"Frozen manifest could not be read for {caseId}: {ex.Message}"); }
        if (string.IsNullOrWhiteSpace(sourcePath) || !Path.IsPathFullyQualified(sourcePath))
            return PilotInput.Failed($"Frozen manifest has no absolute source path for {caseId}.");
        if (!File.Exists(sourcePath)) return PilotInput.Failed($"Frozen original image is missing: {sourcePath}");
        if (string.IsNullOrWhiteSpace(expectedHash)) return PilotInput.Failed($"Frozen source hash is missing for {caseId}.");
        if (!new[] { ".jpg", ".jpeg", ".png", ".webp" }.Contains(Path.GetExtension(sourcePath), StringComparer.OrdinalIgnoreCase))
            return PilotInput.Failed($"Frozen source path is not a supported image type: {sourcePath}");

        try
        {
            await using var stream = File.OpenRead(sourceReferencePath);
            using var reference = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!string.Equals(GetString(reference.RootElement, "SourcePath"), sourcePath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(GetString(reference.RootElement, "SourceSha256"), expectedHash, StringComparison.OrdinalIgnoreCase))
                return PilotInput.Failed($"Source reference does not match the frozen manifest for {caseId}.");
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        { return PilotInput.Failed($"Source reference could not be read for {caseId}: {ex.Message}"); }

        string actualHash;
        try { actualHash = await HashFileAsync(sourcePath, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return PilotInput.Failed($"Original image could not be read for {caseId}: {ex.Message}"); }
        if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            return PilotInput.Failed($"Original hash mismatch for {caseId}: expected {expectedHash}, observed {actualHash}.");

        string prompt;
        try { prompt = await File.ReadAllTextAsync(promptPath, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return PilotInput.Failed($"Frozen prompt could not be read for {caseId}: {ex.Message}"); }
        if (string.IsNullOrWhiteSpace(prompt)) return PilotInput.Failed($"Frozen Gemini restoration prompt is empty for {caseId}.");

        LocalFurnitureContract? localContract;
        try
        {
            await using var stream = File.OpenRead(contractPath);
            localContract = await JsonSerializer.DeserializeAsync<LocalFurnitureContract>(stream, JsonOptions, ct);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return PilotInput.Failed($"Frozen local contract could not be read for {caseId}: {ex.Message}");
        }
        if (localContract == null || !string.Equals(localContract.SourceSha256, expectedHash, StringComparison.OrdinalIgnoreCase))
            return PilotInput.Failed($"Frozen local contract source hash does not match the original for {caseId}.");

        return new PilotInput(sourcePath, actualHash, prompt, await HashTextAsync(prompt, ct), promptPath, localContract, null);
    }

    private static async Task PersistInputArtifactsAsync(string caseRoot, string caseId, PilotInput input, CancellationToken ct)
    {
        var promptDestination = Path.Combine(caseRoot, "restoration_prompt.txt");
        if (!File.Exists(promptDestination))
            File.Copy(input.PromptPath!, promptDestination, overwrite: false);
        else if (!string.Equals(await HashFileAsync(promptDestination, ct), input.PromptSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Existing copied prompt does not match the frozen prompt hash; it was not overwritten.");
        await WriteJsonAsync(Path.Combine(caseRoot, "original_reference.json"), new
        {
            CaseId = caseId,
            OriginalPath = input.OriginalPath,
            OriginalSha256 = input.OriginalSha256,
            SourceRun = SourceRunName,
            VerifiedAt = DateTimeOffset.UtcNow
        }, ct);
        await WriteJsonAsync(Path.Combine(caseRoot, "input_ownership.json"), new
        {
            CaseId = caseId,
            Provider = "GPTDirect",
            OriginalPath = input.OriginalPath,
            OriginalSha256 = input.OriginalSha256,
            PromptSourcePath = input.PromptPath,
            PromptSha256 = input.PromptSha256,
            ExpectedAttachmentCount = 1,
            GeminiDraftUsedAsInput = false,
            GeminiGenerationCalled = false,
            HumanGroundTruthUsed = false,
            VerifiedAt = DateTimeOffset.UtcNow
        }, ct);
    }

    private static async Task EnsureHumanReviewPlaceholderAsync(string path, CancellationToken ct)
    {
        if (File.Exists(path)) return;
        await WriteJsonAsync(path, new
        {
            HumanReviewCompleted = false,
            Fidelity = (string?)null,
            PhotographicImprovement = (string?)null,
            Cleanup = (string?)null,
            Publishable = (bool?)null,
            Notes = (string?)null
        }, ct);
    }

    private async Task<IReadOnlyList<ProviderUsageEntry>> LoadUsageHistoryAsync(string calibrationRoot, CancellationToken ct)
    {
        var result = new List<ProviderUsageEntry>();
        if (!Directory.Exists(calibrationRoot)) return result;
        foreach (var path in Directory.EnumerateFiles(calibrationRoot, "gpt_operation_telemetry.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
                if (!document.RootElement.TryGetProperty("StartedAt", out var startedAt) ||
                    !DateTimeOffset.TryParse(startedAt.GetString(), out var timestamp)) continue;
                result.Add(new ProviderUsageEntry("GPT", timestamp));
            }
            catch (JsonException) { }
        }
        return result;
    }

    private async Task<GptDirectPilotCaseResult> ValidateExistingFinalAsync(
        string caseId, string caseRoot, PilotInput input, string finalPath,
        string validationPath, string resultPath, string telemetryPath, CancellationToken ct)
    {
        await using var stream = File.OpenRead(telemetryPath);
        var telemetry = await JsonSerializer.DeserializeAsync<DirectOperationTelemetry>(stream, JsonOptions, ct)
            ?? new DirectOperationTelemetry { CaseId = caseId };
        if (!File.Exists(finalPath))
            return new GptDirectPilotCaseResult(caseId, "Incomplete", telemetry.OperationId, input.OriginalPath, finalPath, null, "Saved GPT final is missing.");
        var finalHash = await HashFileAsync(finalPath, ct);
        if (!string.Equals(finalHash, telemetry.GptFinalSha256, StringComparison.OrdinalIgnoreCase))
            return new GptDirectPilotCaseResult(caseId, "OutputOwnershipFailed", telemetry.OperationId, input.OriginalPath, finalPath, null, "Saved GPT final no longer matches its recorded hash.");
        if (File.Exists(validationPath) && File.Exists(resultPath) && string.Equals(telemetry.Status, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            var decision = await ReadDecisionAsync(resultPath, ct);
            return new GptDirectPilotCaseResult(caseId, "Completed", telemetry.OperationId, input.OriginalPath, finalPath, decision, null);
        }
        telemetry.Status = "GptFinalReady";
        return await ValidateAndCompleteAsync(caseId, caseRoot, input, finalPath, validationPath, resultPath, telemetryPath, telemetry, ct);
    }

    private static string CreateContactSheet(string outputRoot, IReadOnlyList<GptDirectPilotCaseResult> results, IReadOnlyList<string> caseIds)
    {
        const int width = 360, height = 270, labelHeight = 30, gap = 8;
        using var sheet = new Mat(caseIds.Count * (height + labelHeight), width * 2 + gap, MatType.CV_8UC3, new Scalar(245, 245, 245));
        for (var row = 0; row < caseIds.Count; row++)
        {
            var id = caseIds[row];
            var result = results.FirstOrDefault(item => string.Equals(item.CaseId, id, StringComparison.OrdinalIgnoreCase));
            var original = result?.OriginalPath;
            var gpt = result?.FinalPath;
            using var originalThumb = LoadThumbnail(original, width, height);
            using var gptThumb = LoadThumbnail(gpt, width, height);
            originalThumb.CopyTo(new Mat(sheet, new Rect(0, row * (height + labelHeight), width, height)));
            gptThumb.CopyTo(new Mat(sheet, new Rect(width + gap, row * (height + labelHeight), width, height)));
            var textY = row * (height + labelHeight) + height + 20;
            Cv2.PutText(sheet, id, new Point(6, textY), HersheyFonts.HersheySimplex, 0.5, Scalar.Black, 1);
            Cv2.PutText(sheet, "Original", new Point(70, textY), HersheyFonts.HersheySimplex, 0.5, Scalar.Black, 1);
            Cv2.PutText(sheet, "GPT", new Point(width + gap + 6, textY), HersheyFonts.HersheySimplex, 0.5, Scalar.Black, 1);
        }
        var path = Path.Combine(outputRoot, "original_vs_gpt_direct_contact_sheet.png");
        Cv2.ImWrite(path, sheet);
        return path;
    }

    private static Mat LoadThumbnail(string? path, int width, int height)
    {
        using var source = !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? Cv2.ImRead(path, ImreadModes.Color) : new Mat();
        var canvas = new Mat(height, width, MatType.CV_8UC3, new Scalar(235, 235, 235));
        if (source.Empty()) return canvas;
        var scale = Math.Min((double)width / source.Width, (double)height / source.Height);
        var size = new Size(Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale)));
        using var resized = new Mat();
        Cv2.Resize(source, resized, size, 0, 0, InterpolationFlags.Area);
        var x = (width - size.Width) / 2;
        var y = (height - size.Height) / 2;
        resized.CopyTo(new Mat(canvas, new Rect(x, y, size.Width, size.Height)));
        return canvas;
    }

    private static async Task<string> WriteReportAsync(string outputRoot, IReadOnlyList<GptDirectPilotCaseResult> results,
        string contactSheetPath, IReadOnlyList<string> caseIds, CancellationToken ct)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# GPT Direct Restoration Pilot — Human Review Set");
        builder.AppendLine();
        builder.AppendLine("This run sent the frozen original photo and the exact persisted restoration prompt directly to GPT. It did not invoke Gemini or use Gemini-generated drafts as input.");
        builder.AppendLine("Barrier 3 results are diagnostic only. Human review remains independent and pending.");
        builder.AppendLine();
        builder.AppendLine("| Case | GPT status | Barrier 3 | Original | GPT direct result | Human review |");
        builder.AppendLine("|---|---|---|---|---|---|");
        foreach (var caseId in caseIds)
        {
            var result = results.FirstOrDefault(item => string.Equals(item.CaseId, caseId, StringComparison.OrdinalIgnoreCase));
            var original = result?.OriginalPath ?? "not available";
            var final = result?.FinalPath ?? "not generated";
            builder.AppendLine($"| {caseId} | {result?.Status ?? "NotAttempted"} | {result?.Barrier3Decision ?? "pending"} | `{original}` | `{final}` | pending |");
        }

        foreach (var caseId in caseIds)
        {
            var caseRoot = Path.Combine(outputRoot, caseId);
            var telemetryPath = Path.Combine(caseRoot, "gpt_operation_telemetry.json");
            if (File.Exists(telemetryPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(telemetryPath, ct));
                    var root = doc.RootElement;
                    builder.AppendLine();
                    builder.AppendLine($"### {caseId} evidence");
                    builder.AppendLine();
                    builder.AppendLine($"- Operation: `{GetString(root, "OperationId") ?? "none"}`");
                    builder.AppendLine($"- Original SHA-256: `{GetString(root, "OriginalSha256") ?? "not recorded"}`");
                    builder.AppendLine($"- Prompt SHA-256: `{GetString(root, "PromptSha256") ?? "not recorded"}`");
                    builder.AppendLine($"- GPT final SHA-256: `{GetString(root, "GptFinalSha256") ?? "not recorded"}`");
                    builder.AppendLine($"- Duration: `{GetDouble(root, "DurationSeconds")?.ToString("F1") ?? "not recorded"} s`");
                    builder.AppendLine($"- Failure stage: `{GetString(root, "FailureStage") ?? "none"}`");
                }
                catch (JsonException) { }
            }
        }
        builder.AppendLine();
        builder.AppendLine("## Run totals");
        builder.AppendLine();
        builder.AppendLine($"- Cases requested: {caseIds.Count}");
        builder.AppendLine($"- Cases completed: {results.Count(item => item.Status == "Completed")}");
        builder.AppendLine($"- Cases incomplete: {results.Count(item => item.Status != "Completed")}");
        builder.AppendLine("- GPT generations: recorded per-case operation IDs only");
        builder.AppendLine("- Gemini operations: 0");
        builder.AppendLine("- Barrier 4 calls: 0");
        builder.AppendLine("- Retries: 0");
        builder.AppendLine($"- Contact sheet: `{contactSheetPath}`");
        builder.AppendLine();
        builder.AppendLine("The contact sheet contains only Original/GPT labels, without automated verdicts.");
        builder.AppendLine("Human review placeholders were left pending; no human labels were read or written by the pilot.");
        var reportPath = Path.Combine(outputRoot, "gpt_direct_restoration_pilot_report.md");
        await File.WriteAllTextAsync(reportPath, builder.ToString(), Encoding.UTF8, ct);
        return reportPath;
    }

    private static async Task WriteJsonAsync(string path, object value, CancellationToken ct)
    {
        var tempPath = path + ".tmp";
        await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(value, JsonOptions), Encoding.UTF8, ct);
        File.Move(tempPath, path, overwrite: true);
    }

    private static async Task<JsonDocument?> TryReadTelemetryAsync(string path, CancellationToken ct)
    {
        try { return JsonDocument.Parse(await File.ReadAllTextAsync(path, ct)); }
        catch (JsonException) { return null; }
    }

    private static async Task<string?> ReadDecisionAsync(string path, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
        return GetString(document.RootElement, "Barrier3Decision");
    }

    private static string StatusFromStage(string stage) => stage switch
    {
        "Readiness" => "ReadinessFailed",
        "Generation" => "ProviderUnavailable",
        _ => "Failed"
    };

    private static string SafeFailureReason(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "No diagnostic message was supplied.";
        var flattened = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flattened.Length <= 700 ? flattened : flattened[..700];
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static double? GetDouble(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.TryGetDouble(out var value) ? value : null;

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    private static Task<string> HashTextAsync(string value, CancellationToken ct) =>
        Task.FromResult(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))));

    private sealed record PilotInput(string? OriginalPath, string? OriginalSha256, string? Prompt,
        string? PromptSha256, string? PromptPath, LocalFurnitureContract? LocalContract, string? Error)
    {
        public static PilotInput Failed(string reason) => new(null, null, null, null, null, null, reason);
    }

    private sealed class GptPilotOperationException(string status, string stage, string message) : Exception(message)
    {
        public string Status { get; } = status;
        public string Stage { get; } = stage;
    }

    private sealed class DirectOperationTelemetry
    {
        public string? OperationId { get; set; }
        public string? CaseId { get; set; }
        public string Status { get; set; } = "NotStarted";
        public string? OriginalPath { get; set; }
        public string? OriginalSha256 { get; set; }
        public string? PromptPath { get; set; }
        public string? PromptSha256 { get; set; }
        public int ExpectedAttachmentCount { get; set; }
        public int? InitialAttachmentCount { get; set; }
        public int? AttachmentCountAfterUpload { get; set; }
        public bool ReadinessPassed { get; set; }
        public string? AuthenticationState { get; set; }
        public bool ComposerDetected { get; set; }
        public bool AttachmentUiActivated { get; set; }
        public bool AttachmentUploadSucceeded { get; set; }
        public string? AttachmentFailureStage { get; set; }
        public int? BaselineUserMessageCount { get; set; }
        public int? BaselineAssistantResponseCount { get; set; }
        public int? BaselineGeneratedImageCount { get; set; }
        public bool PromptSubmitted { get; set; }
        public bool SubmissionAcknowledged { get; set; }
        public string? SubmissionAcknowledgementSignal { get; set; }
        public bool CanonicalContentMatches { get; set; }
        public bool PromptContentVerified { get; set; }
        public bool InputEventObserved { get; set; }
        public bool SendClickedExactlyOnce { get; set; }
        public string? CanonicalCompiledSha256 { get; set; }
        public string? CanonicalComposerSha256 { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? PromptSubmittedAt { get; set; }
        public DateTimeOffset? SubmissionAcknowledgedAt { get; set; }
        public DateTimeOffset? GenerationStartedAt { get; set; }
        public DateTimeOffset? GenerationCompletedAt { get; set; }
        public DateTimeOffset? DownloadStartedAt { get; set; }
        public DateTimeOffset? DownloadCompletedAt { get; set; }
        public DateTimeOffset? Barrier3CompletedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public bool GenerationStarted { get; set; }
        public bool GenerationCompleted { get; set; }
        public bool GeneratedImageDetected { get; set; }
        public bool CurrentAssistantResponseOwned { get; set; }
        public bool DownloadOwnedByCurrentOperation { get; set; }
        public string? DownloadedFile { get; set; }
        public string? GeneratedSha256 { get; set; }
        public string? GptFinalPath { get; set; }
        public string? GptFinalSha256 { get; set; }
        public string? GenerationFailureStage { get; set; }
        public string? GenerationFailureReason { get; set; }
        public string? Barrier3Decision { get; set; }
        public string? FailureStage { get; set; }
        public string? FailureReason { get; set; }
        public DateTimeOffset? NextEligibleAt { get; set; }
        public double? DurationSeconds { get; set; }
        public int GeminiOperationsTotal { get; set; }
        public bool Barrier4Called { get; set; }
        public int RetryCount { get; set; }
    }
}

public sealed record GptDirectPilotCaseResult(
    string CaseId, string Status, string? OperationId, string? OriginalPath,
    string? FinalPath, string? Barrier3Decision, string? FailureReason);

public sealed class GptDirectRestorationPilotSummary
{
    public string OutputRoot { get; init; } = string.Empty;
    public string ReportPath { get; init; } = string.Empty;
    public string ContactSheetPath { get; init; } = string.Empty;
    public int CasesRequested { get; init; }
    public int CasesCompleted { get; init; }
    public int CasesIncomplete { get; init; }
    public int GptOperationsTotal { get; init; }
    public int GeminiOperationsTotal { get; init; }
    public int Barrier4Calls { get; init; }
    public int Retries { get; init; }
    public int Barrier3Accepted { get; init; }
    public int Barrier3NeedsReview { get; init; }
    public int Barrier3Rejected { get; init; }
    public IReadOnlyList<GptDirectPilotCaseResult> CaseResults { get; init; } = [];
}
