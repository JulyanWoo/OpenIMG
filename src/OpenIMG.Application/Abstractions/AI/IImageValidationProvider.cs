using OpenIMG.Core.Models;

namespace OpenIMG.Application.Abstractions.AI;

/// <summary>Remote comparative-validation capability.</summary>
public interface IImageValidationProvider
{
    Task<GeminiValidationReport> ValidateRestorationAsync(string originalImagePath, string restoredImagePath, string validationPrompt, CancellationToken cancellationToken = default);
}
