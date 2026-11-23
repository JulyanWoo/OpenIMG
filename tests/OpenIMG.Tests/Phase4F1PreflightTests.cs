using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.Analysis;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;
using Xunit.Abstractions;

namespace OpenIMG.Tests;

[Collection("Phase4Integration")]
[Trait("Category", TestCategories.Calibration)]
public class Phase4F1PreflightTests
{
    private readonly ITestOutputHelper _output;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public Phase4F1PreflightTests(ITestOutputHelper output)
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
    public void Check_CAL08_Color_Diagnostics()
    {
        var cal08Path = @"E:\IMAGENES TEST\20170531_163618.jpg";
        if (!File.Exists(cal08Path)) return;
        using var img = OpenCvSharp.Cv2.ImRead(cal08Path);

        var boxes = new[]
        {
            ("lower_fallback", new NormalizedRectangle(0.30, 0.65, 0.40, 0.18)),
            ("lower_absence", new NormalizedRectangle(0.25, 0.89, 0.50, 0.09)),
            ("upper_scene", new NormalizedRectangle(0.25, 0.02, 0.50, 0.12))
        };

        foreach (var (name, box) in boxes)
        {
            var x = Math.Clamp((int)(box.X * img.Width), 0, img.Width - 1);
            var y = Math.Clamp((int)(box.Y * img.Height), 0, img.Height - 1);
            var w = Math.Clamp((int)(box.Width * img.Width), 1, img.Width - x);
            var h = Math.Clamp((int)(box.Height * img.Height), 1, img.Height - y);

            using var crop = new OpenCvSharp.Mat(img, new OpenCvSharp.Rect(x, y, w, h));
            using var labMat = new OpenCvSharp.Mat();
            OpenCvSharp.Cv2.CvtColor(crop, labMat, OpenCvSharp.ColorConversionCodes.BGR2Lab);

            var points = new System.Collections.Generic.List<(double L, double A, double B)>();
            var rows = labMat.Rows;
            var cols = labMat.Cols;
            for (var py = 0; py < rows; py += 3)
            {
                for (var px = 0; px < cols; px += 3)
                {
                    var vec = labMat.At<OpenCvSharp.Vec3b>(py, px);
                    var lVal = vec.Item0 * 100.0 / 255.0;
                    var aVal = vec.Item1 - 128.0;
                    var bVal = vec.Item2 - 128.0;
                    if (lVal < 25.0 || lVal > 245.0) continue;
                    points.Add((lVal, aVal, bVal));
                }
            }

            if (points.Count < 20) continue;
            points.Sort((p1, p2) => p1.L.CompareTo(p2.L));
            var trimCount = (int)(points.Count * 0.10);
            var trimmed = points.GetRange(trimCount, points.Count - 2 * trimCount);

            var avgL = System.Linq.Enumerable.Average(trimmed, p => p.L);
            var avgA = System.Linq.Enumerable.Average(trimmed, p => p.A);
            var avgB = System.Linq.Enumerable.Average(trimmed, p => p.B);
            var chroma = Math.Sqrt(avgA * avgA + avgB * avgB);
            var hueDeg = (Math.Atan2(avgB, avgA) * (180.0 / Math.PI) + 360.0) % 360.0;

            _output.WriteLine($"CAL08 {name} [{box.X:F2},{box.Y:F2},{box.Width:F2},{box.Height:F2}]: L*={avgL:F2}, a*={avgA:F2}, b*={avgB:F2}, Chroma={chroma:F2}, Hue={hueDeg:F1}°");
        }
    }

    [Fact]
    public async Task Phase4F1_ExecutePreflight_AndVerifyGate()
    {
        var repoRoot = FindRepoRoot();
        var options = new OpenImgOptions
        {
            LocalAnalysisMode = LocalAnalysisMode.Preferred,
            ModelsDirectory = Path.Combine(repoRoot, "models"),
            OnnxIntraOpThreads = 2,
            OnnxInterOpThreads = 1,
            LocalAnalysisMaxDimension = 1280,
            RestorationProfile = "HighQualityConservative",
            StructuralFidelityProfile = StructuralFidelityProfile.VeryStrict,
            PhotographicEnhancementProfile = PhotographicEnhancementProfile.Strong,
            SceneCleanupMode = SceneCleanupMode.SafeTemporaryOnly,
            ComparativeValidationMode = ComparativeValidationMode.Conditional
        };

        var optionsWrapper = Options.Create(options);

        using var detector = new OnnxObjectDetector(optionsWrapper, NullLogger<OnnxObjectDetector>.Instance);
        var structDetector = new OpenCvStructuralRegionDetector();
        var colorAnalyzer = new OpenCvColorRegionAnalyzer();
        var hardwareDetector = new OpenCvHardwareCandidateDetector();
        var contractBuilder = new LocalFurnitureContractBuilder();
        var absenceDetector = new OpenCvProtectedAbsenceDetector();
        var sceneDetailDetector = new OpenCvPersistentSceneDetailDetector();

        var localEngine = new LocalAnalysisEngine(
            detector,
            structDetector,
            colorAnalyzer,
            hardwareDetector,
            contractBuilder,
            optionsWrapper,
            NullLogger<LocalAnalysisEngine>.Instance,
            absenceDetector,
            sceneDetailDetector);

        var adapter = new LocalToFurnitureAnalysisAdapter();
        var compactor = new LocalPromptCompactor();
        var preflightService = new Phase4F1PreflightService(
            localEngine,
            adapter,
            compactor,
            options,
            NullLogger<Phase4F1PreflightService>.Instance);

        var preflightDir = Path.Combine(TestArtifactWorkspace.Create("phase4f1-preflight"), "preflight");
        var preflightResult = await preflightService.ExecutePreflightAsync(repoRoot, artifactOutputDirectory: preflightDir);

        _output.WriteLine($"Preflight ReadyForTargetedLiveRerun: {preflightResult.ReadyForTargetedLiveRerun}");
        foreach (var (id, note) in preflightResult.AuditNotes)
        {
            _output.WriteLine($"  {id}: Status={preflightResult.ItemGateStatus[id]} | Note={note}");
        }

        Assert.True(File.Exists(Path.Combine(preflightDir, "pre_live_gate_status.json")));
        Assert.True(File.Exists(Path.Combine(preflightDir, "CAL02_contract.json")));
        Assert.True(File.Exists(Path.Combine(preflightDir, "CAL04_contract.json")));
        Assert.True(File.Exists(Path.Combine(preflightDir, "CAL05_contract.json")));
        Assert.True(File.Exists(Path.Combine(preflightDir, "CAL07_contract.json")));
        Assert.True(File.Exists(Path.Combine(preflightDir, "CAL08_contract.json")));
        Assert.True(File.Exists(Path.Combine(preflightDir, "CAL02_contract_authority.json")));
        Assert.True(File.Exists(Path.Combine(preflightDir, "CAL04_contract_authority.json")));
        Assert.True(File.Exists(Path.Combine(preflightDir, "CAL05_contract_authority.json")));
        Assert.True(File.Exists(Path.Combine(preflightDir, "CAL07_contract_authority.json")));
        Assert.True(File.Exists(Path.Combine(preflightDir, "CAL08_contract_authority.json")));

        Assert.True(preflightResult.ReadyForTargetedLiveRerun, "Pre-live gate must pass for all 5 target cases.");
    }
}
