using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Prompts;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

public sealed class Phase4F1PreflightResult
{
    public bool ReadyForTargetedLiveRerun { get; set; }
    public Dictionary<string, bool> ItemGateStatus { get; set; } = new();
    public Dictionary<string, string> AuditNotes { get; set; } = new();
    public Dictionary<string, LocalContractAuthorityReport> AuthoritySummaries { get; set; } = new();
}

public sealed class Phase4F1PreflightService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly ILocalAnalysisEngine _localAnalysis;
    private readonly ILocalToFurnitureAnalysisAdapter _adapter;
    private readonly ILocalPromptCompactor _compactor;
    private readonly OpenImgOptions _options;
    private readonly ILogger<Phase4F1PreflightService> _logger;

    public Phase4F1PreflightService(
        ILocalAnalysisEngine localAnalysis,
        ILocalToFurnitureAnalysisAdapter adapter,
        ILocalPromptCompactor compactor,
        OpenImgOptions options,
        ILogger<Phase4F1PreflightService> logger)
    {
        _localAnalysis = localAnalysis;
        _adapter = adapter;
        _compactor = compactor;
        _options = options;
        _logger = logger;
    }

    public async Task<Phase4F1PreflightResult> ExecutePreflightAsync(
        string repoRoot,
        IReadOnlyCollection<string>? calibrationIds = null,
        CancellationToken cancellationToken = default,
        string? artifactOutputDirectory = null)
    {
        var preflightDir = artifactOutputDirectory ?? Path.Combine(repoRoot, "calibration", "phase4f1", "preflight");
        Directory.CreateDirectory(preflightDir);

        var manifestPath = Path.Combine(repoRoot, "calibration", "phase3", "calibration_manifest.json");
        var manifest = await Phase3CalibrationService.LoadManifestAsync(manifestPath, cancellationToken);

        var requestedIds = calibrationIds?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targetItems = requestedIds == null
            ? manifest
            : manifest.Where(m => requestedIds.Contains(m.CalibrationId)).ToList();

        if (targetItems.Count == 0)
            throw new InvalidOperationException("The preflight input did not contain any manifest items to audit.");

        var result = new Phase4F1PreflightResult();
        var allPassed = true;

        _options.RestorationProfile = "HighQualityConservative";
        _options.StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict;
        _options.PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong;
        _options.SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly;
        _options.ComparativeValidationMode = ComparativeValidationMode.Conditional;

        foreach (var item in targetItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogInformation("[Phase 4F.1 Preflight] Analyzing {CalibrationId} ({File})...", item.CalibrationId, item.SourceFileName);

            // 1. Run local deterministic analysis
            var contract = await _localAnalysis.AnalyzeAsync(item.SourcePath, cancellationToken);

            // 2. Adapt to FurnitureAnalysis
            var analysis = _adapter.Adapt(contract);

            // 3. Compact local prompt assemblies preserving Authority
            var compacted = _compactor.Compact(contract, analysis);

            // 4. Compile restoration prompt
            var prompt = PromptCompiler.BuildRestorationPrompt(
                analysis,
                attemptNumber: 1,
                failureFeedback: null,
                version: _options.RestorationPromptVersion,
                options: _options,
                analysisSource: AnalysisSource.Local,
                assemblies: compacted.Assemblies,
                individualCriticalRegionIds: compacted.IndividualCriticalRegionIds);

            // 5. Persist contract and compiled prompt
            var contractPath = Path.Combine(preflightDir, $"{item.CalibrationId}_contract.json");
            await File.WriteAllTextAsync(contractPath, JsonSerializer.Serialize(contract, JsonOptions), cancellationToken);

            var promptPath = Path.Combine(preflightDir, $"{item.CalibrationId}_restoration_prompt.txt");
            await File.WriteAllTextAsync(promptPath, prompt, cancellationToken);

            // 6. Build and persist auditable contract authority report (Part 13)
            var authorityReport = new LocalContractAuthorityReport
            {
                CalibrationId = item.CalibrationId,
                SourceFileName = item.SourceFileName,
                HasLowCoverageEnvelope = contract.Conflicts.Any(c => c.ConflictType == "LowCoverageFurnitureEnvelope") || contract.FurnitureEnvelopeAuthority != ConstraintAuthority.Strict,
                HasColorConflict = contract.Conflicts.Any(c => c.ConflictType == "SemanticColorConflict"),
                HasClutterCandidate = contract.AuthorityRecords.Any(a => a.Authority is ConstraintAuthority.StrictCleanupAllowed or ConstraintAuthority.AdvisoryCleanupAllowed),
                Conflicts = contract.Conflicts,
                Constraints = contract.AuthorityRecords,
                StrictConstraints = contract.AuthorityRecords.Where(r => r.Authority == ConstraintAuthority.Strict).Select(r => r.PromptStatement).ToList(),
                AdvisoryObservations = contract.AuthorityRecords.Where(r => r.Authority is ConstraintAuthority.Advisory or ConstraintAuthority.AdvisoryCleanupAllowed).Select(r => r.PromptStatement).ToList(),
                UncertainConstraints = contract.AuthorityRecords.Where(r => r.Authority == ConstraintAuthority.Uncertain).Select(r => r.PromptStatement).ToList()
            };

            var authorityPath = Path.Combine(preflightDir, $"{item.CalibrationId}_contract_authority.json");
            await File.WriteAllTextAsync(authorityPath, JsonSerializer.Serialize(authorityReport, JsonOptions), cancellationToken);

            result.AuthoritySummaries[item.CalibrationId] = authorityReport;

            // 7. Evaluate Part 15 Pre-Live Gate criteria per item
            var (passed, note) = EvaluateItemPreflightGate(contract, analysis, compacted, prompt);
            result.ItemGateStatus[item.CalibrationId] = passed;
            result.AuditNotes[item.CalibrationId] = note;

            if (!passed)
            {
                allPassed = false;
                _logger.LogWarning("[Phase 4F.1 Preflight] {CalibrationId} failed pre-live gate: {Note}", item.CalibrationId, note);
            }
            else
            {
                _logger.LogInformation("[Phase 4F.1 Preflight] {CalibrationId} passed pre-live gate: {Note}", item.CalibrationId, note);
            }
        }

        result.ReadyForTargetedLiveRerun = allPassed;

        var statusJsonPath = Path.Combine(preflightDir, "pre_live_gate_status.json");
        await File.WriteAllTextAsync(statusJsonPath, JsonSerializer.Serialize(new
        {
            ReadyForTargetedLiveRerun = result.ReadyForTargetedLiveRerun,
            EvaluatedAt = DateTimeOffset.UtcNow,
            ItemGateStatus = result.ItemGateStatus,
            AuditNotes = result.AuditNotes
        }, JsonOptions), cancellationToken);

        return result;
    }

    private static (bool Passed, string Note) EvaluateItemPreflightGate(
        LocalFurnitureContract contract,
        FurnitureAnalysis analysis,
        PromptCompactionReport compacted,
        string prompt)
    {
        var failures = new List<string>();
        var observations = new List<string>();

        if (!prompt.Contains("The source photograph is the highest-authority visual reference", StringComparison.Ordinal))
            failures.Add("prompt is missing the source-photograph supremacy clause");

        if (!prompt.Contains("Do NOT add furniture components, new frames, metal structures, braces, supports, or inferred architecture.", StringComparison.Ordinal))
            failures.Add("prompt is missing the no-added-structure prohibition");

        if (!prompt.Contains("TASK: STRONG PHOTOGRAPHIC RESTORATION", StringComparison.Ordinal))
            failures.Add("prompt is missing the strong photographic-restoration objective");

        var colorConflicts = contract.Conflicts
            .Where(c => c.ConflictType is "SemanticColorConflict" or "UncertainSceneColorLocalization")
            .ToList();
        if (colorConflicts.Count > 0)
        {
            var affectedColorIds = colorConflicts.SelectMany(c => c.AffectedConstraintIds).ToHashSet(StringComparer.Ordinal);
            if (analysis.SceneColorReferences.Any(c => affectedColorIds.Contains(c.RegionId) && (c.Authority == ConstraintAuthority.Strict || !c.ColorConflictDetected)))
                failures.Add("conflicting scene-color evidence remained strict after authority resolution");
            if (!prompt.Contains("Preserve the observed source color; do not recolor it.", StringComparison.Ordinal))
                failures.Add("color conflict did not compile to source-color preservation wording");
            observations.Add($"{colorConflicts.Count} color-authority conflict(s) downgraded");
        }

        if (contract.FurnitureEnvelopeAuthority == ConstraintAuthority.Uncertain)
        {
            if (compacted.Assemblies.Any(a => a.AssemblyType != "hardware_candidate_group" && a.Authority == ConstraintAuthority.Strict))
                failures.Add("unverified furniture envelope still produced strict structural assemblies");
            if (prompt.Contains("- Furniture Type:", StringComparison.Ordinal))
                failures.Add("unverified furniture envelope still emitted a semantic furniture type");
            if (!prompt.Contains("Furniture Envelope Localization", StringComparison.Ordinal))
                failures.Add("unverified furniture envelope did not compile to explicit uncertainty wording");
            observations.Add("furniture extent downgraded to source-photo authority");
        }

        var hasExplicitCleanup = contract.AuthorityRecords.Any(a => a.Authority is ConstraintAuthority.StrictCleanupAllowed or ConstraintAuthority.AdvisoryCleanupAllowed);
        var expectedCleanupSection = hasExplicitCleanup
            ? "SAFE TEMPORARY SCENE CLUTTER CLEANUP DIRECTIVE:"
            : "CONSERVATIVE VISUAL SCENE CLEANUP CHECK:";
        if (!prompt.Contains(expectedCleanupSection, StringComparison.Ordinal))
            failures.Add("safe scene-cleanup policy was not compiled");
        else
            observations.Add(hasExplicitCleanup ? "explicit cleanup candidates retained" : "cleanup remains visually eligible only when clearly detached");

        if (failures.Count > 0)
            return (false, string.Join("; ", failures));

        var note = observations.Count == 0
            ? "Source-authority, structural, color, and cleanup safeguards compiled successfully."
            : string.Join("; ", observations) + ".";
        return (true, note);
    }
}
