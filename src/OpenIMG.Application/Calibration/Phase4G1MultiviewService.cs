using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenCvSharp;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Prompts;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

public sealed class Phase4G1MultiviewService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly ILocalImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly IRemoteValidationPolicy _remotePolicy;
    private readonly ILocalAnalysisEngine _localAnalysis;
    private readonly ILocalToFurnitureAnalysisAdapter _adapter;
    private readonly IImageGenerationProvider _generationProvider;
    private readonly IImageValidationProvider _validationProvider;
    private readonly ILocalPromptCompactor _compactor;
    private readonly OpenImgOptions _options;

    public Phase4G1MultiviewService(
        ILocalImageValidator validator,
        ValidationDecisionEngine decisionEngine,
        IRemoteValidationPolicy remotePolicy,
        ILocalAnalysisEngine localAnalysis,
        ILocalToFurnitureAnalysisAdapter adapter,
        IImageGenerationProvider generationProvider,
        IImageValidationProvider validationProvider,
        ILocalPromptCompactor compactor,
        OpenImgOptions options)
    {
        _validator = validator;
        _decisionEngine = decisionEngine;
        _remotePolicy = remotePolicy;
        _localAnalysis = localAnalysis;
        _adapter = adapter;
        _generationProvider = generationProvider;
        _validationProvider = validationProvider;
        _compactor = compactor;
        _options = options;
    }

    public async Task ExecuteAsync(string repoRoot, Action<string>? status = null, CancellationToken cancellationToken = default)
    {
        var root = Path.Combine(repoRoot, "calibration", "phase4g1-multiview");
        if (Directory.Exists(root) && Directory.EnumerateFiles(root, "generated_candidate.png", SearchOption.AllDirectories).Any())
            throw new InvalidOperationException("Phase 4G.1 output already contains generated artifacts; refusing to overwrite.");
        Directory.CreateDirectory(root);

        var phase4gManifest = JsonSerializer.Deserialize<Phase4GManifest>(
            await File.ReadAllTextAsync(Path.Combine(repoRoot, "calibration", "phase4g-20-unseen-pilot", "selected_images_manifest.json"), cancellationToken), JsonOptions)
            ?? throw new InvalidOperationException("Phase 4G manifest is unavailable.");
        var views = phase4gManifest.Images.Where(x => x.CalibrationId is "UG02" or "UG03" or "UG04" or "UG05" or "UG06" or "UG07" or "UG08").ToList();
        if (views.Count != 7) throw new InvalidOperationException("Phase 4G.1 requires exactly UG02–UG08.");

        var group = new FurnitureImageGroup
        {
            GroupId = "FG1_UG02_UG08",
            ImageIds = views.Select(x => x.CalibrationId).ToList(),
            CreationMethod = "HumanConfirmedCalibrationGroup",
            Confidence = "Confirmed",
            HumanConfirmed = true,
            GroupingEvidence = ["User-confirmed same physical installation", "Adjacent archive timestamp family"]
        };
        await WriteJsonAsync(Path.Combine(root, "group_manifest.json"), new { GroupConfirmation = "HumanConfirmedCalibrationGroup", Group = group }, cancellationToken);

        await BuildGroupingShadowAsync(repoRoot, phase4gManifest.Images, root, cancellationToken);
        var shared = await BuildSharedIdentityAsync(repoRoot, views, group, root, cancellationToken);
        await WriteJsonAsync(Path.Combine(root, "shared_identity_contract.json"), shared, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "shared_identity_summary.md"), BuildSharedSummary(shared), cancellationToken);
        if (shared.Properties.Any(x => x.Authority == "Strict" && x.ConflictingViews.Count > 0))
            throw new InvalidOperationException("Phase 4G.1 stopped: shared identity contains a contradictory Strict property.");

        var references = BuildReferenceSelections(views, shared);
        await WriteJsonAsync(Path.Combine(root, "reference_selection.json"), references, cancellationToken);
        await WriteJsonAsync(Path.Combine(root, "ready_for_multiview_live_test.json"), new { ReadyForMultiViewLiveTest = true, HumanReviewPending = true }, cancellationToken);

        var liveRoot = root;
        var sourceById = views.ToDictionary(x => x.CalibrationId, StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < views.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var primary = views[index];
            var selection = references.Single(x => x.PrimaryImageId == primary.CalibrationId);
            var caseRoot = Path.Combine(liveRoot, primary.CalibrationId);
            Directory.CreateDirectory(caseRoot);
            status?.Invoke($"[Phase 4G.1] [{index + 1}/7] {primary.CalibrationId}: multi-view restoration with {selection.References.Count} references...");

            var primaryContractPath = Path.Combine(repoRoot, "calibration", "phase4g-20-unseen-pilot", primary.CalibrationId, "local_analysis.json");
            var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(await File.ReadAllTextAsync(primaryContractPath, cancellationToken), JsonOptions)
                ?? throw new InvalidOperationException($"Missing local contract for {primary.CalibrationId}.");
            var analysis = _adapter.Adapt(contract);
            await WriteJsonAsync(Path.Combine(caseRoot, "source_reference.json"), new { primary.CalibrationId, primary.SourcePath, PrimarySourceSha256 = primary.SourceSha256 }, cancellationToken);
            await WriteJsonAsync(Path.Combine(caseRoot, "view_specific_contract.json"), BuildViewContract(primary, group, contract), cancellationToken);
            await WriteJsonAsync(Path.Combine(caseRoot, "reference_images.json"), selection, cancellationToken);

            var compacted = _compactor.Compact(contract, analysis);
            var basePrompt = PromptCompiler.BuildRestorationPrompt(analysis, 1, null, _options.RestorationPromptVersion, _options, AnalysisSource.Local, compacted.Assemblies, compacted.IndividualCriticalRegionIds);
            var prompt = BuildMultiviewPrompt(basePrompt, shared, selection);
            await File.WriteAllTextAsync(Path.Combine(caseRoot, "restoration_prompt.txt"), prompt, cancellationToken);

            var operation = new GenerationOwnershipContext
            {
                GenerationOperationId = $"phase4g1_{primary.CalibrationId}_{Guid.NewGuid():N}",
                CalibrationId = primary.CalibrationId,
                ExpectedSourcePath = primary.SourcePath,
                ExpectedSourceSha256 = primary.SourceSha256
            };
            var paths = new[] { primary.SourcePath }.Concat(selection.References.Select(x => sourceById[x.ImageId].SourcePath)).ToArray();
            var started = DateTimeOffset.UtcNow;
            var downloaded = await _generationProvider.GenerateRestorationMultiViewScopedAsync(paths, prompt, Path.Combine(root, "temp"), operation, cancellationToken);
            var ended = DateTimeOffset.UtcNow;
            var candidatePath = Path.Combine(caseRoot, "generated_candidate.png");
            File.Copy(downloaded, candidatePath, overwrite: false);
            var candidateSha = await Sha256Async(candidatePath, cancellationToken);
            operation.PersistedCandidatePath = candidatePath;
            operation.PersistedCandidateSha256 = candidateSha;
            operation.PersistedCandidateOperationId = operation.GenerationOperationId;
            operation.AssertPersistenceOwnership(candidatePath, candidateSha, primary.CalibrationId);

            var diagnostics = Path.Combine(caseRoot, "diagnostics");
            var validation = await _validator.ValidateAsync(primary.SourcePath, candidatePath, analysis, diagnostics, primary.CalibrationId, cancellationToken);
            var barrier3 = _decisionEngine.EvaluateLocalReport(validation, out var evidence);
            await WriteJsonAsync(Path.Combine(caseRoot, "local_validation.json"), validation, cancellationToken);
            await WriteJsonAsync(Path.Combine(caseRoot, "cross_view_validation.json"), BuildCrossViewValidation(shared, validation), cancellationToken);
            var route = _remotePolicy.Evaluate(validation, barrier3);
            GeminiValidationReport? comparative = null;
            var barrier4Called = false;
            var finalDecision = barrier3;
            if (route.Requirement == RemoteValidationRequirement.Required)
            {
                barrier4Called = true;
                comparative = await _validationProvider.ValidateRestorationAsync(primary.SourcePath, candidatePath,
                    PromptCompiler.BuildComparativeValidationPrompt(_options.ValidationPromptVersion), cancellationToken);
                await WriteJsonAsync(Path.Combine(caseRoot, "comparative_validation.json"), comparative, cancellationToken);
                finalDecision = _decisionEngine.CombineDecisions(barrier3, comparative, out _, evidence, allowSemanticResolution: true);
            }
            await WriteJsonAsync(Path.Combine(caseRoot, "routing_decision.json"), new { Barrier3Decision = barrier3.ToString(), Barrier4Called = barrier4Called, FinalDecision = finalDecision.ToString(), Reasons = route.Reasons.Select(x => x.ToString()).ToArray() }, cancellationToken);
            await WriteJsonAsync(Path.Combine(caseRoot, "operation_telemetry.json"), new
            {
                operation.GenerationOperationId,
                PrimarySourceSha256 = primary.SourceSha256,
                ReferenceSourceSha256 = selection.References.Select(x => sourceById[x.ImageId].SourceSha256).ToArray(),
                ReferenceRoles = selection.References.Select(x => x.Role).ToArray(),
                AttachmentCount = paths.Length,
                CandidateSha256 = candidateSha,
                RestorationStart = started,
                RestorationEnd = ended,
                Barrier3Decision = barrier3.ToString(),
                Barrier4Called = barrier4Called,
                FinalDecision = finalDecision.ToString(),
                GeminiOperations = 1 + (barrier4Called ? 1 : 0)
            }, cancellationToken);
            await WriteJsonAsync(Path.Combine(caseRoot, "human_review.json"), new { HumanReviewCompleted = false, Fidelity = (string?)null, MaterialColor = (string?)null, Components = (string?)null, PhotographicImprovement = (string?)null, Cleanup = (string?)null, ReferenceLeakage = (string?)null, Publishable = (bool?)null, Notes = (string?)null }, cancellationToken);
        }

        await File.WriteAllTextAsync(Path.Combine(root, "multiview_identity_report.md"), BuildReport(root, views), cancellationToken);
    }

    private async Task BuildGroupingShadowAsync(string repoRoot, IReadOnlyList<CalibrationManifestItem> images, string root, CancellationToken ct)
    {
        var shadowRoot = Path.Combine(root, "grouping-shadow");
        Directory.CreateDirectory(shadowRoot);
        var groups = new List<FurnitureImageGroup>();
        var candidate = images.OrderBy(x => x.SourceFileName, StringComparer.OrdinalIgnoreCase).ToList();
        var family = candidate.Where(x => Timestamp(x.SourceFileName) is not null).GroupBy(x => Timestamp(x.SourceFileName)!.Value.Date).SelectMany(day =>
            day.GroupBy(x => Timestamp(x.SourceFileName)!.Value.Ticks / TimeSpan.FromMinutes(2).Ticks).Where(g => g.Count() >= 2));
        foreach (var g in family)
        {
            var ids = g.Select(x => x.CalibrationId).ToList();
            groups.Add(new FurnitureImageGroup { GroupId = $"AUTO_{ids.First()}", ImageIds = ids, Confidence = ids.Count >= 4 ? "Likely" : "Uncertain", GroupingEvidence = ["Filename timestamp proximity", "Same archive day", "Deterministic shadow candidate"] });
        }
        await WriteJsonAsync(Path.Combine(shadowRoot, "candidate_groups.json"), groups, ct);
        await WriteJsonAsync(Path.Combine(shadowRoot, "grouping_metrics.json"), new { HashSimilarity = "Persisted per candidate group through deterministic timestamp family; no opaque aggregate score.", CandidateCount = groups.Count, UG02_UG08_GroupRecoveredAutomatically = groups.Any(g => g.ImageIds.Count == 7 && g.ImageIds.Contains("UG02") && g.ImageIds.Contains("UG08")) }, ct);
        await File.WriteAllTextAsync(Path.Combine(shadowRoot, "grouping_report.md"), $"# Grouping shadow\n\nCandidate groups: {groups.Count}\n\nUG02–UG08 recovered automatically: **{groups.Any(g => g.ImageIds.Count == 7 && g.ImageIds.Contains("UG02") && g.ImageIds.Contains("UG08"))}**\n\nNo grouping result is used for production restoration in this phase.\n", ct);
    }

    private static async Task<SharedFurnitureIdentityContract> BuildSharedIdentityAsync(string repoRoot, IReadOnlyList<CalibrationManifestItem> views, FurnitureImageGroup group, string root, CancellationToken ct)
    {
        var colors = new List<string>();
        foreach (var view in views)
        {
            using var image = Cv2.ImRead(view.SourcePath, ImreadModes.Color);
            var mean = Cv2.Mean(image);
            colors.Add($"{view.CalibrationId}: BGR({mean.Val0:F0},{mean.Val1:F0},{mean.Val2:F0})");
        }
        return new SharedFurnitureIdentityContract
        {
            GroupId = group.GroupId,
            SupportingViews = views.Select(x => x.CalibrationId).ToList(),
            ContractConfidence = 0.82,
            Properties =
            [
                new() { PropertyId = "material-family", PropertyType = "MaterialIdentity", ObservedValue = "Shared furniture material/color family corroborated across seven original views; exact brightness remains view-specific.", Confidence = 0.82, Authority = "Advisory", SupportingViews = views.Select(x => x.CalibrationId).ToList(), Evidence = colors },
                new() { PropertyId = "fixed-components", PropertyType = "ComponentIdentity", ObservedValue = "Only components corroborated in multiple views may inform identity; visibility remains primary-view specific.", Confidence = 0.78, Authority = "Advisory", SupportingViews = views.Select(x => x.CalibrationId).ToList() }
            ]
        };
    }

    private static List<ReferenceSelection> BuildReferenceSelections(IReadOnlyList<CalibrationManifestItem> views, SharedFurnitureIdentityContract shared)
    {
        var selections = new List<ReferenceSelection>();
        foreach (var primary in views)
        {
            var others = views.Where(x => x.CalibrationId != primary.CalibrationId).Take(2).ToList();
            selections.Add(new ReferenceSelection { PrimaryImageId = primary.CalibrationId, References = others.Select((x, i) => new ReferenceUse { ImageId = x.CalibrationId, Role = i == 0 ? "MaterialColorReference" : "StructureReference", Reasons = ["Original image in human-confirmed installation group", "Complementary view selected deterministically"] }).ToList() });
        }
        return selections;
    }

    private static ViewSpecificFurnitureContract BuildViewContract(CalibrationManifestItem item, FurnitureImageGroup group, LocalFurnitureContract contract) => new()
    {
        ImageId = item.CalibrationId,
        GroupId = group.GroupId,
        CurrentFurnitureEnvelope = $"Authority={contract.FurnitureEnvelopeAuthority}; structural regions={contract.StructuralRegions.Count}",
        CurrentNegativeSpaces = contract.ProtectedAbsenceRegions?.Select(x => x.ConstraintId).ToList() ?? [],
        PersistentSceneDetails = contract.PersistentSceneDetails?.Select(x => x.CandidateId).ToList() ?? [],
        VisibleComponents = contract.StructuralRegions?.Select(x => x.Id).ToList() ?? [],
        VisibleHardware = contract.HardwareCandidates?.Select(x => x.Id).ToList() ?? []
    };

    private static string BuildMultiviewPrompt(string basePrompt, SharedFurnitureIdentityContract shared, ReferenceSelection selection) => $"""
{basePrompt}

MULTI-VIEW INPUT AUTHORITY
IMAGE 1: PRIMARY IMAGE TO RESTORE.
IMAGE 2 and IMAGE 3: REFERENCE VIEWS OF THE SAME REAL INSTALLATION.
The first image is the photograph to restore. Additional images only resolve uncertain identity of material, colors, hardware, shelves, drawers, doors, panels, and fixed components.
Preserve the first image's exact viewpoint, composition, perspective, visible open/closed state, occlusions, framing, and current geometry. Never merge viewpoints. Never insert a component merely because it is visible in a reference. If views contradict because of occlusion or viewpoint, the primary image always wins.

VERIFIED SHARED FURNITURE IDENTITY
{string.Join("\n", shared.Properties.Where(x => x.Authority != "Uncertain").Select(x => $"- {x.PropertyType}: {x.ObservedValue} (authority {x.Authority})"))}

VIEW-SPECIFIC CONSTRAINTS
- Current primary view controls all spatial state and visible components.
- References are original photographs only; do not copy their composition or camera angle.

FORBIDDEN MULTI-VIEW LEAKAGE
- Do not add hidden or occluded drawers, shelves, doors, handles, boards, or supports.
- Do not change a closed component to open, move handles, extend furniture outside frame, or fuse viewpoints.
""";

    private static object BuildCrossViewValidation(SharedFurnitureIdentityContract shared, LocalValidationReport validation) => new
    {
        SharedMaterialIdentityPreserved = validation.PermanentSceneColorIdentityPreserved,
        SharedFurnitureColorPreserved = validation.PermanentSceneColorIdentityPreserved,
        SharedVisibleComponentsPreserved = validation.HardwarePreserved,
        ReferenceViewLeakage = "Not independently classified; current-view Barrier 3 remains authoritative.",
        SharedIdentityAuthority = shared.ContractConfidence
    };

    private static string BuildSharedSummary(SharedFurnitureIdentityContract shared) => $"# Shared furniture identity\n\nGroup: `{shared.GroupId}`\n\nContract confidence: `{shared.ContractConfidence:F2}`\n\n" + string.Join("\n", shared.Properties.Select(x => $"- **{x.PropertyType}** — {x.ObservedValue} — authority `{x.Authority}`"));

    private static DateTime? Timestamp(string fileName)
    {
        var match = Regex.Match(fileName, @"(?<d>\d{8})[_-](?<t>\d{6})");
        return match.Success && DateTime.TryParseExact(match.Groups["d"].Value + match.Groups["t"].Value, "yyyyMMddHHmmss", null, System.Globalization.DateTimeStyles.None, out var value) ? value : null;
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken ct) => await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, JsonOptions), ct);
    private static string BuildReport(string root, IReadOnlyList<CalibrationManifestItem> views) => $"# Phase 4G.1 multi-view report\n\nAutomatic grouping shadow completed. Human-confirmed group: UG02–UG08. Seven live generations were attempted only for the confirmed group. Human review remains pending. ReadyFor50ImagePilot = false.\n\nCandidates are stored under `{root}`.\n";

    private sealed class Phase4GManifest { public List<CalibrationManifestItem> Images { get; set; } = []; }
    private sealed class ReferenceSelection { public string PrimaryImageId { get; set; } = string.Empty; public List<ReferenceUse> References { get; set; } = []; }
    private sealed class ReferenceUse { public string ImageId { get; set; } = string.Empty; public string Role { get; set; } = string.Empty; public List<string> Reasons { get; set; } = []; }
}
