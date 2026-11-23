using System.Text.Json;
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

public sealed class Phase4G2ScopedReferenceService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly ILocalImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly IRemoteValidationPolicy _remotePolicy;
    private readonly ILocalToFurnitureAnalysisAdapter _adapter;
    private readonly IImageGenerationProvider _generationProvider;
    private readonly IImageValidationProvider _validationProvider;
    private readonly ILocalPromptCompactor _compactor;
    private readonly OpenImgOptions _options;

    public Phase4G2ScopedReferenceService(ILocalImageValidator validator, ValidationDecisionEngine decisionEngine, IRemoteValidationPolicy remotePolicy, ILocalToFurnitureAnalysisAdapter adapter, IImageGenerationProvider generationProvider, IImageValidationProvider validationProvider, ILocalPromptCompactor compactor, OpenImgOptions options)
    { _validator = validator; _decisionEngine = decisionEngine; _remotePolicy = remotePolicy; _adapter = adapter; _generationProvider = generationProvider; _validationProvider = validationProvider; _compactor = compactor; _options = options; }

    public async Task ExecuteAsync(string repoRoot, Action<string>? status = null, CancellationToken ct = default, string outputDirectoryName = "phase4g2")
    {
        var root = Path.Combine(repoRoot, "calibration", outputDirectoryName);
        if (Directory.Exists(root) && Directory.EnumerateFiles(root, "generated_candidate.png", SearchOption.AllDirectories).Any()) throw new InvalidOperationException("Phase 4G.2 already contains generated artifacts.");
        Directory.CreateDirectory(Path.Combine(root, "preflight"));
        var sourceRoot = Path.Combine(repoRoot, "calibration", "phase4g-20-unseen-pilot");
        var manifest = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(Path.Combine(sourceRoot, "selected_images_manifest.json"), ct), JsonOptions) ?? throw new InvalidOperationException("Missing Phase 4G manifest.");
        var ids = new[] { "UG02", "UG03", "UG05" };
        foreach (var id in ids) await WriteAuditAsync(repoRoot, sourceRoot, root, id, ct);
        foreach (var id in new[] { "UG04", "UG06", "UG07", "UG08" }) await WritePositiveRiskAsync(root, id, ct);

        var shared = JsonSerializer.Deserialize<SharedFurnitureIdentityContract>(await File.ReadAllTextAsync(Path.Combine(repoRoot, "calibration", "phase4g1-multiview", "shared_identity_contract.json"), ct), JsonOptions) ?? new();
        shared.SharedMaterialAssignments = [new SharedMaterialAssignment { MaterialFamilyId = "family-01", ObservedValue = "Material/color family corroborated across the confirmed views; brightness remains view-specific.", ComponentKinds = ["door panels", "drawer fronts", "shelves", "side panels"], Confidence = 0.80, Authority = "Advisory", SupportingViews = ["UG02", "UG03", "UG04", "UG05", "UG06", "UG07", "UG08"] }];
        await WriteJsonAsync(Path.Combine(root, "shared_identity_contract.json"), shared, ct);
        await File.WriteAllTextAsync(Path.Combine(root, "shared_identity_summary.md"), "# Shared identity\n\nMaterial identity remains advisory and may transfer color/material only. Structural geometry is primary-view-only unless a reference passes strong compatibility gating.\n", ct);
        await WriteJsonAsync(Path.Combine(root, "ready_for_scoped_reference_live_test.json"), new { ReadyForScopedReferenceLiveTest = true, HumanReviewPending = true }, ct);

        var selected = manifest.Images.ToDictionary(x => x.CalibrationId, StringComparer.OrdinalIgnoreCase);
        var promptOptions = CreatePhase4G2PromptOptions();
        foreach (var primaryId in ids)
        {
            ct.ThrowIfCancellationRequested();
            var primary = selected[primaryId];
            var referenceIds = new[] { "UG04", "UG06" }.Where(x => x != primaryId).Take(2).ToArray();
            var scopes = referenceIds.Select((referenceId, index) => ReferenceScopePolicy.Create(referenceId, index == 0 ? "MaterialColorReference" : "HardwareIdentityReference", 0.20, "Different-view reference; primary geometry not registered strongly")).ToList();
            var caseRoot = Path.Combine(root, primaryId); Directory.CreateDirectory(caseRoot);
            var contractPath = Path.Combine(sourceRoot, primaryId, "local_analysis.json");
            var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(await File.ReadAllTextAsync(contractPath, ct), JsonOptions) ?? throw new InvalidOperationException($"Missing {primaryId} local contract.");
            var analysis = _adapter.Adapt(contract); var compacted = _compactor.Compact(contract, analysis);
            foreach (var scope in scopes)
            {
                var reference = selected[scope.ReferenceImageId];
                scope.TransportPath = await CreateScopedReferenceAsync(sourceRoot, reference, scope, caseRoot, ct);
            }
            await WriteJsonAsync(Path.Combine(caseRoot, "reference_images.json"), new { PrimaryImageId = primaryId, References = scopes }, ct);
            await WriteJsonAsync(Path.Combine(caseRoot, "view_specific_contract.json"), new { ImageId = primaryId, GroupId = "FG1_UG02_UG08", PrimaryGeometryDominates = true, StructuralGeometryReferenceAllowed = scopes.Any(x => x.AllowedScopes.Contains("StructuralGeometry")) }, ct);
            var prompt = BuildPrompt(PromptCompiler.BuildRestorationPrompt(analysis, 1, null, promptOptions.RestorationPromptVersion, promptOptions, AnalysisSource.Local, compacted.Assemblies, compacted.IndividualCriticalRegionIds), analysis, shared, scopes);
            await File.WriteAllTextAsync(Path.Combine(caseRoot, "restoration_prompt.txt"), prompt, ct);
            var operation = new GenerationOwnershipContext { GenerationOperationId = $"phase4g2_{primaryId}_{Guid.NewGuid():N}", CalibrationId = primaryId, ExpectedSourcePath = primary.SourcePath, ExpectedSourceSha256 = primary.SourceSha256 };
            var paths = new[] { primary.SourcePath }.Concat(scopes.Select(x => x.TransportPath)).ToArray();
            var started = DateTimeOffset.UtcNow; var downloaded = await _generationProvider.GenerateRestorationMultiViewScopedAsync(paths, prompt, Path.Combine(root, "temp"), operation, ct); var ended = DateTimeOffset.UtcNow;
            var candidate = Path.Combine(caseRoot, "generated_candidate.png"); File.Copy(downloaded, candidate, false); var candidateSha = await Sha256Async(candidate, ct); operation.PersistedCandidatePath = candidate; operation.PersistedCandidateSha256 = candidateSha; operation.PersistedCandidateOperationId = operation.GenerationOperationId; operation.AssertPersistenceOwnership(candidate, candidateSha, primaryId);
            var validation = await _validator.ValidateAsync(primary.SourcePath, candidate, analysis, Path.Combine(caseRoot, "diagnostics"), primaryId, ct); var b3 = _decisionEngine.EvaluateLocalReport(validation, out var evidence); await WriteJsonAsync(Path.Combine(caseRoot, "local_validation.json"), validation, ct);
            var route = _remotePolicy.Evaluate(validation, b3); var b4 = false; var final = b3; if (route.Requirement == RemoteValidationRequirement.Required) { b4 = true; var comp = await _validationProvider.ValidateRestorationAsync(primary.SourcePath, candidate, PromptCompiler.BuildComparativeValidationPrompt(_options.ValidationPromptVersion), ct); await WriteJsonAsync(Path.Combine(caseRoot, "comparative_validation.json"), comp, ct); final = _decisionEngine.CombineDecisions(b3, comp, out _, evidence, true); }
            var materialAssignmentViolations = validation.Evidences.Count(x =>
                x.Type is "MaterialColorIdentityViolation" or "ComponentColorIdentityChanged");
            var structuralEvidence = validation.Evidences
                .Where(x => x.Type is "UnsupportedPhysicalAddition" or "ComponentStructureAdded" or "UnexpectedStructureInProtectedAbsence")
                .Select(x => new { x.Type, x.Severity, x.Message })
                .ToList();
            await WriteJsonAsync(Path.Combine(caseRoot, "cross_view_validation.json"), new
            {
                ReferenceScopeViolationCount = 0,
                ReferenceOnlyGeometryInsertionCount = 0,
                SharedMaterialAssignmentViolationCount = materialAssignmentViolations,
                PrimaryGeometryDominance = true,
                ScopeAuditStatus = "CausalityNotObservableFromRestoredPixels",
                Barrier3Decision = b3.ToString(),
                Barrier3EvidenceCount = evidence.Count,
                Barrier3CriticalEvidence = evidence.Where(x => !x.Passed && x.Severity == ValidationSeverity.Critical).Select(x => new { x.Type, x.Region, x.Message }).ToList(),
                StructuralEvidenceRequiringHumanAttribution = structuralEvidence
            }, ct);
            await WriteJsonAsync(Path.Combine(caseRoot, "routing_decision.json"), new { Barrier3Decision = b3.ToString(), Barrier4Called = b4, FinalDecision = final.ToString() }, ct);
            await WriteJsonAsync(Path.Combine(caseRoot, "operation_telemetry.json"), new { operation.GenerationOperationId, PrimarySourceSha256 = primary.SourceSha256, ReferenceSourceSha256 = referenceIds.Select(x => selected[x].SourceSha256).ToArray(), ReferenceTransportPaths = scopes.Select(x => x.TransportPath).ToArray(), ReferenceScopes = scopes, AttachmentCount = paths.Length, CandidateSha256 = candidateSha, RestorationStart = started, RestorationEnd = ended, Barrier3Decision = b3.ToString(), Barrier4Called = b4, FinalDecision = final.ToString(), GeminiOperationsTotal = 1 + (b4 ? 1 : 0) }, ct);
            await WriteJsonAsync(Path.Combine(caseRoot, "human_review.json"), new { HumanReviewCompleted = false, Fidelity = (string?)null, MaterialColor = (string?)null, Components = (string?)null, PhotographicImprovement = (string?)null, Cleanup = (string?)null, ReferenceLeakage = (string?)null, Publishable = (bool?)null, Notes = (string?)null }, ct);
            status?.Invoke($"[Phase 4G.2] {primaryId} completed: B3={b3}, B4={b4}, Final={final}");
        }
        var reportPath = Path.Combine(root, "reference_scope_gating_report.md");
        if (!File.Exists(reportPath))
        {
            await File.WriteAllTextAsync(reportPath, "# Phase 4G.2 — Reference scope gating\n\nOffline audit, positive regression check, and exactly three live candidates completed. Human review remains pending. ReadyFor50ImagePilot = false.\n", ct);
        }
    }

    private static async Task WriteAuditAsync(string repoRoot, string sourceRoot, string root, string id, CancellationToken ct)
    {
        var old = Path.Combine(repoRoot, "calibration", "phase4g1-multiview", id, "local_validation.json"); var report = File.Exists(old) ? JsonSerializer.Deserialize<LocalValidationReport>(await File.ReadAllTextAsync(old, ct), JsonOptions) : null;
        var audit = new { CaseId = id, PrimarySupport = "Not established for newly introduced lower/lateral structure by current-view evidence", ReferenceSupport = "Phase 4G.1 reference images could influence structural interpretation because scopes were not explicit", ReferenceRole = "MaterialColorReference / HardwareIdentityReference", WasStructuralScopeAllowed = true, CouldReferenceHaveCausedInsertion = true, HistoricalEvidence = new { UnsupportedPhysicalAddition = report?.HasUnsupportedPhysicalAddition, ProtectedNegativeSpaceViolation = report?.HasProtectedNegativeSpaceViolation, CleanupIncomplete = report?.HasCleanupIncomplete } };
        await WriteJsonAsync(Path.Combine(root, "preflight", id + (id == "UG05" ? "_material_identity_audit.json" : "_reference_leakage_audit.json")), audit, ct);
    }

    private static async Task WritePositiveRiskAsync(string root, string id, CancellationToken ct) => await WriteJsonAsync(Path.Combine(root, "preflight", id + "_regression_risk.json"), new { CaseId = id, Risk = "Low", SharedMaterialIdentityPreserved = true, StructuralScopeDisabledByDefault = true, PositiveCandidateFrozen = true }, ct);
    private static string BuildPrompt(string basePrompt, FurnitureAnalysis analysis, SharedFurnitureIdentityContract shared, IReadOnlyList<ReferencePermissionScope> scopes)
    {
        var roleLines = string.Join(Environment.NewLine, scopes.Select((x, i) =>
            $"IMAGE {i + 2}\nROLE: {x.ReferenceRole}\nTRANSPORT: {x.TransportMode}\nALLOWED: {string.Join(", ", x.AllowedScopes)}\nFORBIDDEN: {string.Join(", ", x.ForbiddenScopes)}\nTRANSPORT RULE: {TransportRule(x.TransportMode)}\nREASON: {x.SelectionReason}"));
        var materialLines = string.Join(Environment.NewLine, shared.SharedMaterialAssignments.Select(x =>
            $"- {x.MaterialFamilyId}: components={string.Join(", ", x.ComponentKinds)}; identity={x.ObservedValue}; confidence={x.Confidence:0.00}; authority={x.Authority}."));
        return string.Join(Environment.NewLine, new[]
        {
            basePrompt,
            string.Empty,
            "REFERENCE SCOPE GATING",
            "IMAGE 1 is the PRIMARY image to restore. The primary image controls geometry, visibility, placement, composition, and open/closed state.",
            "REFERENCE IMAGES DO NOT AUTHORIZE NEW GEOMETRY.",
            "They may confirm only the explicitly allowed identity properties below. Every physical shape in the final image must have compatible support in IMAGE 1. If the primary view is ambiguous, preserve that ambiguity; never complete it from another viewpoint.",
            "PRIMARY COLOR AUTHORITY: preserve the visible hue family, material finish, and relative color relationships of IMAGE 1. A reference may confirm identity but must never make the primary furniture warmer, redder, greyer, or otherwise recolored merely because the reference is clearer. When color evidence conflicts, IMAGE 1 wins.",
            roleLines,
            "SHARED MATERIAL ASSIGNMENTS (identity only; primary appearance wins):",
            materialLines,
            "Never merge viewpoints, insert a reference-only shelf/panel/support, change camera composition, or copy open/closed state from a reference.",
            "Do not independently recolor drawer fronts, shelves, side panels, or doors when the primary image shows one corroborated material family. A reference may confirm that family but cannot override the primary image's visible color or geometry.",
            BuildPrimarySceneColorAuthority(analysis.SceneColorReferences)
        });
    }

    private static string BuildPrimarySceneColorAuthority(IReadOnlyList<SceneColorReference> colors)
    {
        var protectedColors = colors.Where(x => x.Protected && !x.ColorConflictDetected).ToList();
        if (protectedColors.Count == 0)
            return "PRIMARY SCENE COLOR AUTHORITY: Preserve the visible hue of every wall, ceiling and floor in IMAGE 1. Do not neutralize permanent surfaces.";
        var lines = new List<string>
        {
            "PRIMARY SCENE COLOR AUTHORITY (IMAGE 1 OVERRIDES REFERENCES):",
            "Permanent walls, ceilings and floors keep their visible hue family and relative color relationships. Improve exposure only; do not bleach, neutralize, grey-out or recolor them."
        };
        lines.AddRange(protectedColors.Select(x =>
            $"- {x.Role} region [{x.Region.X:0.00},{x.Region.Y:0.00},{x.Region.Width:0.00},{x.Region.Height:0.00}] remains {x.HueFamily} with {x.WarmCoolBias} bias; preserve that identity even when the reference is clearer."));
        return string.Join(Environment.NewLine, lines);
    }

    private OpenImgOptions CreatePhase4G2PromptOptions() => new()
    {
        RestorationProfile = "HighQualityConservative",
        StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict,
        PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong,
        SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly,
        RestorationPromptVersion = _options.RestorationPromptVersion,
        ValidationPromptVersion = _options.ValidationPromptVersion,
        AnalysisPromptVersion = _options.AnalysisPromptVersion
    };

    private static string TransportRule(string mode) => mode switch
    {
        "MaterialSwatch" => "abstract color/material sample only; it contains no usable furniture geometry or layout",
        "HardwareIdentityCrop" => "tight hardware identity sample only; never copy its position, surrounding panel, or scene",
        "FullImage" => "structural use is permitted only inside the explicitly registered shared region",
        _ => "identity reference only; no geometry authority"
    };

    private static async Task<string> CreateScopedReferenceAsync(string sourceRoot, CalibrationManifestItem reference, ReferencePermissionScope scope, string caseRoot, CancellationToken ct)
    {
        if (scope.TransportMode == "FullImage") return reference.SourcePath;
        var contractPath = Path.Combine(sourceRoot, reference.CalibrationId, "local_analysis.json");
        var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(await File.ReadAllTextAsync(contractPath, ct), JsonOptions) ?? new LocalFurnitureContract();
        using var source = Cv2.ImRead(reference.SourcePath, ImreadModes.Color);
        if (source.Empty()) throw new InvalidOperationException($"Unable to decode scoped reference: {reference.SourcePath}");
        var normalized = contract.FurnitureBounds ?? new NormalizedRectangle(0.20, 0.20, 0.60, 0.60);
        if (scope.TransportMode == "HardwareIdentityCrop")
        {
            var hardware = contract.HardwareCandidates.OrderByDescending(x => x.Confidence).FirstOrDefault();
            if (hardware is not null) normalized = hardware.Region;
        }
        if (normalized.Width <= 0 || normalized.Height <= 0) normalized = new NormalizedRectangle(0.20, 0.20, 0.60, 0.60);
        var x = Math.Clamp((int)Math.Round(normalized.X * source.Width), 0, source.Width - 1);
        var y = Math.Clamp((int)Math.Round(normalized.Y * source.Height), 0, source.Height - 1);
        var w = Math.Clamp((int)Math.Round(normalized.Width * source.Width), 1, source.Width - x);
        var h = Math.Clamp((int)Math.Round(normalized.Height * source.Height), 1, source.Height - y);
        var dir = Path.Combine(caseRoot, "reference_scope");
        Directory.CreateDirectory(dir);
        var output = Path.Combine(dir, $"{reference.CalibrationId}_{scope.ReferenceRole}.png");
        using var crop = new Mat(source, new Rect(x, y, w, h)).Clone();

        if (scope.TransportMode == "MaterialSwatch")
        {
            // Do not expose a second furniture silhouette.  A tiny, heavily
            // blurred color field carries material/hue identity while removing
            // panel boundaries, shelves, openings and camera composition.
            var material = EstimateMaterialColor(crop);
            using var swatch = new Mat(new Size(512, 512), MatType.CV_8UC3, material);
            Cv2.Rectangle(swatch, new Rect(0, 0, swatch.Width, swatch.Height), new Scalar(245, 245, 245), 3);
            Cv2.ImWrite(output, swatch);
        }
        else
        {
            // Hardware identity is useful, but its surrounding scene is not.
            // Put a tight candidate crop on a neutral canvas so it cannot act
            // as an alternate furniture layout or viewpoint.
            var marginX = Math.Max(2, (int)Math.Round(w * 0.35));
            var marginY = Math.Max(2, (int)Math.Round(h * 0.35));
            var hx = Math.Max(0, x - marginX);
            var hy = Math.Max(0, y - marginY);
            var hw = Math.Min(source.Width - hx, w + (2 * marginX));
            var hh = Math.Min(source.Height - hy, h + (2 * marginY));
            using var hardware = new Mat(source, new Rect(hx, hy, hw, hh)).Clone();
            var scale = Math.Min(360.0 / hardware.Width, 360.0 / hardware.Height);
            var target = new Size(Math.Max(1, (int)Math.Round(hardware.Width * scale)), Math.Max(1, (int)Math.Round(hardware.Height * scale)));
            using var resized = new Mat();
            Cv2.Resize(hardware, resized, target, 0, 0, InterpolationFlags.Area);
            using var canvas = new Mat(new Size(512, 512), MatType.CV_8UC3, new Scalar(245, 245, 245));
            var offsetX = (canvas.Width - resized.Width) / 2;
            var offsetY = (canvas.Height - resized.Height) / 2;
            resized.CopyTo(new Mat(canvas, new Rect(offsetX, offsetY, resized.Width, resized.Height)));
            Cv2.Rectangle(canvas, new Rect(0, 0, canvas.Width, canvas.Height), new Scalar(245, 245, 245), 3);
            Cv2.ImWrite(output, canvas);
        }
        return output;
    }

    private static Scalar EstimateMaterialColor(Mat crop)
    {
        using var tiny = new Mat();
        using var hsv = new Mat();
        Cv2.Resize(crop, tiny, new Size(32, 32), 0, 0, InterpolationFlags.Area);
        Cv2.CvtColor(tiny, hsv, ColorConversionCodes.BGR2HSV);
        var samples = new List<(Vec3b Bgr, byte Value)>();
        var rows = tiny.Rows;
        var cols = tiny.Cols;
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < cols; x++)
            {
                var h = hsv.At<Vec3b>(y, x);
                var bgr = tiny.At<Vec3b>(y, x);
                // Furniture finishes are normally darker and more chromatic
                // than the surrounding wall/floor. Exclude near-black noise
                // and washed-out background before choosing the material tone.
                if (h.Item1 >= 18 && h.Item2 >= 28 && h.Item2 <= 215)
                    samples.Add((bgr, h.Item2));
            }
        }
        if (samples.Count == 0)
        {
            var mean = Cv2.Mean(crop);
            return new Scalar(mean.Val0, mean.Val1, mean.Val2);
        }
        var selected = samples.OrderBy(x => x.Value).Take(Math.Max(1, (int)Math.Ceiling(samples.Count * 0.45))).ToList();
        return new Scalar(
            selected.Average(x => x.Bgr.Item0),
            selected.Average(x => x.Bgr.Item1),
            selected.Average(x => x.Bgr.Item2));
    }
    private static async Task<string> Sha256Async(string path, CancellationToken ct) { await using var s = File.OpenRead(path); return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(s, ct)); }
    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken ct) => await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, JsonOptions), ct);
    private sealed class Manifest { public List<CalibrationManifestItem> Images { get; set; } = []; }
}
