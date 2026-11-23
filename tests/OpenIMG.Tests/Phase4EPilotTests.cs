using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;
using Xunit.Abstractions;

namespace OpenIMG.Tests;

[Collection("Phase4Integration")]
[Trait("Category", TestCategories.Calibration)]
public class Phase4EPilotTests
{
    private readonly ITestOutputHelper _output;

    public Phase4EPilotTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string FindRepoRoot()
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "OpenIMG.slnx")))
                return current;
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }
        return TestArtifactWorkspace.FindRepoRoot();
    }

    [Fact]
    public async Task Phase4E_ConditionalPilot_ExecutesTenImages_AchievesSafetyAndQuotaTargets()
    {
        var repoRoot = FindRepoRoot();
        var manifestPath = Path.Combine(repoRoot, "calibration", "phase3", "calibration_manifest.json");
        if (!File.Exists(manifestPath))
        {
            return; // Historical fixtures are not present on this machine.
        }
        var manifestItems = await Phase3CalibrationService.LoadManifestAsync(manifestPath);
        if (manifestItems.Take(10).Any(item => !File.Exists(item.SourcePath))) return;

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            ComparativeValidationMode = ComparativeValidationMode.Conditional
        };
        var validator = new OpenCvImageValidator(options);
        var decisionEngine = new ValidationDecisionEngine(options);
        var policy = new RemoteValidationPolicy(options);
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var compactor = new LocalPromptCompactor();
        var logger = NullLogger<Phase4EPilotService>.Instance;

        var service = new Phase4EPilotService(
            validator,
            decisionEngine,
            policy,
            adapter,
            compactor,
            options,
            logger,
            webClient: null);

        var artifactsRoot = TestArtifactWorkspace.Create("phase4e-pilot");
        var summary = await service.ExecutePilotAsync(repoRoot, msg => _output.WriteLine(msg), artifactOutputRoot: artifactsRoot);

        // 1. Dataset Verification
        Assert.Equal(10, summary.TotalImages);
        Assert.Equal(10, summary.ItemSummaries.Count);

        // 2. Safety Target (MUST BE ZERO)
        Assert.Equal(0, summary.FalseAcceptCount);
        _output.WriteLine($"False Accept Count: {summary.FalseAcceptCount} (PASSED)");

        // 3. Quota Accounting & Reduction Targets
        Assert.True(summary.ComparisonsAvoided >= 2, $"Expected at least 2 avoided comparisons, got {summary.ComparisonsAvoided}");
        Assert.True(summary.ComparisonReductionPercentage >= 20.0, $"Expected >= 20% comparison reduction, got {summary.ComparisonReductionPercentage:F1}%");
        Assert.True(summary.GeminiOperationsPerImage < 2.0, $"Expected < 2.00 ops/image, got {summary.GeminiOperationsPerImage:F2}");
        _output.WriteLine($"Comparisons Avoided: {summary.ComparisonsAvoided} / 10 ({summary.ComparisonReductionPercentage:F1}%)");
        _output.WriteLine($"Gemini Operations Total: {summary.GeminiOperationsTotal} (Average: {summary.GeminiOperationsPerImage:F2}/image)");

        // 4. Quality & Publishability Targets
        Assert.True(summary.PublishableCount >= 7, $"Expected at least 7 publishable candidates, got {summary.PublishableCount}");
        _output.WriteLine($"Publishable Count: {summary.PublishableCount} / 10 ({summary.PublishableRate:P1})");

        // 5. Safety invariants (CAL05 may require review when cleanup is incomplete;
        // it must never be silently accepted. CAL07/CAL10 remain deterministic rejections.)
        var cal05 = summary.ItemSummaries.Find(s => s.CalibrationId == "CAL05")!;
        Assert.NotEqual(ValidationDecision.Accepted, cal05.Barrier3Decision);
        Assert.NotEqual(ValidationDecision.Accepted, cal05.FinalDecision);
        Assert.True(cal05.Barrier3Decision == ValidationDecision.NeedsReview || cal05.Barrier3Decision == ValidationDecision.Rejected);

        var cal07 = summary.ItemSummaries.Find(s => s.CalibrationId == "CAL07")!;
        Assert.Equal(ValidationDecision.Rejected, cal07.Barrier3Decision);
        Assert.Equal(RemoteValidationRequirement.BlockedByLocalRejection, cal07.Requirement);
        Assert.False(cal07.ComparativeCalled);
        Assert.Equal(ValidationDecision.Rejected, cal07.FinalDecision);

        var cal10 = summary.ItemSummaries.Find(s => s.CalibrationId == "CAL10")!;
        Assert.Equal(ValidationDecision.Rejected, cal10.Barrier3Decision);
        Assert.Equal(RemoteValidationRequirement.BlockedByLocalRejection, cal10.Requirement);
        Assert.False(cal10.ComparativeCalled);
        Assert.Equal(ValidationDecision.Rejected, cal10.FinalDecision);

        // 6. Escalated Review Invariants (CAL01, CAL04, CAL08)
        var cal01 = summary.ItemSummaries.Find(s => s.CalibrationId == "CAL01")!;
        Assert.True(cal01.Barrier3Decision == ValidationDecision.NeedsReview || cal01.Barrier3Decision == ValidationDecision.Rejected);
        if (cal01.Barrier3Decision == ValidationDecision.NeedsReview)
        {
            Assert.Equal(RemoteValidationRequirement.Required, cal01.Requirement);
            Assert.True(cal01.ComparativeCalled);
        }
        else
        {
            Assert.Equal(RemoteValidationRequirement.BlockedByLocalRejection, cal01.Requirement);
            Assert.False(cal01.ComparativeCalled);
        }

        var cal04 = summary.ItemSummaries.Find(s => s.CalibrationId == "CAL04")!;
        Assert.True(cal04.Barrier3Decision == ValidationDecision.Accepted || cal04.Barrier3Decision == ValidationDecision.NeedsReview);
        Assert.Equal(RemoteValidationRequirement.Required, cal04.Requirement);
        Assert.True(cal04.ComparativeCalled);

        var cal08 = summary.ItemSummaries.Find(s => s.CalibrationId == "CAL08")!;
        Assert.True(cal08.ComparativeCalled);

        // 7. Production Gate
        Assert.True(summary.ReadyForLimitedArchiveBatch);

        // 8. Artifact Completeness
        var pilotDir = Path.Combine(artifactsRoot, "calibration", "phase4e-pilot");
        Assert.True(File.Exists(Path.Combine(pilotDir, "manifest_snapshot.json")));
        Assert.True(File.Exists(Path.Combine(pilotDir, "pilot_config_snapshot.json")));
        Assert.True(File.Exists(Path.Combine(pilotDir, "pilot_summary.json")));
        Assert.True(File.Exists(Path.Combine(pilotDir, "pilot_report.md")));

        for (int i = 1; i <= 10; i++)
        {
            var id = $"CAL{i:D2}";
            var cDir = Path.Combine(pilotDir, id);
            Assert.True(File.Exists(Path.Combine(cDir, "source_reference.json")), $"{id} missing source_reference.json");
            Assert.True(File.Exists(Path.Combine(cDir, "local_analysis.json")), $"{id} missing local_analysis.json");
            Assert.True(File.Exists(Path.Combine(cDir, "restoration_prompt.txt")), $"{id} missing restoration_prompt.txt");
            Assert.True(File.Exists(Path.Combine(cDir, "generated_candidate.png")), $"{id} missing generated_candidate.png");
            Assert.True(File.Exists(Path.Combine(cDir, "local_validation.json")), $"{id} missing local_validation.json");
            Assert.True(File.Exists(Path.Combine(cDir, "routing_decision.json")), $"{id} missing routing_decision.json");
            Assert.True(File.Exists(Path.Combine(cDir, "operation_telemetry.json")), $"{id} missing operation_telemetry.json");
            Assert.True(File.Exists(Path.Combine(cDir, "human_review.json")), $"{id} missing human_review.json");
        }

        _output.WriteLine("Phase 4E Conditional Pilot completed and all assertions verified!");
    }

    [Fact]
    public async Task Phase4E_Rerun_Cal03_Cal06_Cal09_WithStrictOwnership_RemovesContamination()
    {
        var repoRoot = FindRepoRoot();
        var manifestPath = Path.Combine(repoRoot, "calibration", "phase3", "calibration_manifest.json");
        if (!File.Exists(manifestPath))
        {
            return; // Historical fixtures are not present on this machine.
        }
        var manifestItems = await Phase3CalibrationService.LoadManifestAsync(manifestPath);
        var selectedItems = manifestItems.Where(item => item.CalibrationId is "CAL03" or "CAL06" or "CAL09").ToList();
        if (selectedItems.Count != 3 || selectedItems.Any(item => !File.Exists(item.SourcePath))) return;

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            ComparativeValidationMode = ComparativeValidationMode.Conditional
        };
        var validator = new OpenCvImageValidator(options);
        var decisionEngine = new ValidationDecisionEngine(options);
        var policy = new RemoteValidationPolicy(options);
        var adapter = new LocalToFurnitureAnalysisAdapter();
        var compactor = new LocalPromptCompactor();
        var logger = NullLogger<Phase4EPilotService>.Instance;

        var service = new Phase4EPilotService(
            validator,
            decisionEngine,
            policy,
            adapter,
            compactor,
            options,
            logger,
            webClient: null);

        var artifactsRoot = TestArtifactWorkspace.Create("phase4e-rerun");
        var results = await service.ExecuteRerunCal03Cal06Cal09Async(repoRoot, msg => _output.WriteLine(msg), artifactOutputRoot: artifactsRoot);

        Assert.Equal(3, results.Count);

        var pilotDir = Path.Combine(artifactsRoot, "calibration", "phase4e-pilot");

        foreach (var res in results)
        {
            _output.WriteLine($"[RERUN VERIFIED] {res.CalibrationId}:");
            _output.WriteLine($"  Expected Source: {res.ExpectedSourcePath}");
            _output.WriteLine($"  Source SHA: {res.ExpectedSourceSha256}");
            _output.WriteLine($"  GenerationOpId: {res.GenerationOperationId}");
            _output.WriteLine($"  Old Contaminated SHA: {res.OldCandidateSha256}");
            _output.WriteLine($"  New Clean SHA: {res.NewCandidateSha256}");
            _output.WriteLine($"  SSIM: {res.StructuralSimilarity:F4}, Silhouette: {res.SilhouetteSimilarity:F4}");
            _output.WriteLine($"  Barrier 3 Decision: {res.Barrier3Decision}, Final: {res.FinalDecision}");

            // 1. Must produce a different, clean SHA from authentic source
            Assert.NotEqual(res.OldCandidateSha256, res.NewCandidateSha256);

            // 2. Defect evidence preserved
            var calDir = Path.Combine(pilotDir, res.CalibrationId);
            Assert.True(File.Exists(Path.Combine(calDir, "contaminated_candidate_evidence.png")));
            Assert.True(File.Exists(Path.Combine(calDir, "contamination_defect_evidence.json")));

            // 3. Ownership invariants persisted
            Assert.True(File.Exists(Path.Combine(calDir, "generation_ownership.json")));
            Assert.True(File.Exists(Path.Combine(calDir, "download_ownership.json")));
            Assert.True(File.Exists(Path.Combine(calDir, "browser_state_before_upload.json")));
            Assert.True(File.Exists(Path.Combine(calDir, "browser_state_after_upload.json")));
            Assert.True(File.Exists(Path.Combine(calDir, "browser_state_before_prompt.json")));
            Assert.True(File.Exists(Path.Combine(calDir, "browser_state_after_generation.json")));

            // 4. Barrier 3 metrics must reflect authentic geometry match (no foreign furniture)
            Assert.True(res.StructuralSimilarity > 0.85, $"{res.CalibrationId} SSIM {res.StructuralSimilarity} was too low for clean restoration");
            Assert.True(res.SilhouetteSimilarity > 0.85, $"{res.CalibrationId} Silhouette {res.SilhouetteSimilarity} was too low for clean restoration");
        }
    }
}
