using OpenIMG.Core.Models;

namespace OpenIMG.Application.Abstractions.AI;

/// <summary>AI session and source-image analysis capabilities.</summary>
public interface IImageAnalysisProvider
{
    Task<GeminiCompatibilityReport> CheckCompatibilityAsync(CancellationToken cancellationToken = default);
    Task<(bool Success, string Response)> PerformHandshakeAsync(CancellationToken cancellationToken = default);
    Task<FurnitureAnalysis> AnalyzeFurnitureImageAsync(string imagePath, string prompt, CancellationToken cancellationToken = default);
}
