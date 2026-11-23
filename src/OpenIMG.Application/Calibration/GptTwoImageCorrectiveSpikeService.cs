using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Prompts;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Restoration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

/// <summary>
/// One-operation GPT WebView2 spike. It deliberately stops after provider
/// execution and download; validation and batch orchestration are out of scope.
/// </summary>
public sealed class GptTwoImageCorrectiveSpikeService
{
    private const string SourceRunName = "phase4f2-general-authority-pilot-rerun6-20261001";
    private const string CaseId = "CAL01";

    private readonly ILocalAnalysisEngine _localAnalysis;
    private readonly IFurnitureAnalysisContractAdapter _contractAdapter;
    private readonly ICorrectiveRestorationPromptCompiler _promptCompiler;
    private readonly CorrectiveDifferenceAnalyzer _differenceAnalyzer;
    private readonly ILocalImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly ICorrectiveImageGenerationProvider _provider;
    private readonly IGptWebClient _client;

    public GptTwoImageCorrectiveSpikeService(
        ILocalAnalysisEngine localAnalysis,
        IFurnitureAnalysisContractAdapter contractAdapter,
        ICorrectiveRestorationPromptCompiler promptCompiler,
        CorrectiveDifferenceAnalyzer differenceAnalyzer,
        ILocalImageValidator validator,
        ValidationDecisionEngine decisionEngine,
        ICorrectiveImageGenerationProvider provider,
        IGptWebClient client)
    {
        _localAnalysis = localAnalysis;
        _contractAdapter = contractAdapter;
        _promptCompiler = promptCompiler;
        _differenceAnalyzer = differenceAnalyzer;
        _validator = validator;
        _decisionEngine = decisionEngine;
        _provider = provider;
        _client = client;
    }

    public async Task<GptTwoImageCorrectiveSpikeResult> RunAsync(
        string repoRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);

        var outputRoot = Path.Combine(repoRoot, "calibration", "gpt-corrective-generation-spike");
        Directory.CreateDirectory(outputRoot);
        var operationId = $"gpt_corrective_generation_{CaseId}_{Guid.NewGuid():N}";
        var operationRoot = Path.Combine(outputRoot, operationId);
        Directory.CreateDirectory(operationRoot);

        var startedAt = DateTimeOffset.UtcNow;
        string? failureStage = null;
        Exception? failure = null;
        var originalPath = string.Empty;
        var draftPath = string.Empty;
        string? originalSha = null;
        string? draftSha = null;
        string? prompt = null;
        string? downloadedFile = null;
        var context = new GenerationOwnershipContext
        {
            GenerationOperationId = operationId,
            CalibrationId = CaseId,
            AssetId = CaseId,
            ProviderName = "GPT",
            ExpectedAttachmentCount = 2,
            GenerationTimeoutOverrideSeconds = 240
        };

        try
        {
            failureStage = "InputOwnership";
            (originalPath, draftPath) = ResolveInputs(repoRoot);
            const string requiredOriginal = @"E:\IMAGENES TEST\20170521_151003.jpg";
            const string requiredDraft = @"D:\IdeaProjects\PERSONAL\OpenIMG\calibration\phase4f2-general-authority-pilot-rerun6-20261001\CAL01\generated_candidate.png";
            if (!Path.GetFullPath(originalPath).Equals(Path.GetFullPath(requiredOriginal), StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFullPath(draftPath).Equals(Path.GetFullPath(requiredDraft), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Frozen CAL01 input ownership does not match the exact paths authorized for this spike.");
            originalSha = await HashFileAsync(originalPath, cancellationToken);
            draftSha = await HashFileAsync(draftPath, cancellationToken);
            await WriteJsonAsync(Path.Combine(operationRoot, "input_ownership.json"), new
            {
                GptOperationId = operationId,
                CaseId,
                SourceRun = SourceRunName,
                OriginalPath = originalPath,
                OriginalSha256 = originalSha,
                GeminiDraftPath = draftPath,
                GeminiDraftSha256 = draftSha,
                ReadinessPassed = context.ProviderReadinessConfirmed,
                FreshChatConfirmed = context.FreshChatConfirmed,
                ExpectedAttachmentCount = 2,
                HumanGroundTruthUsedForPrompt = false
            }, cancellationToken);
            await WriteJsonAsync(Path.Combine(operationRoot, "original_reference.json"), new
            {
                OriginalPath = originalPath,
                OriginalSha256 = originalSha,
                Authority = "Physical truth; immutable input"
            }, cancellationToken);

            failureStage = "LocalAnalysisAndPrompt";
            var local = await _localAnalysis.AnalyzeAsync(originalPath, cancellationToken);
            var contract = _contractAdapter.FromLocal(local);
            var comparison = await _validator.ValidateAsync(
                originalPath,
                draftPath,
                _contractAdapter.ToLegacy(contract),
                Path.Combine(operationRoot, "gemini-draft-validation"),
                $"{CaseId}_gemini_draft",
                cancellationToken);
            var draftDecision = _decisionEngine.EvaluateLocalReport(comparison, out var classifiedEvidence);
            comparison = comparison with
            {
                Decision = draftDecision,
                Evidences = comparison.Evidences.Concat(classifiedEvidence)
                    .DistinctBy(e => (e.Type, e.Region, e.Severity, e.Message))
                    .ToList()
            };
            var correctiveContract = _differenceAnalyzer.Analyze(contract, comparison);
            await WriteJsonAsync(Path.Combine(operationRoot, "corrective_contract.json"), correctiveContract, cancellationToken);
            if (correctiveContract.Route == CorrectiveRestorationRoute.NeedsReview)
                throw new InvalidOperationException("GPT corrective generation was withheld because local evidence requires human review.");
            prompt = _promptCompiler.Compile(correctiveContract);
            await File.WriteAllTextAsync(Path.Combine(operationRoot, "gpt_corrective_prompt.txt"), prompt, Encoding.UTF8, cancellationToken);

            context.ExpectedSourcePath = originalPath;
            context.ExpectedSourceSha256 = originalSha;
            context.ExpectedSecondarySourcePath = draftPath;
            context.ExpectedSecondarySourceSha256 = draftSha;

            failureStage = "PreUpload";
            var promptHash = HashText(prompt);
            downloadedFile = await _provider.GenerateCorrectedAsync(
                originalPath,
                draftPath,
                prompt,
                outputRoot,
                context,
                cancellationToken);

            failureStage = "ArtifactOwnership";
            if (!File.Exists(downloadedFile) || !context.DownloadOwnedByCurrentOperation)
                throw new InvalidOperationException("GPT download ownership could not be proven for this operation.");

            var finalShaFromProvider = context.DownloadedCandidateSha256;
            if (string.Equals(finalShaFromProvider, originalSha, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(finalShaFromProvider, draftSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Downloaded GPT output is byte-identical to an input artifact.");

            var finalPath = Path.Combine(operationRoot, "gpt_final.png");
            File.Copy(downloadedFile, finalPath, overwrite: true);
            var finalSha = await HashFileAsync(finalPath, cancellationToken);
            if (!string.Equals(finalSha, finalShaFromProvider, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Persisted GPT final hash does not match the owned download hash.");
            var dimensions = ReadDimensions(finalPath);
            var completedAt = DateTimeOffset.UtcNow;
            var telemetry = new
            {
                OperationId = operationId,
                GptOperationId = operationId,
                CaseId,
                PanelActivatedAt = startedAt,
                WebViewReadyAt = startedAt,
                OriginalPath = originalPath,
                OriginalSha256 = originalSha,
                GeminiDraftPath = draftPath,
                GeminiDraftSha256 = draftSha,
                InitialAttachmentCount = context.AttachmentCountBeforeUpload,
                AttachmentCountAfterOriginal = context.AttachmentCountAfterOriginal,
                AttachmentCountAfterGemini = context.AttachmentCountAfterGeminiDraft,
                AttachmentUploadDiagnostics = context.AttachmentUploadDiagnostics,
                ExpectedAttachmentCount = 2,
                ObservedAttachmentCount = context.AttachmentCountAfterUpload,
                PromptSha256 = promptHash,
                CanonicalCompiledSha256 = context.CanonicalCompiledPromptSha256,
                CanonicalComposerSha256 = context.CanonicalComposerPromptSha256,
                CanonicalContentMatches = context.CanonicalPromptContentMatches,
                PromptContentVerified = context.PromptContentVerified,
                InputEventObserved = context.PromptInputEventObserved,
                SendButtonDetected = context.PromptSendButtonDetected,
                SendButtonEnabled = context.PromptSendButtonEnabled,
                PromptSubmittedAt = context.PromptSentAt,
                PromptSubmitted = context.PromptSentAt.HasValue,
                SendClickedExactlyOnce = context.SendClickedExactlyOnce,
                SubmissionAcknowledged = context.SubmissionAcknowledgedAt.HasValue,
                SubmissionAcknowledgedAt = context.SubmissionAcknowledgedAt,
                SubmissionAcknowledgementSignal = context.SubmissionAcknowledgementSignal,
                ConversationPathAfterSubmit = context.ConversationPathAfterSubmit,
                SubmissionDiagnostics = context.SubmissionDiagnostics,
                BaselineUserMessageCount = context.BaselineUserMessageCount,
                UserMessageCountAfterSubmit = context.UserMessageCountAfterSubmit,
                BaselineAssistantResponseCount = context.BaselineAssistantResponseCount,
                ComposerClearedAfterSubmit = context.ComposerClearedAfterSubmit,
                AttachmentsClearedAfterSubmit = context.AttachmentsClearedAfterSubmit,
                ConfiguredGenerationTimeoutSeconds = context.GenerationTimeoutOverrideSeconds,
                GenerationStartedAt = context.GenerationStartedAt,
                GenerationCompletedAt = context.GenerationCompletedAt,
                GenerationDurationSeconds = context.GenerationCompletedAt.HasValue && context.GenerationStartedAt.HasValue
                    ? (context.GenerationCompletedAt.Value - context.GenerationStartedAt.Value).TotalSeconds : (double?)null,
                GenerationStarted = context.GenerationStartedAt.HasValue,
                GenerationCompleted = context.GenerationCompletedAt.HasValue,
                GeneratedImageDetected = context.NewGeneratedImageDetected,
                CurrentAssistantResponseOwned = context.NewResponseDetected && context.NewGeneratedImageDetected && context.GeneratedImageCreatedAfterPrompt,
                DownloadStartedAt = context.DownloadStartedAt,
                DownloadCompletedAt = context.DownloadCompletedAt,
                DownloadCompleted = context.DownloadCompletedAt.HasValue && File.Exists(finalPath),
                DownloadedFile = finalPath,
                GeneratedSha256 = finalSha,
                FileSizeBytes = new FileInfo(finalPath).Length,
                Width = dimensions.Width,
                Height = dimensions.Height,
                OperationOwnershipVerified = context.DownloadOwnedByCurrentOperation && finalSha == context.DownloadedCandidateSha256,
                FinalStatus = "PASS",
                FailureStage = (string?)null,
                ProviderDiagnostics = await GetDiagnosticsSafelyAsync(cancellationToken)
            };
            await WriteJsonAsync(Path.Combine(operationRoot, "gpt_operation_telemetry.json"), telemetry, cancellationToken);
            await WriteReportAsync(operationRoot, telemetry, cancellationToken);
            return new GptTwoImageCorrectiveSpikeResult("PASS", operationId, operationRoot, finalPath, null);
        }
        catch (Exception ex)
        {
            failure = ex;
            failureStage = ClassifyFailureStage(context, failureStage);
            var completedAt = DateTimeOffset.UtcNow;
            var telemetry = new
            {
                OperationId = operationId,
                GptOperationId = operationId,
                CaseId,
                PanelActivatedAt = startedAt,
                WebViewReadyAt = startedAt,
                OriginalPath = string.IsNullOrWhiteSpace(originalPath) ? null : originalPath,
                OriginalSha256 = originalSha,
                GeminiDraftPath = string.IsNullOrWhiteSpace(draftPath) ? null : draftPath,
                GeminiDraftSha256 = draftSha,
                ReadinessPassed = context.ProviderReadinessConfirmed,
                FreshChatConfirmed = context.FreshChatConfirmed,
                InitialAttachmentCount = (int?)context.AttachmentCountBeforeUpload,
                AttachmentCountAfterOriginal = context.AttachmentCountAfterOriginal,
                AttachmentCountAfterGemini = context.AttachmentCountAfterGeminiDraft,
                AttachmentUploadDiagnostics = context.AttachmentUploadDiagnostics,
                ExpectedAttachmentCount = 2,
                ObservedAttachmentCount = (int?)context.AttachmentCountAfterUpload,
                PromptSha256 = prompt == null ? null : HashText(prompt),
                CanonicalCompiledSha256 = context.CanonicalCompiledPromptSha256,
                CanonicalComposerSha256 = context.CanonicalComposerPromptSha256,
                CanonicalContentMatches = context.CanonicalPromptContentMatches,
                PromptContentVerified = context.PromptContentVerified,
                InputEventObserved = context.PromptInputEventObserved,
                SendButtonDetected = context.PromptSendButtonDetected,
                SendButtonEnabled = context.PromptSendButtonEnabled,
                PromptSubmittedAt = context.PromptSentAt,
                SendClickedExactlyOnce = context.SendClickedExactlyOnce,
                SubmissionAcknowledged = context.SubmissionAcknowledgedAt.HasValue,
                SubmissionAcknowledgedAt = context.SubmissionAcknowledgedAt,
                SubmissionAcknowledgementSignal = context.SubmissionAcknowledgementSignal,
                ConversationPathAfterSubmit = context.ConversationPathAfterSubmit,
                SubmissionDiagnostics = context.SubmissionDiagnostics,
                BaselineUserMessageCount = context.BaselineUserMessageCount,
                UserMessageCountAfterSubmit = context.UserMessageCountAfterSubmit,
                BaselineAssistantResponseCount = context.BaselineAssistantResponseCount,
                ComposerClearedAfterSubmit = context.ComposerClearedAfterSubmit,
                AttachmentsClearedAfterSubmit = context.AttachmentsClearedAfterSubmit,
                ConfiguredGenerationTimeoutSeconds = context.GenerationTimeoutOverrideSeconds,
                GenerationStartedAt = context.GenerationStartedAt,
                GenerationCompletedAt = context.GenerationCompletedAt,
                GenerationDurationSeconds = context.GenerationStartedAt.HasValue && context.GenerationCompletedAt.HasValue
                    ? (context.GenerationCompletedAt.Value - context.GenerationStartedAt.Value).TotalSeconds
                    : (double?)null,
                GeneratedImageDetected = context.NewGeneratedImageDetected,
                CurrentAssistantResponseOwned = context.NewResponseDetected && context.NewGeneratedImageDetected && context.GeneratedImageCreatedAfterPrompt,
                GenerationStarted = context.GenerationStartedAt.HasValue,
                GenerationCompleted = context.GenerationCompletedAt.HasValue,
                DownloadStartedAt = context.DownloadStartedAt,
                DownloadCompletedAt = context.DownloadCompletedAt,
                DownloadCompleted = context.DownloadCompletedAt.HasValue && !string.IsNullOrWhiteSpace(downloadedFile) && File.Exists(downloadedFile),
                DownloadedFile = downloadedFile,
                GeneratedSha256 = context.DownloadedCandidateSha256,
                PromptSubmitted = context.PromptSentAt.HasValue,
                OperationOwnershipVerified = context.DownloadOwnedByCurrentOperation,
                FinalStatus = "FAIL",
                FailureStage = failureStage,
                Failure = ex.ToString(),
                CompletedAt = completedAt,
                ProviderDiagnostics = await GetDiagnosticsSafelyAsync(cancellationToken)
            };
            await WriteJsonAsync(Path.Combine(operationRoot, "gpt_operation_telemetry.json"), telemetry, cancellationToken);
            await WriteReportAsync(operationRoot, telemetry, cancellationToken);
            return new GptTwoImageCorrectiveSpikeResult("FAIL", operationId, operationRoot, null, $"{failureStage}: {failure.Message}");
        }
    }

    /// <summary>
    /// Verifies the real production readiness and clean-chat path without
    /// attaching files, submitting a prompt, or invoking image generation.
    /// </summary>
    public async Task<GptPreUploadCheckResult> RunPreUploadCheckAsync(
        string repoRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        var outputRoot = Path.Combine(repoRoot, "calibration", "gpt-two-image-corrective-spike");
        Directory.CreateDirectory(outputRoot);
        var (original, draft) = ResolveInputs(repoRoot);
        var originalSha = await HashFileAsync(original, cancellationToken);
        var draftSha = await HashFileAsync(draft, cancellationToken);
        var readiness = await _client.AssessReadinessAsync(cancellationToken);
        int? initialAttachmentCount = null;
        IReadOnlyList<string> attachmentDiagnostics = [];
        string status;
        string? failureStage = null;
        string? failure = null;

        if (!readiness.IsReady)
        {
            status = "FAIL";
            failureStage = readiness.FailureStage;
            failure = readiness.FailureReason;
        }
        else if (!await _client.StartNewChatAsync(cancellationToken))
        {
            initialAttachmentCount = await _client.GetAttachmentCountAsync(cancellationToken);
            attachmentDiagnostics = await _client.GetAttachmentDiagnosticsAsync(cancellationToken);
            status = "FAIL";
            failureStage = "PreUpload";
            failure = "A clean GPT conversation could not be established.";
        }
        else
        {
            initialAttachmentCount = await _client.GetAttachmentCountAsync(cancellationToken);
            attachmentDiagnostics = await _client.GetAttachmentDiagnosticsAsync(cancellationToken);
            status = initialAttachmentCount == 0 ? "PASS" : "FAIL";
            failureStage = status == "PASS" ? null : "PreUpload";
            failure = status == "PASS" ? null : "GPT clean conversation contained stale attachments.";
        }

        var telemetry = new
        {
            CaseId,
            OriginalPath = original,
            OriginalSha256 = originalSha,
            GeminiDraftPath = draft,
            GeminiDraftSha256 = draftSha,
            Readiness = readiness,
            InitialAttachmentCount = initialAttachmentCount,
            AttachmentDiagnostics = attachmentDiagnostics,
            AttachmentsUploaded = false,
            PromptSubmitted = false,
            Status = status,
            FailureStage = failureStage,
            Failure = failure,
            CompletedAt = DateTimeOffset.UtcNow
        };
        await WriteJsonAsync(Path.Combine(outputRoot, "gpt_preupload_check.json"), telemetry, cancellationToken);
        return new GptPreUploadCheckResult(status, initialAttachmentCount, readiness, failureStage, failure);
    }

    /// <summary>
    /// Opens ChatGPT's ordinary attachment UI and performs exactly one local
    /// image upload. It never inserts or submits a prompt.
    /// </summary>
    public async Task<GptAttachmentUploadSpikeResult> RunAttachmentUploadContractSpikeAsync(
        string repoRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        var outputRoot = Path.Combine(repoRoot, "calibration", "gpt-attachment-upload-spike");
        Directory.CreateDirectory(outputRoot);
        var startedAt = DateTimeOffset.UtcNow;
        var originalPath = ResolveOriginalPath(repoRoot);

        GptAttachmentUploadSpikeResult result;
        try
        {
            result = await _client.RunSingleImageAttachmentUploadSpikeAsync(originalPath, cancellationToken);
        }
        catch (Exception ex)
        {
            result = new GptAttachmentUploadSpikeResult
            {
                TestFilePath = originalPath,
                TestFileExists = File.Exists(originalPath),
                TestFileExtension = Path.GetExtension(originalPath),
                FailureStage = "SpikeExecution",
                FailureReason = ex.ToString()
            };
        }

        var telemetry = new
        {
            SpikeId = $"gpt_attachment_upload_CAL01_{Guid.NewGuid():N}",
            CaseId,
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.UtcNow,
            ReadinessPassed = result.ReadinessPassed,
            result.AttachmentUiActivated,
            result.InitialAttachmentCount,
            result.FileInputCountBefore,
            result.FileInputCountAfter,
            result.FileInputsBefore,
            result.FileInputsAfter,
            result.AttachmentButtonCandidates,
            result.SelectedInputIndex,
            result.SelectedInputAccept,
            result.SelectedInputMultiple,
            result.SelectedInputFrame,
            result.NodeIdentifierType,
            result.NodeIdentifierValue,
            result.FrameDiagnostics,
            result.TestFilePath,
            result.TestFileExists,
            result.TestFileSizeBytes,
            result.TestFileExtension,
            result.TestFileReadable,
            SetFileInputFilesMethod = result.SetFileInputFilesInvoked ? "DOM.setFileInputFiles" : null,
            result.SetFileInputFilesInvoked,
            result.ExactCdpResult,
            result.ExactCdpError,
            result.ObservedAttachmentCount,
            result.AttachmentDiagnostics,
            result.AttachmentPreviewDetected,
            result.AttachmentPreviewEvidence,
            result.AttachmentReady,
            result.FailureStage,
            result.FailureReason,
            PromptSubmitted = false,
            GenerationStarted = false
        };
        await WriteJsonAsync(Path.Combine(outputRoot, "gpt_attachment_upload_spike_telemetry.json"), telemetry, cancellationToken);

        var report = $"# GPT Attachment Upload Contract Spike\n\n" +
            $"- Result: **{(result.AttachmentReady ? "PASS" : "FAIL")}**\n" +
            $"- Readiness passed: `{result.ReadinessPassed}`\n" +
            $"- Attachment UI activated: `{result.AttachmentUiActivated}`\n" +
            $"- File inputs before / after: `{result.FileInputCountBefore}` / `{result.FileInputCountAfter}`\n" +
            $"- Selected input: `{result.SelectedInputIndex}` (`{result.SelectedInputAccept}`), frame `{result.SelectedInputFrame}`\n" +
            $"- CDP identifier: `{result.NodeIdentifierType}` = `{result.NodeIdentifierValue}`\n" +
            $"- Test file: `{result.TestFilePath}` ({result.TestFileSizeBytes} bytes; readable `{result.TestFileReadable}`)\n" +
            $"- Upload call invoked: `{result.SetFileInputFilesInvoked}`\n" +
            $"- Observed attachments: `{result.ObservedAttachmentCount}`\n" +
            $"- Preview detected / ready: `{result.AttachmentPreviewDetected}` / `{result.AttachmentReady}`\n" +
            $"- Failure stage: `{result.FailureStage}`\n" +
            $"- Failure: `{result.FailureReason}`\n" +
            $"- Prompt submitted: `false`; generation started: `false`\n\n" +
            $"Telemetry: `gpt_attachment_upload_spike_telemetry.json`\n";
        await File.WriteAllTextAsync(Path.Combine(outputRoot, "GPT_ATTACHMENT_UPLOAD_SPIKE_REPORT.md"), report, Encoding.UTF8, cancellationToken);
        return result;
    }

    /// <summary>
    /// Upload-only CAL01 contract spike. It uses the exact frozen input paths,
    /// uploads each image through a fresh normal file-chooser interaction, and
    /// stops once the composer visibly contains two attachments.
    /// </summary>
    public async Task<GptTwoAttachmentUploadSpikeResult> RunTwoAttachmentUploadSpikeAsync(
        string repoRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        const string originalPath = @"E:\IMAGENES TEST\20170521_151003.jpg";
        const string draftPath = @"D:\IdeaProjects\PERSONAL\OpenIMG\calibration\phase4f2-general-authority-pilot-rerun6-20261001\CAL01\generated_candidate.png";
        var outputRoot = Path.Combine(repoRoot, "calibration", "gpt-two-attachment-upload-spike");
        Directory.CreateDirectory(outputRoot);
        var operationId = $"gpt_two_attachment_upload_CAL01_{Guid.NewGuid():N}";
        var startedAt = DateTimeOffset.UtcNow;
        GptTwoAttachmentUploadSpikeResult result;
        string? originalSha = null;
        string? draftSha = null;

        try
        {
            originalSha = await HashFileAsync(originalPath, cancellationToken);
            draftSha = await HashFileAsync(draftPath, cancellationToken);
            await WriteJsonAsync(Path.Combine(outputRoot, "input_ownership.json"), new
            {
                OperationId = operationId,
                OriginalPath = originalPath,
                OriginalExists = File.Exists(originalPath),
                OriginalReadable = true,
                OriginalSizeBytes = new FileInfo(originalPath).Length,
                OriginalSha256 = originalSha,
                GeminiDraftPath = draftPath,
                GeminiDraftExists = File.Exists(draftPath),
                GeminiDraftReadable = true,
                GeminiDraftSizeBytes = new FileInfo(draftPath).Length,
                GeminiDraftSha256 = draftSha
            }, cancellationToken);

            result = await _client.RunTwoImageAttachmentUploadSpikeAsync(originalPath, draftPath, cancellationToken);
        }
        catch (Exception ex)
        {
            result = new GptTwoAttachmentUploadSpikeResult
            {
                FailureStage = "InputValidationOrSpikeExecution",
                FailureReason = ex.ToString()
            };
        }

        await WriteJsonAsync(Path.Combine(outputRoot, "gpt_two_attachment_upload_telemetry.json"), new
        {
            OperationId = operationId,
            CaseId,
            OriginalPath = originalPath,
            OriginalSha256 = originalSha,
            GeminiDraftPath = draftPath,
            GeminiDraftSha256 = draftSha,
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.UtcNow,
            ReadinessPassed = result.ReadinessPassed,
            result.InitialAttachmentCount,
            Attachment1ExpectedRole = "Original",
            Attachment1BackendNodeId = result.Attachment1?.NodeIdentifierValue,
            Attachment1UploadSucceeded = result.Attachment1?.AttachmentReady == true,
            Attachment1UploadCompleted = result.Attachment1?.SetFileInputFilesInvoked == true,
            AttachmentCountAfterAttachment1 = result.Attachment1?.ObservedAttachmentCount,
            Attachment1FileSha256 = originalSha,
            Attachment2ExpectedRole = "GeminiDraft",
            Attachment2BackendNodeId = result.Attachment2?.NodeIdentifierValue,
            Attachment2UploadSucceeded = result.Attachment2?.AttachmentReady == true,
            Attachment2UploadCompleted = result.Attachment2?.SetFileInputFilesInvoked == true,
            AttachmentCountAfterAttachment2 = result.Attachment2?.ObservedAttachmentCount,
            Attachment2FileSha256 = draftSha,
            result.ObservedAttachmentCount,
            result.AttachmentOrderVerified,
            result.AttachmentOwnershipVerified,
            Attachment1Diagnostics = result.Attachment1,
            Attachment2Diagnostics = result.Attachment2,
            PromptSubmitted = false,
            GenerationStarted = false,
            result.FailureStage,
            result.FailureReason
        }, cancellationToken);

        var pass = result.ReadinessPassed && result.InitialAttachmentCount == 0 &&
            result.Attachment1?.AttachmentReady == true && result.Attachment1.ObservedAttachmentCount == 1 &&
            result.Attachment2?.AttachmentReady == true && result.Attachment2.ObservedAttachmentCount == 2 &&
            result.ObservedAttachmentCount == 2;
        var report = $"# GPT Two-Attachment Upload Spike\n\n" +
            $"- Result: **{(pass ? "PASS" : "FAIL")}**\n" +
            $"- Operation: `{operationId}`\n" +
            $"- Readiness passed / initial count: `{result.ReadinessPassed}` / `{result.InitialAttachmentCount}`\n" +
            $"- Attachment 1 (Original): backendNodeId `{result.Attachment1?.NodeIdentifierValue}`, upload `{result.Attachment1?.AttachmentReady}`, count `{result.Attachment1?.ObservedAttachmentCount}`\n" +
            $"- Attachment 2 (Gemini draft): backendNodeId `{result.Attachment2?.NodeIdentifierValue}`, upload `{result.Attachment2?.AttachmentReady}`, count `{result.Attachment2?.ObservedAttachmentCount}`\n" +
            $"- Final observed count: `{result.ObservedAttachmentCount}`\n" +
            $"- DOM order verified: `{result.AttachmentOrderVerified}`; sequential input ownership verified: `{result.AttachmentOwnershipVerified}`\n" +
            $"- Failure stage: `{result.FailureStage}`\n" +
            $"- Failure reason: `{result.FailureReason}`\n" +
            $"- Prompt submitted / generation started: `false` / `false`\n\n" +
            "The spike stops at the two visible attachments. No prompt, generation, download, or validation is performed.\n";
        await File.WriteAllTextAsync(Path.Combine(outputRoot, "GPT_TWO_ATTACHMENT_UPLOAD_SPIKE_REPORT.md"), report, Encoding.UTF8, cancellationToken);
        return result;
    }

    private static string ResolveOriginalPath(string repoRoot)
    {
        var referencePath = Path.Combine(repoRoot, "calibration", SourceRunName, CaseId, "source_reference.json");
        if (!File.Exists(referencePath)) throw new FileNotFoundException("Frozen CAL01 source reference is missing.", referencePath);
        using var document = JsonDocument.Parse(File.ReadAllText(referencePath));
        var original = document.RootElement.GetProperty("SourcePath").GetString();
        if (string.IsNullOrWhiteSpace(original) || !File.Exists(original))
            throw new FileNotFoundException("CAL01 original source image is missing.", original);
        return Path.GetFullPath(original);
    }

    private static (string Original, string Draft) ResolveInputs(string repoRoot)
    {
        var caseRoot = Path.Combine(repoRoot, "calibration", SourceRunName, CaseId);
        var referencePath = Path.Combine(caseRoot, "source_reference.json");
        if (!File.Exists(referencePath)) throw new FileNotFoundException("Frozen CAL01 source reference is missing.", referencePath);
        using var document = JsonDocument.Parse(File.ReadAllText(referencePath));
        var root = document.RootElement;
        var original = root.GetProperty("SourcePath").GetString();
        var draft = root.GetProperty("CandidatePath").GetString();
        if (string.IsNullOrWhiteSpace(original) || !File.Exists(original)) throw new FileNotFoundException("Original source image is missing.", original);
        if (string.IsNullOrWhiteSpace(draft) || !File.Exists(draft)) throw new FileNotFoundException("Frozen Gemini draft is missing.", draft);
        return (original, draft);
    }

    private static string? ClassifyFailureStage(GenerationOwnershipContext context, string? currentStage)
    {
        if (!string.IsNullOrWhiteSpace(context.ProviderFailureStage))
            return context.ProviderFailureStage;
        if (!context.ProviderReadinessConfirmed)
            return context.ProviderReadinessFailureStage ?? "DomReadiness";
        if (!context.PromptSentAt.HasValue)
            return context.AttachmentCountAfterUpload == 2 ? "PromptSubmission" : "AttachmentUpload";
        if (!context.NewGeneratedImageDetected)
            return "Generation";
        if (!context.DownloadOwnedByCurrentOperation)
            return "Download";
        return currentStage;
    }

    private async Task<string> GetDiagnosticsSafelyAsync(CancellationToken cancellationToken)
    {
        try { return await _client.GetOperationDiagnosticsJsonAsync(cancellationToken); }
        catch (Exception ex) { return JsonSerializer.Serialize(new { Error = ex.Message }); }
    }

    private static (int Width, int Height) ReadDimensions(string path)
    {
        using var image = Cv2.ImRead(path, ImreadModes.Unchanged);
        return image.Empty() ? (0, 0) : (image.Width, image.Height);
    }

    private static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private static async Task WriteJsonAsync(string path, object value, CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
    }

    private static async Task WriteReportAsync(string outputRoot, object telemetry, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(telemetry, new JsonSerializerOptions { WriteIndented = true });
        using var document = JsonDocument.Parse(json);
        var status = document.RootElement.GetProperty("FinalStatus").GetString();
        var operation = document.RootElement.GetProperty("GptOperationId").GetString();
        var report = $"# GPT CAL01 Corrective E2E Spike\n\n" +
                     $"- Case: **{CaseId}**\n" +
                     $"- Result: **{status}**\n" +
                     $"- Operation: `{operation}`\n" +
                     $"- Prompt submitted: `{document.RootElement.TryGetProperty("PromptSubmitted", out var promptSubmitted) && promptSubmitted.GetBoolean()}`\n" +
                     $"- Submission acknowledged: `{document.RootElement.TryGetProperty("SubmissionAcknowledged", out var submissionAck) && submissionAck.GetBoolean()}`\n" +
                     $"- Generated image downloaded: `{document.RootElement.TryGetProperty("DownloadCompleted", out var downloadCompleted) && downloadCompleted.GetBoolean()}`\n" +
                     $"- Barrier 3: **NOT RUN**\n" +
                     $"- Barrier 4: **NOT RUN**\n" +
                     $"- Human quality verdict: **PENDING**\n\n" +
                     $"Operation artifacts are in `{operation}/`.\n";
        await File.WriteAllTextAsync(Path.Combine(outputRoot, "GPT_CORRECTIVE_E2E_SPIKE_REPORT.md"), report, cancellationToken);
    }
}

public sealed record GptTwoImageCorrectiveSpikeResult(
    string Status,
    string OperationId,
    string OutputRoot,
    string? FinalPath,
    string? Failure);

public sealed record GptPreUploadCheckResult(
    string Status,
    int? InitialAttachmentCount,
    GptWebReadinessResult Readiness,
    string? FailureStage,
    string? Failure);
