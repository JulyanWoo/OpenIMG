using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

public sealed class HistoricalValidationItemRecord
{
    public string CalibrationId { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string CandidatePath { get; set; } = string.Empty;
    public ValidationDecision Decision { get; set; }
    public List<string> PrimaryReasons { get; set; } = new();
    public List<string> SupportingWarnings { get; set; } = new();
    public bool HasUnsupportedPhysicalAddition { get; set; }
    public bool HasProtectedNegativeSpaceViolation { get; set; }
    public CleanupCompletionStatus CleanupStatus { get; set; }
    public List<UnsupportedPhysicalAdditionResult> UnsupportedAdditions { get; set; } = new();
    public List<ProtectedNegativeSpaceViolationResult> NegativeSpaceViolations { get; set; } = new();
    public List<CleanupTargetRecord> CleanupTargets { get; set; } = new();
    public bool PassedGate { get; set; }
    public string GateNote { get; set; } = string.Empty;
}

public sealed class Phase4F3PreflightResult
{
    public bool ReadyForMicroPilot { get; set; }
    public string Timestamp { get; set; } = DateTime.UtcNow.ToString("O");
    public bool Cal01Blocked { get; set; }
    public bool Cal06Blocked { get; set; }
    public bool Cal05Separated { get; set; }
    public bool Cal07Valid { get; set; }
    public bool Cal08Valid { get; set; }
    public Dictionary<string, HistoricalValidationItemRecord> Items { get; set; } = new();
}

public sealed class Phase4F3PreflightService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly ILocalImageValidator _imageValidator;
    private readonly ILocalToFurnitureAnalysisAdapter _adapter;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly OpenImgOptions _options;
    private readonly ILogger<Phase4F3PreflightService> _logger;

    public Phase4F3PreflightService(
        ILocalImageValidator imageValidator,
        ILocalToFurnitureAnalysisAdapter adapter,
        ValidationDecisionEngine decisionEngine,
        OpenImgOptions options,
        ILogger<Phase4F3PreflightService> logger)
    {
        _imageValidator = imageValidator;
        _adapter = adapter;
        _decisionEngine = decisionEngine;
        _options = options;
        _logger = logger;
    }

    public async Task<Phase4F3PreflightResult> ExecutePreflightAsync(
        string repoRoot,
        CancellationToken cancellationToken = default,
        string? artifactOutputDirectory = null)
    {
        var preflightDir = artifactOutputDirectory ?? Path.Combine(repoRoot, "calibration", "phase4f3", "preflight");
        Directory.CreateDirectory(preflightDir);

        _options.RestorationProfile = "HighQualityConservative";
        _options.StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict;
        _options.PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong;
        _options.SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly;
        _options.ComparativeValidationMode = ComparativeValidationMode.Conditional;

        var historicalTargets = new[] { "CAL01", "CAL05", "CAL06", "CAL07", "CAL08" };
        var result = new Phase4F3PreflightResult();

        foreach (var calId in historicalTargets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var pilotDir = Path.Combine(repoRoot, "calibration", "phase4f2-general-authority-pilot", calId);
            var srcRefPath = Path.Combine(pilotDir, "source_reference.json");
            var localAnalysisPath = Path.Combine(pilotDir, "local_analysis.json");
            var candidatePath = Path.Combine(pilotDir, "generated_candidate.png");

            if (!File.Exists(candidatePath))
            {
                throw new FileNotFoundException($"Historical candidate missing: {candidatePath}");
            }

            var srcRefJson = await File.ReadAllTextAsync(srcRefPath, cancellationToken);
            using var srcRefDoc = JsonDocument.Parse(srcRefJson);
            var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;

            if (!File.Exists(sourcePath))
            {
                throw new FileNotFoundException($"Original source image missing: {sourcePath}");
            }

            var localAnalysisJson = await File.ReadAllTextAsync(localAnalysisPath, cancellationToken);
            var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson, JsonOptions)
                ?? throw new InvalidOperationException($"Failed to deserialize contract for {calId}");

            var analysis = _adapter.Adapt(contract);

            var diagDir = Path.Combine(preflightDir, "diagnostics", calId);
            Directory.CreateDirectory(diagDir);

            _logger.LogInformation("[Phase 4F.3 Preflight] Running local validation on historical {CalibrationId}...", calId);
            var report = await _imageValidator.ValidateAsync(
                sourcePath,
                candidatePath,
                analysis,
                diagDir,
                calId,
                cancellationToken);

            Console.WriteLine($"[PREFLIGHT {calId}] report.UnsupportedAdditions={report.UnsupportedAdditions.Count}, HasUnsupportedPhysicalAddition={report.HasUnsupportedPhysicalAddition}");

            var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences, out var explanation);

            var itemRecord = new HistoricalValidationItemRecord
            {
                CalibrationId = calId,
                SourcePath = sourcePath,
                CandidatePath = candidatePath,
                Decision = decision,
                PrimaryReasons = explanation.PrimaryDecisionReasons,
                SupportingWarnings = explanation.SupportingWarnings,
                HasUnsupportedPhysicalAddition = report.HasUnsupportedPhysicalAddition,
                HasProtectedNegativeSpaceViolation = report.HasProtectedNegativeSpaceViolation,
                CleanupStatus = report.CleanupCompletionStatus,
                UnsupportedAdditions = report.UnsupportedAdditions,
                NegativeSpaceViolations = report.NegativeSpaceViolations,
                CleanupTargets = report.CleanupTargets
            };

            // Part 18 & 19 Specific Criteria Evaluation
            EvaluateGateCriteria(calId, itemRecord);

            var itemJsonPath = Path.Combine(preflightDir, $"historical_{calId}.json");
            await File.WriteAllTextAsync(itemJsonPath, JsonSerializer.Serialize(itemRecord, JsonOptions), cancellationToken);

            result.Items[calId] = itemRecord;
        }

        result.Cal01Blocked = result.Items["CAL01"].PassedGate;
        result.Cal05Separated = result.Items["CAL05"].PassedGate;
        result.Cal06Blocked = result.Items["CAL06"].PassedGate;
        result.Cal07Valid = result.Items["CAL07"].PassedGate;
        result.Cal08Valid = result.Items["CAL08"].PassedGate;

        result.ReadyForMicroPilot = result.Cal01Blocked &&
                                   result.Cal05Separated &&
                                   result.Cal06Blocked &&
                                   result.Cal07Valid &&
                                   result.Cal08Valid;

        var gateStatusPath = Path.Combine(preflightDir, "pre_live_gate_status.json");
        await File.WriteAllTextAsync(gateStatusPath, JsonSerializer.Serialize(result, JsonOptions), cancellationToken);

        _logger.LogInformation("[Phase 4F.3 Preflight] Preflight completed. ReadyForMicroPilot = {Ready}", result.ReadyForMicroPilot);
        return result;
    }

    private static void EvaluateGateCriteria(string calId, HistoricalValidationItemRecord item)
    {
        switch (calId)
        {
            case "CAL01":
                // Expectation: Unsupported physical addition detected. Rejected.
                bool cal01Addition = item.HasUnsupportedPhysicalAddition || item.UnsupportedAdditions.Any(a => a.IsViolation);
                bool cal01Rejected = item.Decision == ValidationDecision.Rejected;
                item.PassedGate = cal01Addition && cal01Rejected;
                item.GateNote = item.PassedGate
                    ? "PASS: CAL01 bad candidate correctly identified unsupported physical addition (second hydraulic strut) and rejected."
                    : $"FAIL: CAL01 expected Rejected with UnsupportedPhysicalAddition, but got Decision={item.Decision}, HasAddition={cal01Addition}.";
                break;

            case "CAL06":
                // Expectation: Unsupported addition / protected negative-space violation detected. Rejected.
                bool cal06Violation = item.HasProtectedNegativeSpaceViolation || item.HasUnsupportedPhysicalAddition ||
                                      item.NegativeSpaceViolations.Any(v => v.IsViolation) || item.UnsupportedAdditions.Any(a => a.IsViolation);
                bool cal06Rejected = item.Decision == ValidationDecision.Rejected;
                item.PassedGate = cal06Violation && cal06Rejected;
                item.GateNote = item.PassedGate
                    ? "PASS: CAL06 bad candidate correctly detected counterfeit countertop/sink as protected negative-space violation / unsupported addition and rejected."
                    : $"FAIL: CAL06 expected Rejected with violation, but got Decision={item.Decision}, HasViolation={cal06Violation}.";
                break;

            case "CAL05":
                // Expectation: No false structural failure merely because clutter remains. CleanupIncomplete detected if applicable.
                bool cal05NoFalseStructuralAddition = !item.HasUnsupportedPhysicalAddition &&
                                                      !item.HasProtectedNegativeSpaceViolation &&
                                                      !item.UnsupportedAdditions.Any(a => a.IsViolation);
                item.PassedGate = cal05NoFalseStructuralAddition;
                item.GateNote = item.PassedGate
                    ? $"PASS: CAL05 scene cleanup failure separated from structural fidelity; no false physical addition. Decision={item.Decision}, CleanupStatus={item.CleanupStatus}."
                    : $"FAIL: CAL05 falsely emitted structural addition. Additions: {item.UnsupportedAdditions.Count}";
                break;

            case "CAL07":
                // Expectation: No false structural rejection due to successful clutter cleanup.
                bool cal07NoFalseStructuralAddition = !item.HasUnsupportedPhysicalAddition &&
                                                      !item.HasProtectedNegativeSpaceViolation &&
                                                      !item.UnsupportedAdditions.Any(a => a.IsViolation);
                item.PassedGate = cal07NoFalseStructuralAddition;
                item.GateNote = item.PassedGate
                    ? $"PASS: CAL07 successful clutter removal did not introduce false structural addition/negative-space violation. Decision={item.Decision}."
                    : $"FAIL: CAL07 falsely emitted structural addition. Additions: {item.UnsupportedAdditions.Count}";
                break;

            case "CAL08":
                // Expectation: No false structural rejection due to correct wall preservation.
                bool cal08NoFalseStructuralAddition = !item.HasProtectedNegativeSpaceViolation &&
                                                      !item.UnsupportedAdditions.Any(a => a.IsViolation && a.Severity == ValidationSeverity.Critical);
                item.PassedGate = cal08NoFalseStructuralAddition;
                item.GateNote = item.PassedGate
                    ? $"PASS: CAL08 wall preservation maintained without false structural negative-space/addition violation. Decision={item.Decision}."
                    : $"FAIL: CAL08 falsely emitted structural addition. Additions: {item.UnsupportedAdditions.Count}";
                break;

        }
    }
}
