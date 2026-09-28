namespace OpenIMG.Application.Abstractions.AI;

public record GeminiCompatibilityReport
{
    public bool PageLoaded { get; init; }
    public bool Authenticated { get; init; }
    public bool ComposerFound { get; init; }
    public bool AttachmentControlFound { get; init; }
    public bool SendControlFound { get; init; }
    public bool NewChatAvailable { get; init; }
    public bool ResponseContainerDetected { get; init; }
    public bool GeneratedImageDetectionAvailable { get; init; }
    public bool DownloadMechanismDetected { get; init; }
    public bool UsageLimitDetected { get; init; }
    public bool BlockingStateDetected { get; init; }

    public bool IsFullyCompatible =>
        PageLoaded &&
        Authenticated &&
        ComposerFound &&
        AttachmentControlFound &&
        SendControlFound &&
        NewChatAvailable &&
        !UsageLimitDetected &&
        !BlockingStateDetected;

    public string? DiagnosticDetails { get; init; }
}
