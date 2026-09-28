using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using OpenCvSharp;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.ImageProcessing;

var repoRoot = @"d:\IdeaProjects\PERSONAL\OpenIMG";
var options = new OpenImgOptions
{
    RestorationProfile = "HighQualityConservative",
    StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict,
    PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong,
    SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly,
    ComparativeValidationMode = ComparativeValidationMode.Conditional
};

var validator = new OpenCvImageValidator(options);
var adapter = new LocalToFurnitureAnalysisAdapter();
var decisionEngine = new ValidationDecisionEngine(options);

foreach (var calId in new[] { "CAL01", "CAL06" })
{
    var pilotDir = Path.Combine(repoRoot, "calibration", "phase4f2-general-authority-pilot", calId);
    var srcRefPath = Path.Combine(pilotDir, "source_reference.json");
    var localAnalysisPath = Path.Combine(pilotDir, "local_analysis.json");
    var candidatePath = Path.Combine(pilotDir, "generated_candidate.png");

    var srcRefJson = File.ReadAllText(srcRefPath);
    using var srcRefDoc = JsonDocument.Parse(srcRefJson);
    var sourcePath = srcRefDoc.RootElement.GetProperty("SourcePath").GetString()!;

    var localAnalysisJson = File.ReadAllText(localAnalysisPath);
    var contract = JsonSerializer.Deserialize<LocalFurnitureContract>(localAnalysisJson)!;
    var analysis = adapter.Adapt(contract);

    var report = await validator.ValidateAsync(sourcePath, candidatePath, analysis, "", calId);
    var decision = decisionEngine.EvaluateLocalReport(report, out var evidences, out var explanation);

    Console.WriteLine($"=== {calId} ===");
    Console.WriteLine($"Decision: {decision}");
    Console.WriteLine($"Registration: {report.RegistrationModel}, Conf={report.RegistrationConfidence:F3}");
    Console.WriteLine($"UnexpectedEdgeRatio: {report.UnexpectedEdgeRatio:F3}, Pixels={report.UnexpectedEdgePixelCount}");
    Console.WriteLine($"Additions Count: {report.UnsupportedAdditions.Count}");
    foreach (var a in report.UnsupportedAdditions)
    {
        Console.WriteLine($"  Addition: {a.AdditionId}, Scale={a.Scale}, Area={a.CoherentEdgePixels}, Reg=[{a.Region.X:F2},{a.Region.Y:F2},{a.Region.Width:F2},{a.Region.Height:F2}], Violation={a.IsViolation}, Sev={a.Severity}");
    }
    Console.WriteLine($"NegativeSpaceViolations Count: {report.NegativeSpaceViolations.Count}");
    foreach (var v in report.NegativeSpaceViolations)
    {
        Console.WriteLine($"  NegSpaceViol: {v.ViolationId}, Reg={v.NegativeSpaceRegionId}, Pixels={v.UnexpectedEdgePixels}, Sev={v.Severity}");
    }
    Console.WriteLine($"PrimaryReasons: {string.Join(" | ", explanation.PrimaryDecisionReasons)}");
    Console.WriteLine($"Warnings: {string.Join(" | ", explanation.SupportingWarnings)}");
    Console.WriteLine();
}
