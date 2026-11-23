using System.Text.Json;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

public static class Phase4BCalibrationService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static async Task PreservePhase4BArtifactsAsync(
        string calibrationRoot,
        string calibrationId,
        FallbackEvaluationReport fallbackReport,
        RiskEvaluationReport riskReport,
        CancellationToken cancellationToken = default)
    {
        var targetDir = Path.Combine(calibrationRoot, "phase4b", calibrationId);
        Directory.CreateDirectory(targetDir);

        var fallbackJson = JsonSerializer.Serialize(fallbackReport, JsonOptions);
        await File.WriteAllTextAsync(Path.Combine(targetDir, "fallback_evaluation.json"), fallbackJson, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(targetDir, $"{calibrationId}__fallback_evaluation.json"), fallbackJson, cancellationToken);

        var riskJson = JsonSerializer.Serialize(riskReport, JsonOptions);
        await File.WriteAllTextAsync(Path.Combine(targetDir, "risk_evaluation.json"), riskJson, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(targetDir, $"{calibrationId}__risk_evaluation.json"), riskJson, cancellationToken);
    }
}
