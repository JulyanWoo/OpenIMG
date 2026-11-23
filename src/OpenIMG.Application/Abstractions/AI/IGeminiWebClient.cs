using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Abstractions.AI;

public interface IGeminiWebClient
{
    Task<bool> EnsureReadyAsync(CancellationToken cancellationToken = default);
    Task<bool> StartNewChatAsync(CancellationToken cancellationToken = default);
    Task<bool> UploadImageAsync(string imagePath, CancellationToken cancellationToken = default);
    Task<bool> UploadImagesAsync(IEnumerable<string> imagePaths, CancellationToken cancellationToken = default);
    Task<bool> HasAttachmentAsync(CancellationToken cancellationToken = default);
    Task<int> GetAttachmentCountAsync(CancellationToken cancellationToken = default);
    Task<List<string>> GetAttachmentChipsAsync(CancellationToken cancellationToken = default);
    Task<int> ClearAttachmentsAsync(CancellationToken cancellationToken = default);
    Task<int> GetAssistantResponseCountAsync(CancellationToken cancellationToken = default);
    Task<int> GetGeneratedImageCountAsync(CancellationToken cancellationToken = default);
    Task<bool> SendPromptAsync(string prompt, CancellationToken cancellationToken = default);
    Task<bool> WaitForResponseAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
    Task<string> ReadLatestTextResponseAsync(CancellationToken cancellationToken = default);
    Task<bool> WaitForGeneratedImageAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
    Task<bool> WaitForScopedGeneratedImageAsync(int baselineResponseCount, int baselineImageCount, TimeSpan timeout, CancellationToken cancellationToken = default);
    Task<string?> DownloadLatestGeneratedImageAsync(string destinationTempPath, TimeSpan timeout, CancellationToken cancellationToken = default);
    Task<string?> DownloadScopedGeneratedImageAsync(string generationOperationId, string destinationTempPath, int baselineResponseCount, int baselineImageCount, TimeSpan timeout, CancellationToken cancellationToken = default);
    Task<bool> DetectAuthenticationRequiredAsync(CancellationToken cancellationToken = default);
    Task<bool> DetectUsageLimitAsync(CancellationToken cancellationToken = default);
    Task<bool> DetectBlockingStateAsync(CancellationToken cancellationToken = default);
    Task<GeminiCompatibilityReport> CheckCompatibilityAsync(CancellationToken cancellationToken = default);
    Task<(bool Success, string Response)> PerformHandshakeAsync(CancellationToken cancellationToken = default);
    Task<IDisposable> AcquireBrowserLockAsync(CancellationToken cancellationToken = default);
    Task<string> GetBrowserStateSnapshotJsonAsync(CancellationToken cancellationToken = default);
}
