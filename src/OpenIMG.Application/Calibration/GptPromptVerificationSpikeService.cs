using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Prompts;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Restoration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

/// <summary>One CAL01-only orchestration spike that stops after composer verification; it never submits.</summary>
public sealed class GptPromptVerificationSpikeService
{
    private readonly ILocalAnalysisEngine _localAnalysis;
    private readonly IFurnitureAnalysisContractAdapter _contractAdapter;
    private readonly ICorrectiveRestorationPromptCompiler _promptCompiler;
    private readonly CorrectiveDifferenceAnalyzer _differenceAnalyzer;
    private readonly ILocalImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly IGptWebClient _client;

    public GptPromptVerificationSpikeService(
        ILocalAnalysisEngine localAnalysis,
        IFurnitureAnalysisContractAdapter contractAdapter,
        ICorrectiveRestorationPromptCompiler promptCompiler,
        CorrectiveDifferenceAnalyzer differenceAnalyzer,
        ILocalImageValidator validator,
        ValidationDecisionEngine decisionEngine,
        IGptWebClient client)
    {
        _localAnalysis = localAnalysis;
        _contractAdapter = contractAdapter;
        _promptCompiler = promptCompiler;
        _differenceAnalyzer = differenceAnalyzer;
        _validator = validator;
        _decisionEngine = decisionEngine;
        _client = client;
    }

    public async Task<GptPromptVerificationSpikeResult> RunAsync(string repoRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        const string caseId = "CAL01";
        const string expectedOriginal = @"E:\IMAGENES TEST\20170521_151003.jpg";
        const string expectedDraft = @"D:\IdeaProjects\PERSONAL\OpenIMG\calibration\phase4f2-general-authority-pilot-rerun6-20261001\CAL01\generated_candidate.png";
        var outputRoot = Path.Combine(repoRoot, "calibration", "gpt-prompt-verification-spike");
        var operationId = $"gpt_prompt_verification_{caseId}_{Guid.NewGuid():N}";
        var operationRoot = Path.Combine(outputRoot, operationId);
        Directory.CreateDirectory(operationRoot);

        string? originalSha = null;
        string? draftSha = null;
        int? initialCount = null;
        GptTwoAttachmentUploadSpikeResult? upload = null;
        GptPromptInsertionVerificationResult? verification = null;
        var readinessPassed = false;
        var promptInserted = false;
        var failureStage = "InputOwnership";
        string? failureReason = null;
        var startedAt = DateTimeOffset.UtcNow;

        try
        {
            var (original, draft) = ResolveInputs(repoRoot);
            if (!Path.GetFullPath(original).Equals(Path.GetFullPath(expectedOriginal), StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFullPath(draft).Equals(Path.GetFullPath(expectedDraft), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Frozen CAL01 input paths differ from those authorized for this prompt-verification spike.");

            originalSha = await HashFileAsync(original, cancellationToken);
            draftSha = await HashFileAsync(draft, cancellationToken);
            await WriteJsonAsync(Path.Combine(operationRoot, "input_ownership.json"), new
            {
                OperationId = operationId, CaseId = caseId,
                OriginalPath = original, OriginalSha256 = originalSha,
                GeminiDraftPath = draft, GeminiDraftSha256 = draftSha,
                HumanGroundTruthUsedForPrompt = false
            }, cancellationToken);

            failureStage = "DomReadiness";
            var readiness = await _client.AssessReadinessAsync(cancellationToken);
            readinessPassed = readiness.IsReady;
            if (!readinessPassed)
                throw new InvalidOperationException($"GPT readiness failed at {readiness.FailureStage}: {readiness.FailureReason}");

            failureStage = "CleanChat";
            if (!await _client.StartNewChatAsync(cancellationToken))
                throw new InvalidOperationException("A clean GPT conversation could not be established.");
            initialCount = await _client.GetAttachmentCountAsync(cancellationToken);
            if (initialCount != 0)
                throw new InvalidOperationException($"Expected zero attachments in the clean chat, found {initialCount}.");

            failureStage = "AttachmentUpload";
            upload = await _client.UploadImagesSequentiallyAsync(original, draft, cancellationToken);
            if (upload.Attachment1?.ObservedAttachmentCount != 1 || upload.Attachment1.AttachmentReady != true ||
                upload.Attachment2?.ObservedAttachmentCount != 2 || upload.Attachment2.AttachmentReady != true ||
                upload.ObservedAttachmentCount != 2)
                throw new InvalidOperationException(upload.FailureReason ?? "Sequential upload did not confirm exactly 1 then 2 attachments.");

            failureStage = "LocalAnalysisAndPrompt";
            var analysis = await _localAnalysis.AnalyzeAsync(original, cancellationToken);
            var contract = _contractAdapter.FromLocal(analysis);
            var comparison = await _validator.ValidateAsync(
                original,
                draft,
                _contractAdapter.ToLegacy(contract),
                Path.Combine(operationRoot, "gemini-draft-validation"),
                $"{caseId}_gemini_draft",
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
            if (correctiveContract.Route == OpenIMG.Core.Enums.CorrectiveRestorationRoute.NeedsReview)
                throw new InvalidOperationException("Prompt verification was withheld because local evidence requires human review.");
            var prompt = _promptCompiler.Compile(correctiveContract);
            await File.WriteAllTextAsync(Path.Combine(operationRoot, "gpt_corrective_prompt.txt"), prompt, Encoding.UTF8, cancellationToken);

            failureStage = "PromptInsertion";
            verification = await _client.InsertAndVerifyPromptAsync(prompt, cancellationToken);
            promptInserted = verification.PromptInserted;
            if (!verification.PromptContentVerified)
            {
                failureStage = verification.FailureStage is "SendControlUnavailable" ? "SendControlUnavailable" : verification.FailureStage;
                failureReason = verification.FailureReason;
            }
            else if (!verification.SendButtonDetected || !verification.SendButtonEnabled)
            {
                failureStage = "SendControlUnavailable";
                failureReason = "The prompt was verified, but ChatGPT did not expose an enabled normal send button.";
            }
            else
            {
                failureStage = "Completed";
            }
        }
        catch (Exception exception)
        {
            failureReason ??= exception.ToString();
        }

        var matches = verification?.CanonicalContentMatches == true;
        var pass = readinessPassed && initialCount == 0 && upload?.ObservedAttachmentCount == 2 &&
            promptInserted && verification?.PromptContentVerified == true && matches &&
            verification.SendButtonDetected && verification.SendButtonEnabled;
        if (!pass && failureStage == "Completed") failureStage = "PromptVerification";

        var telemetry = new
        {
            OperationId = operationId, CaseId = caseId,
            OriginalPath = expectedOriginal, OriginalSha256 = originalSha,
            GeminiDraftPath = expectedDraft, GeminiDraftSha256 = draftSha,
            ReadinessPassed = readinessPassed,
            InitialAttachmentCount = initialCount,
            AttachmentCountAfterOriginal = upload?.Attachment1?.ObservedAttachmentCount,
            AttachmentCountAfterGemini = upload?.Attachment2?.ObservedAttachmentCount,
            ObservedAttachmentCount = upload?.ObservedAttachmentCount,
            InsertionMethod = verification?.InsertionMethod,
            CompiledPromptLength = verification?.CompiledPromptLength,
            ComposerRawTextLength = verification?.ComposerRawTextLength,
            ComposerInnerTextLength = verification?.ComposerInnerTextLength,
            ComposerTextContentLength = verification?.ComposerTextContentLength,
            ComposerInnerHtmlLength = verification?.ComposerInnerHtmlLength,
            ComposerNewlineRepresentation = verification?.ComposerNewlineRepresentation,
            CanonicalCompiledLength = verification?.CanonicalCompiledLength,
            CanonicalComposerLength = verification?.CanonicalComposerLength,
            CanonicalCompiledSha256 = verification?.CanonicalCompiledSha256,
            CanonicalComposerSha256 = verification?.CanonicalComposerSha256,
            CanonicalTokenCount = verification?.CanonicalTokenCount,
            CanonicalContentMatches = verification?.CanonicalContentMatches,
            FirstMismatchIndex = verification?.FirstMismatchIndex,
            MismatchContext = verification?.MismatchContext,
            PrefixMatches = verification?.PrefixMatches,
            SuffixMatches = verification?.SuffixMatches,
            CompiledLineCount = verification?.CompiledLineCount,
            ComposerLineCount = verification?.ComposerLineCount,
            PromptInserted = promptInserted,
            PromptContentVerified = verification?.PromptContentVerified == true,
            InputEventObserved = verification?.InputEventObserved == true,
            SendButtonDetected = verification?.SendButtonDetected == true,
            SendButtonEnabled = verification?.SendButtonEnabled == true,
            PromptSubmitted = false,
            GenerationStarted = false,
            FailureStage = pass ? "Completed" : failureStage,
            FailureReason = failureReason,
            FinalStatus = pass ? "PASS" : "FAIL",
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.UtcNow
        };
        await WriteJsonAsync(Path.Combine(operationRoot, "gpt_prompt_verification_telemetry.json"), telemetry, cancellationToken);
        var report = $"# GPT Prompt Verification Spike\n\n" +
            $"- Operation: `{operationId}`\n- Result: **{(pass ? "PASS" : "FAIL")}**\n" +
            $"- Attachments: `{initialCount}` → `{upload?.Attachment1?.ObservedAttachmentCount}` → `{upload?.Attachment2?.ObservedAttachmentCount}`\n" +
            $"- Prompt inserted / verified: `{promptInserted}` / `{verification?.PromptContentVerified == true}`\n" +
            $"- Normalized content matches: `{matches}`\n" +
            $"- Send button detected / enabled: `{verification?.SendButtonDetected == true}` / `{verification?.SendButtonEnabled == true}`\n" +
            $"- Prompt submitted: **false**\n- Failure stage: `{(pass ? "Completed" : failureStage)}`\n- Failure: `{failureReason}`\n";
        await File.WriteAllTextAsync(Path.Combine(operationRoot, "GPT_PROMPT_VERIFICATION_SPIKE_REPORT.md"), report, cancellationToken);
        return new GptPromptVerificationSpikeResult(operationId, pass, readinessPassed, initialCount,
            upload?.Attachment1?.ObservedAttachmentCount, upload?.Attachment2?.ObservedAttachmentCount,
            upload?.ObservedAttachmentCount, verification, pass ? "Completed" : failureStage, failureReason, operationRoot);
    }

    private static (string Original, string Draft) ResolveInputs(string repoRoot)
    {
        var referencePath = Path.Combine(repoRoot, "calibration", "phase4f2-general-authority-pilot-rerun6-20261001", "CAL01", "source_reference.json");
        if (!File.Exists(referencePath)) throw new FileNotFoundException("Frozen CAL01 input reference is missing.", referencePath);
        using var document = JsonDocument.Parse(File.ReadAllText(referencePath));
        var original = document.RootElement.GetProperty("SourcePath").GetString();
        var draft = document.RootElement.GetProperty("CandidatePath").GetString();
        if (string.IsNullOrWhiteSpace(original) || !File.Exists(original)) throw new FileNotFoundException("CAL01 original is missing.", original);
        if (string.IsNullOrWhiteSpace(draft) || !File.Exists(draft)) throw new FileNotFoundException("Frozen CAL01 Gemini draft is missing.", draft);
        return (original, draft);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private static async Task WriteJsonAsync(string path, object value, CancellationToken cancellationToken) =>
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
}

public sealed record GptPromptVerificationSpikeResult(
    string OperationId,
    bool Passed,
    bool ReadinessPassed,
    int? InitialAttachmentCount,
    int? AttachmentCountAfterOriginal,
    int? AttachmentCountAfterGemini,
    int? ObservedAttachmentCount,
    GptPromptInsertionVerificationResult? Verification,
    string FailureStage,
    string? FailureReason,
    string OperationRoot);
