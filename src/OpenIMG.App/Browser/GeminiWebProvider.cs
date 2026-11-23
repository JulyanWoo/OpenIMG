using System.IO;
using Microsoft.Extensions.Logging;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Parsing;
using OpenIMG.Core.Models;

namespace OpenIMG.App.Browser;

public class GeminiWebProvider : IImageAiProvider
{
    private readonly IGeminiWebClient _client;
    private readonly OpenImgOptions _options;
    private readonly ILogger<GeminiWebProvider> _logger;

    public GeminiWebProvider(
        IGeminiWebClient client,
        OpenImgOptions options,
        ILogger<GeminiWebProvider> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public async Task<GeminiCompatibilityReport> CheckCompatibilityAsync(CancellationToken cancellationToken = default)
    {
        return await _client.CheckCompatibilityAsync(cancellationToken);
    }

    public async Task<(bool Success, string Response)> PerformHandshakeAsync(CancellationToken cancellationToken = default)
    {
        return await _client.PerformHandshakeAsync(cancellationToken);
    }

    public async Task<FurnitureAnalysis> AnalyzeFurnitureImageAsync(
        string imagePath,
        string prompt,
        CancellationToken cancellationToken = default)
    {
        using var browserLock = await _client.AcquireBrowserLockAsync(cancellationToken);
        _logger.LogInformation("Starting structured furniture analysis for image: {ImagePath}", imagePath);

        await _client.StartNewChatAsync(cancellationToken);
        await Task.Delay(1000, cancellationToken);

        var uploaded = await _client.UploadImageAsync(imagePath, cancellationToken);
        if (!uploaded)
        {
            _logger.LogWarning("Automated file upload injection returned false for {ImagePath}", imagePath);
        }

        // Verify attachment presence in DOM before sending analysis prompt
        bool attachmentConfirmed = false;
        var uploadWaitStart = DateTime.UtcNow;
        while (DateTime.UtcNow - uploadWaitStart < TimeSpan.FromSeconds(10))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _client.HasAttachmentAsync(cancellationToken))
            {
                attachmentConfirmed = true;
                _logger.LogInformation("Attachment presence confirmed in Gemini DOM for {ImagePath}", imagePath);
                break;
            }
            await Task.Delay(1000, cancellationToken);
        }

        if (!attachmentConfirmed)
        {
            _logger.LogError("Attachment was not detected in Gemini DOM for {ImagePath}. Aborting prompt.", imagePath);
            throw new InvalidOperationException($"Image upload failed: attachment presence was not confirmed in Gemini DOM for {Path.GetFileName(imagePath)}.");
        }

        await _client.SendPromptAsync(prompt, cancellationToken);

        var timeout = TimeSpan.FromSeconds(_options.ResponseTimeoutSeconds);
        var responded = await _client.WaitForResponseAsync(timeout, cancellationToken);

        if (!responded)
        {
            throw new TimeoutException("Timed out waiting for Gemini analysis response.");
        }

        var responseText = await _client.ReadLatestTextResponseAsync(cancellationToken);
        _logger.LogInformation("Received analysis response ({Length} chars)", responseText.Length);

        return FurnitureAnalysisParser.Parse(responseText);
    }

    public Task<string> GenerateRestorationAsync(
        string imagePath,
        string restorationPrompt,
        string tempDownloadDirectory,
        CancellationToken cancellationToken = default)
    {
        var context = new GenerationOwnershipContext
        {
            GenerationOperationId = $"gen_{Guid.NewGuid():N}",
            ExpectedSourcePath = imagePath
        };
        return GenerateRestorationScopedAsync(imagePath, restorationPrompt, tempDownloadDirectory, context, cancellationToken);
    }

    public async Task<string> GenerateRestorationScopedAsync(
        string imagePath,
        string restorationPrompt,
        string tempDownloadDirectory,
        GenerationOwnershipContext context,
        CancellationToken cancellationToken = default)
    {
        using var browserLock = await _client.AcquireBrowserLockAsync(cancellationToken);
        _logger.LogInformation("[{OpId}] Requesting scoped image restoration from Gemini for: {ImagePath}",
            context.GenerationOperationId, imagePath);

        // 1. Fresh Chat Creation
        if (!await _client.StartNewChatAsync(cancellationToken))
            throw new InvalidOperationException("[GenerationOwnership] Aborted: Gemini fresh chat did not reach a ready composer.");

        // 2. Pre-upload Invariants: AttachmentCountBeforeUpload must be 0
        var preAttachCount = await _client.GetAttachmentCountAsync(cancellationToken);
        if (preAttachCount > 0)
        {
            _logger.LogWarning("[{OpId}] Detected {Count} stale attachments in fresh chat. Clearing...",
                context.GenerationOperationId, preAttachCount);
            await _client.ClearAttachmentsAsync(cancellationToken);
            await Task.Delay(500, cancellationToken);
            preAttachCount = await _client.GetAttachmentCountAsync(cancellationToken);
            if (preAttachCount > 0)
            {
                // Re-attempt StartNewChat
                if (!await _client.StartNewChatAsync(cancellationToken))
                    throw new InvalidOperationException("[GenerationOwnership] Aborted: replacement Gemini chat did not reach a ready composer.");
                preAttachCount = await _client.GetAttachmentCountAsync(cancellationToken);
            }
        }
        context.AttachmentCountBeforeUpload = preAttachCount;
        context.FreshChatConfirmed = (preAttachCount == 0);
        if (preAttachCount != 0)
        {
            throw new InvalidOperationException($"[GenerationOwnership] Aborted: Fresh chat had {preAttachCount} attachments before upload (expected 0).");
        }

        // 3. Baseline counts before upload & prompt
        context.ExistingAssistantResponseCount = await _client.GetAssistantResponseCountAsync(cancellationToken);
        context.ExistingGeneratedImageCount = await _client.GetGeneratedImageCountAsync(cancellationToken);

        // 4. Upload exactly 1 image
        var uploaded = await _client.UploadImageAsync(imagePath, cancellationToken);
        var postAttachWaitStart = DateTime.UtcNow;
        int postAttachCount = 0;
        while (DateTime.UtcNow - postAttachWaitStart < TimeSpan.FromSeconds(10))
        {
            cancellationToken.ThrowIfCancellationRequested();
            postAttachCount = await _client.GetAttachmentCountAsync(cancellationToken);
            if (postAttachCount > 0) break;
            await Task.Delay(500, cancellationToken);
        }

        context.AttachmentCountAfterUpload = postAttachCount;
        context.ObservedAttachmentChips = await _client.GetAttachmentChipsAsync(cancellationToken);

        // Hard Invariant Check: exactly 1 attachment
        if (postAttachCount != 1)
        {
            throw new InvalidOperationException(
                $"[GenerationOwnership] Aborted: Exactly 1 attachment required after upload, but found {postAttachCount} for {Path.GetFileName(imagePath)}.");
        }

        // 5. Send Prompt
        context.PromptSentAt = DateTimeOffset.UtcNow;
        await _client.SendPromptAsync(restorationPrompt, cancellationToken);

        // 6. Wait for scoped generated image
        var timeout = TimeSpan.FromSeconds(_options.ResponseTimeoutSeconds);
        var imageGenerated = await _client.WaitForScopedGeneratedImageAsync(
            context.ExistingAssistantResponseCount,
            context.ExistingGeneratedImageCount,
            timeout,
            cancellationToken);

        if (!imageGenerated)
        {
            throw new TimeoutException($"[{context.GenerationOperationId}] Timed out waiting for Gemini to generate restored image.");
        }

        var postResponseCount = await _client.GetAssistantResponseCountAsync(cancellationToken);
        var postImageCount = await _client.GetGeneratedImageCountAsync(cancellationToken);
        context.NewResponseDetected = postResponseCount > context.ExistingAssistantResponseCount;
        context.NewGeneratedImageDetected = postImageCount > context.ExistingGeneratedImageCount;
        context.GeneratedImageCreatedAfterPrompt = true;

        if (!context.NewResponseDetected || !context.NewGeneratedImageDetected)
        {
            throw new InvalidOperationException(
                $"[{context.GenerationOperationId}] Generation ownership invariant failed: NewResponseDetected={context.NewResponseDetected}, NewGeneratedImageDetected={context.NewGeneratedImageDetected}");
        }

        // 7. Scoped Download to isolated path: Temp/{GenerationOperationId}/candidate.png
        var opTempDir = Path.Combine(tempDownloadDirectory, context.GenerationOperationId);
        Directory.CreateDirectory(opTempDir);
        var tempTargetFile = Path.Combine(opTempDir, "candidate.png");

        var downloadTimeout = TimeSpan.FromSeconds(_options.DownloadTimeoutSeconds);
        var downloadedPath = await _client.DownloadScopedGeneratedImageAsync(
            context.GenerationOperationId,
            tempTargetFile,
            context.ExistingAssistantResponseCount,
            context.ExistingGeneratedImageCount,
            downloadTimeout,
            cancellationToken);

        if (string.IsNullOrEmpty(downloadedPath) || !File.Exists(downloadedPath))
        {
            throw new FileNotFoundException($"[{context.GenerationOperationId}] Scoped generated image download failed or file does not exist.", tempTargetFile);
        }

        context.DownloadOwnedByCurrentOperation = true;
        context.DownloadedTempPath = downloadedPath;

        return downloadedPath;
    }

    public async Task<string> GenerateRestorationMultiViewScopedAsync(
        IReadOnlyList<string> imagePaths,
        string restorationPrompt,
        string tempDownloadDirectory,
        GenerationOwnershipContext context,
        CancellationToken cancellationToken = default)
    {
        if (imagePaths is null || imagePaths.Count is < 2 or > 3)
            throw new ArgumentException("Multi-view restoration requires two or three original images.", nameof(imagePaths));
        if (imagePaths.Any(path => !File.Exists(path)))
            throw new FileNotFoundException("One or more multi-view source images do not exist.");

        using var browserLock = await _client.AcquireBrowserLockAsync(cancellationToken);
        _logger.LogInformation("[{OpId}] Requesting multi-view restoration from Gemini with {Count} original views", context.GenerationOperationId, imagePaths.Count);
        if (!await _client.StartNewChatAsync(cancellationToken))
            throw new InvalidOperationException("[GenerationOwnership] Multi-view fresh chat did not reach a ready composer.");

        var preAttachCount = await _client.GetAttachmentCountAsync(cancellationToken);
        context.AttachmentCountBeforeUpload = preAttachCount;
        context.FreshChatConfirmed = preAttachCount == 0;
        if (preAttachCount != 0)
            throw new InvalidOperationException($"[GenerationOwnership] Multi-view fresh chat had {preAttachCount} attachments before upload.");

        context.ExistingAssistantResponseCount = await _client.GetAssistantResponseCountAsync(cancellationToken);
        context.ExistingGeneratedImageCount = await _client.GetGeneratedImageCountAsync(cancellationToken);
        await _client.UploadImagesAsync(imagePaths, cancellationToken);
        var waitStart = DateTime.UtcNow;
        var postAttachCount = 0;
        while (DateTime.UtcNow - waitStart < TimeSpan.FromSeconds(10))
        {
            cancellationToken.ThrowIfCancellationRequested();
            postAttachCount = await _client.GetAttachmentCountAsync(cancellationToken);
            if (postAttachCount >= imagePaths.Count) break;
            await Task.Delay(500, cancellationToken);
        }
        context.AttachmentCountAfterUpload = postAttachCount;
        context.ObservedAttachmentChips = await _client.GetAttachmentChipsAsync(cancellationToken);
        if (postAttachCount != imagePaths.Count)
            throw new InvalidOperationException($"[GenerationOwnership] Expected {imagePaths.Count} multi-view attachments, observed {postAttachCount}.");

        context.PromptSentAt = DateTimeOffset.UtcNow;
        await _client.SendPromptAsync(restorationPrompt, cancellationToken);
        var timeout = TimeSpan.FromSeconds(_options.ResponseTimeoutSeconds);
        if (!await _client.WaitForScopedGeneratedImageAsync(context.ExistingAssistantResponseCount, context.ExistingGeneratedImageCount, timeout, cancellationToken))
            throw new TimeoutException($"[{context.GenerationOperationId}] Timed out waiting for multi-view restoration.");

        context.NewResponseDetected = await _client.GetAssistantResponseCountAsync(cancellationToken) > context.ExistingAssistantResponseCount;
        context.NewGeneratedImageDetected = await _client.GetGeneratedImageCountAsync(cancellationToken) > context.ExistingGeneratedImageCount;
        context.GeneratedImageCreatedAfterPrompt = true;
        if (!context.NewResponseDetected || !context.NewGeneratedImageDetected)
            throw new InvalidOperationException($"[{context.GenerationOperationId}] Multi-view generation ownership invariant failed.");

        var opTempDir = Path.Combine(tempDownloadDirectory, context.GenerationOperationId);
        Directory.CreateDirectory(opTempDir);
        var target = Path.Combine(opTempDir, "candidate.png");
        var downloaded = await _client.DownloadScopedGeneratedImageAsync(context.GenerationOperationId, target,
            context.ExistingAssistantResponseCount, context.ExistingGeneratedImageCount,
            TimeSpan.FromSeconds(_options.DownloadTimeoutSeconds), cancellationToken);
        if (string.IsNullOrWhiteSpace(downloaded) || !File.Exists(downloaded))
            throw new FileNotFoundException($"[{context.GenerationOperationId}] Multi-view download failed.", target);
        context.DownloadOwnedByCurrentOperation = true;
        context.DownloadedTempPath = downloaded;
        return downloaded;
    }

    public async Task<GeminiValidationReport> ValidateRestorationAsync(
        string originalImagePath,
        string restoredImagePath,
        string validationPrompt,
        CancellationToken cancellationToken = default)
    {
        using var browserLock = await _client.AcquireBrowserLockAsync(cancellationToken);
        _logger.LogInformation("Requesting comparative Gemini validation...");

        await _client.StartNewChatAsync(cancellationToken);
        await Task.Delay(1000, cancellationToken);

        await _client.UploadImagesAsync(new[] { originalImagePath, restoredImagePath }, cancellationToken);
        await Task.Delay(1500, cancellationToken);

        await _client.SendPromptAsync(validationPrompt, cancellationToken);

        var timeout = TimeSpan.FromSeconds(_options.ResponseTimeoutSeconds);
        var responded = await _client.WaitForResponseAsync(timeout, cancellationToken);

        if (!responded)
        {
            return new GeminiValidationReport
            {
                Decision = "UNCERTAIN",
                Notes = "Timed out waiting for comparative Gemini validation response."
            };
        }

        var responseText = await _client.ReadLatestTextResponseAsync(cancellationToken);
        return GeminiValidationParser.Parse(responseText);
    }
}
