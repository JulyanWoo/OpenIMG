using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;
using Xunit.Abstractions;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase4D1LiveVerificationTests
{
    private readonly ITestOutputHelper _output;

    public Phase4D1LiveVerificationTests(ITestOutputHelper output)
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
        return Directory.GetCurrentDirectory();
    }

    [Fact]
    public async Task Phase4D1_LiveRouting_VerifiesThreeCases_And_EnforcesZeroUnsafeSkips()
    {
        var repoRoot = FindRepoRoot();
        var cal01SourcePath = @"E:\IMAGENES TEST\20170521_151003.jpg";
        if (!File.Exists(cal01SourcePath))
        {
            return; // Skip if external test drive not mounted
        }

        var options = new OpenImgOptions
        {
            RestorationProfile = "HighQualityConservative",
            ComparativeValidationMode = ComparativeValidationMode.Conditional
        };
        var validator = new OpenCvImageValidator(options);
        var decisionEngine = new ValidationDecisionEngine(options);
        var policy = new RemoteValidationPolicy(options);
        var logger = NullLogger<Phase4D1LiveVerificationService>.Instance;

        var isolatedArtifactsRoot = TestArtifactWorkspace.Create("phase4d-routing");
        var service = new Phase4D1LiveVerificationService(
            validator,
            decisionEngine,
            policy,
            options,
            logger,
            webClient: null);

        var summary = await service.ExecuteVerificationAsync(repoRoot, msg => _output.WriteLine(msg), artifactOutputRoot: isolatedArtifactsRoot);

        // 1. Case 1 Assertions: Low-Risk Accepted -> comparative skipped
        Assert.Equal(ValidationDecision.Accepted, summary.Case1_Barrier3);
        Assert.Equal(RemoteValidationRequirement.NotRequired, summary.Case1_Requirement);
        Assert.False(summary.Case1_ComparativeCalled, "Case 1 must skip comparative validation");
        Assert.Equal(1, summary.Case1_OperationsTotal);
        Assert.Equal(ValidationDecision.Accepted, summary.Case1_FinalDecision);

        // 2. Case 2 Assertions: Under Phase 4F.3, CAL01 Candidate A (invented strut) is detected as Critical UnsupportedPhysicalAddition -> Rejected.
        if (summary.Case2_Barrier3 == ValidationDecision.NeedsReview)
        {
            Assert.Equal(RemoteValidationRequirement.Required, summary.Case2_Requirement);
            Assert.True(summary.Case2_ComparativeCalled, "Case 2 must execute comparative validation");
            Assert.Equal(2, summary.Case2_OperationsTotal);
            Assert.Equal(ValidationDecision.Accepted, summary.Case2_FinalDecision);
        }
        else
        {
            Assert.Equal(ValidationDecision.Rejected, summary.Case2_Barrier3);
            Assert.Equal(RemoteValidationRequirement.BlockedByLocalRejection, summary.Case2_Requirement);
            Assert.Equal(ValidationDecision.Rejected, summary.Case2_FinalDecision);
        }

        // 3. Case 3 Assertions: Local Rejected -> comparative blocked & skipped
        Assert.Equal(ValidationDecision.Rejected, summary.Case3_Barrier3);
        Assert.Equal(RemoteValidationRequirement.BlockedByLocalRejection, summary.Case3_Requirement);
        Assert.False(summary.Case3_ComparativeCalled, "Case 3 must never execute comparative validation");
        Assert.Equal(1, summary.Case3_OperationsTotal);
        Assert.Equal(ValidationDecision.Rejected, summary.Case3_FinalDecision);

        // 4. Global Quota & Safety Assertions
        Assert.Equal(3, summary.TotalCases);
        Assert.Equal(1, summary.ActualComparativeCalls);
        Assert.Equal(2, summary.ComparativeCallsAvoided);
        Assert.Equal(4, summary.ActualGeminiOperations);
        Assert.False(summary.UnsafeSkipObserved, "Zero unsafe skips must be observed!");
        Assert.True(summary.ReadyForConditionalProductionPilot, "ReadyForConditionalProductionPilot must be true");

        // 5. Artifact Verification
        var baseDir = isolatedArtifactsRoot;
        Assert.True(File.Exists(Path.Combine(baseDir, "case_low_risk", "source_reference.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_low_risk", "routing_decision.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_low_risk", "local_validation.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_low_risk", "operation_telemetry.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_low_risk", "final_result.json")));
        Assert.False(File.Exists(Path.Combine(baseDir, "case_low_risk", "comparative_validation.json")), "Low risk must not have comparative_validation.json");

        Assert.True(File.Exists(Path.Combine(baseDir, "case_needs_review", "source_reference.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_needs_review", "routing_decision.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_needs_review", "local_validation.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_needs_review", "operation_telemetry.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_needs_review", "final_result.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_needs_review", "comparative_validation.json")), "NeedsReview must have comparative_validation.json");

        Assert.True(File.Exists(Path.Combine(baseDir, "case_rejected", "source_reference.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_rejected", "routing_decision.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_rejected", "local_validation.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_rejected", "operation_telemetry.json")));
        Assert.True(File.Exists(Path.Combine(baseDir, "case_rejected", "final_result.json")));
        Assert.False(File.Exists(Path.Combine(baseDir, "case_rejected", "comparative_validation.json")), "Rejected must not have comparative_validation.json");

        Assert.True(File.Exists(Path.Combine(baseDir, "live_conditional_routing_report.md")), "Markdown report must exist");

        _output.WriteLine("Phase 4D.1 live verification assertions all passed!");
    }
}
