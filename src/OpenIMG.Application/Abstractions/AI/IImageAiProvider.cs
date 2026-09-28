using System.Threading;
using System.Threading.Tasks;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Abstractions.AI;

public interface IImageAiProvider
{
    Task<GeminiCompatibilityReport> CheckCompatibilityAsync(CancellationToken cancellationToken = default);
    Task<(bool Success, string Response)> PerformHandshakeAsync(CancellationToken cancellationToken = default);
    Task<FurnitureAnalysis> AnalyzeFurnitureImageAsync(string imagePath, string prompt, CancellationToken cancellationToken = default);
    Task<string> GenerateRestorationAsync(string imagePath, string restorationPrompt, string tempDownloadDirectory, CancellationToken cancellationToken = default);
    Task<string> GenerateRestorationScopedAsync(string imagePath, string restorationPrompt, string tempDownloadDirectory, GenerationOwnershipContext context, CancellationToken cancellationToken = default);
    Task<string> GenerateRestorationMultiViewScopedAsync(IReadOnlyList<string> imagePaths, string restorationPrompt, string tempDownloadDirectory, GenerationOwnershipContext context, CancellationToken cancellationToken = default);
    Task<GeminiValidationReport> ValidateRestorationAsync(string originalImagePath, string restoredImagePath, string validationPrompt, CancellationToken cancellationToken = default);
}
