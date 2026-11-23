namespace OpenIMG.Application.Abstractions.AI;

/// <summary>
/// Legacy aggregate contract retained for orchestration and older calibration
/// callers. New services should depend on the smallest capability interface.
/// </summary>
public interface IImageAiProvider : IImageAnalysisProvider, IImageGenerationProvider, IImageValidationProvider;
