using System.Text;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

public enum CalibrationExpectedDecision
{
    GOOD,
    BAD_COLOR,
    BAD_GEOMETRY,
    BAD_COMPONENT,
    UNCERTAIN
}

public record CalibrationPair
{
    public string OriginalPath { get; init; } = string.Empty;
    public string CandidatePath { get; init; } = string.Empty;
    public CalibrationExpectedDecision ExpectedDecision { get; init; }
    public FurnitureAnalysis? Analysis { get; init; }
    public string Description { get; init; } = string.Empty;
}

public record CalibrationItemResult
{
    public CalibrationPair Pair { get; init; } = new();
    public LocalValidationReport LocalReport { get; init; } = new();
    public ValidationDecision LocalDecision { get; init; }
    public List<ValidationEvidence> Evidences { get; init; } = new();
    public bool MatchesExpected { get; init; }
}

public record LocalValidatorCalibrationReport
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public int TotalPairs { get; init; }
    public int MatchingCount { get; init; }
    public List<CalibrationItemResult> Items { get; init; } = new();

    public string GenerateMarkdownSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Local Validator Calibration Report");
        sb.AppendLine($"**Date**: {Timestamp:u}  ");
        sb.AppendLine($"**Total Pairs Evaluated**: {TotalPairs}  ");
        sb.AppendLine($"**Agreed Decisions**: {MatchingCount}/{TotalPairs} ({((double)MatchingCount / Math.Max(1, TotalPairs)):P1})  ");
        sb.AppendLine();
        sb.AppendLine("| Pair | Expected | Local Decision | Model | SSIM | Silhouette | Edge F1 | Coarse F1 | Norm Color | Largest Region | Changed Area | Status |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |");

        foreach (var item in Items)
        {
            var r = item.LocalReport;
            var status = item.MatchesExpected ? "MATCH" : "MISMATCH";
            sb.AppendLine($"| {item.Pair.Description} | {item.Pair.ExpectedDecision} | {item.LocalDecision} | {r.RegistrationModel} ({r.RegistrationConfidence:P0}) | {r.StructuralSimilarity:F3} | {r.SilhouetteSimilarity:F3} | {r.EdgeF1:F3} | {r.CoarseEdgeF1:F3} | {r.NormalizedColorDistributionDifference:F4} | {r.LargestChangedRegionPercentage:P1} | {r.ChangedAreaPercentage:P1} | {status} |");
        }

        return sb.ToString();
    }
}

public class LocalValidatorCalibrationService
{
    private readonly ILocalImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;

    public LocalValidatorCalibrationService(
        ILocalImageValidator validator,
        ValidationDecisionEngine decisionEngine)
    {
        _validator = validator;
        _decisionEngine = decisionEngine;
    }

    public async Task<LocalValidatorCalibrationReport> EvaluateAsync(
        IEnumerable<CalibrationPair> pairs,
        string? diagnosticsDir = null,
        CancellationToken cancellationToken = default)
    {
        var items = new List<CalibrationItemResult>();
        int matchCount = 0;

        foreach (var pair in pairs)
        {
            var analysis = pair.Analysis ?? new FurnitureAnalysis();
            var baseName = Path.GetFileNameWithoutExtension(pair.CandidatePath);

            var localReport = await _validator.ValidateAsync(
                pair.OriginalPath,
                pair.CandidatePath,
                analysis,
                diagnosticsDir ?? string.Empty,
                baseName,
                cancellationToken);

            var localDecision = _decisionEngine.EvaluateLocalReport(localReport, out var evidences);

            var matches = pair.ExpectedDecision switch
            {
                CalibrationExpectedDecision.GOOD => localDecision == ValidationDecision.Accepted,
                CalibrationExpectedDecision.BAD_COLOR => localDecision == ValidationDecision.Rejected &&
                    evidences.Any(e => e.Category == ValidationEvidenceCategory.Color && !e.Passed),
                CalibrationExpectedDecision.BAD_GEOMETRY => localDecision == ValidationDecision.Rejected &&
                    evidences.Any(e => (e.Category == ValidationEvidenceCategory.Geometry || e.Category == ValidationEvidenceCategory.Structural || e.Category == ValidationEvidenceCategory.Silhouette) && !e.Passed),
                CalibrationExpectedDecision.BAD_COMPONENT => localDecision == ValidationDecision.Rejected &&
                    evidences.Any(e => (e.Category == ValidationEvidenceCategory.ProtectedRegion || e.Category == ValidationEvidenceCategory.Component) && !e.Passed),
                CalibrationExpectedDecision.UNCERTAIN => localDecision == ValidationDecision.NeedsReview,
                _ => false
            };

            if (matches) matchCount++;

            items.Add(new CalibrationItemResult
            {
                Pair = pair,
                LocalReport = localReport,
                LocalDecision = localDecision,
                Evidences = evidences,
                MatchesExpected = matches
            });
        }

        return new LocalValidatorCalibrationReport
        {
            TotalPairs = items.Count,
            MatchingCount = matchCount,
            Items = items
        };
    }
}
