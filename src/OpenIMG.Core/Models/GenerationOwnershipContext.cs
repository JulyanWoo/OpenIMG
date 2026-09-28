using System;
using System.Collections.Generic;

namespace OpenIMG.Core.Models;

/// <summary>
/// Strict ownership and tracking context for an individual AI restoration operation.
/// Enforces 1-to-1 association between source, job, chat session, prompt, generated candidate, and download.
/// </summary>
public class GenerationOwnershipContext
{
    public string GenerationOperationId { get; set; } = string.Empty;
    public string CalibrationId { get; set; } = string.Empty;
    public string AssetId { get; set; } = string.Empty;
    public string ExpectedSourcePath { get; set; } = string.Empty;
    public string ExpectedSourceSha256 { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? PromptSentAt { get; set; }

    // DOM & Chat Baselines
    public int ExistingAssistantResponseCount { get; set; }
    public int ExistingGeneratedImageCount { get; set; }
    public int AttachmentCountBeforeUpload { get; set; }
    public int AttachmentCountAfterUpload { get; set; }
    public List<string> ObservedAttachmentChips { get; set; } = new();

    // Ownership & Invariant Verifications
    public bool FreshChatConfirmed { get; set; }
    public bool NewResponseDetected { get; set; }
    public bool NewGeneratedImageDetected { get; set; }
    public bool GeneratedImageCreatedAfterPrompt { get; set; }
    public bool DownloadOwnedByCurrentOperation { get; set; }
    public string? DownloadedTempPath { get; set; }
    public string? PersistedCandidatePath { get; set; }
    public string? PersistedCandidateSha256 { get; set; }
    public string? PersistedCandidateOperationId { get; set; }

    public void AssertPrePromptInvariants()
    {
        if (AttachmentCountBeforeUpload != 0)
        {
            throw new InvalidOperationException(
                $"[GenerationOwnership] Invariant violated: FreshChatAttachmentCountBeforeUpload was {AttachmentCountBeforeUpload}, expected 0.");
        }

        if (AttachmentCountAfterUpload != 1)
        {
            throw new InvalidOperationException(
                $"[GenerationOwnership] Invariant violated: AttachmentCountAfterUpload was {AttachmentCountAfterUpload}, expected exactly 1.");
        }
    }

    public void AssertPostGenerationInvariants()
    {
        if (!NewResponseDetected)
        {
            throw new InvalidOperationException(
                "[GenerationOwnership] Invariant violated: NewResponseDetected is false. No new assistant response was created.");
        }

        if (!NewGeneratedImageDetected)
        {
            throw new InvalidOperationException(
                "[GenerationOwnership] Invariant violated: NewGeneratedImageDetected is false. No new generated image was created.");
        }

        if (!GeneratedImageCreatedAfterPrompt)
        {
            throw new InvalidOperationException(
                "[GenerationOwnership] Invariant violated: GeneratedImageCreatedAfterPrompt is false. Image detected predated the prompt submission.");
        }

        if (!DownloadOwnedByCurrentOperation)
        {
            throw new InvalidOperationException(
                "[GenerationOwnership] Invariant violated: DownloadOwnedByCurrentOperation is false. Intercepted download was not claimed by this operation.");
        }
    }

    public void AssertPersistenceOwnership(string candidatePath, string candidateSha256, string targetCalOrAssetId)
    {
        if (string.IsNullOrEmpty(PersistedCandidateOperationId) || PersistedCandidateOperationId != GenerationOperationId)
        {
            throw new InvalidOperationException(
                $"[GenerationOwnership] Invariant violated: PersistedCandidateOperationId '{PersistedCandidateOperationId}' does not match active GenerationOperationId '{GenerationOperationId}'.");
        }

        if (!string.IsNullOrEmpty(CalibrationId) && CalibrationId != targetCalOrAssetId && AssetId != targetCalOrAssetId)
        {
            throw new InvalidOperationException(
                $"[GenerationOwnership] Invariant violated: Target asset/calibration mismatch: Context is '{CalibrationId}/{AssetId}' but target is '{targetCalOrAssetId}'.");
        }
    }
}
