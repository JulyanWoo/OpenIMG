using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OpenCvSharp;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase4C4CalibrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly OpenCvImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly OpenImgOptions _options;

    public Phase4C4CalibrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"OpenIMG_Phase4C4_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _options = new OpenImgOptions
        {
            MinStructuralSimilarity = 0.70,
            MinEdgeSimilarity = 0.65,
            EdgeMatchTolerancePixels = 3.0,
            MinSilhouetteSimilarity = 0.75,
            MaxAllowedGlobalColorDifference = 0.35,
            MaxAllowedNormalizedColorDistributionDifference = 0.30,
            MaxAllowedChangedAreaPercentage = 0.20,
            MaxAllowedLargestChangedRegionPercentage = 0.08,
            MaxAllowedProtectedAreaChangedPercentage = 0.05,
            MinImageRegistrationConfidence = 0.50,
            MaxAspectRatioDifference = 0.05
        };
        _validator = new OpenCvImageValidator(_options);
        _decisionEngine = new ValidationDecisionEngine(_options);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private Mat CreateBaseCabinetImage()
    {
        var mat = new Mat(500, 500, MatType.CV_8UC3, new Scalar(255, 255, 255));
        // Carcase
        Cv2.Rectangle(mat, new Rect(50, 50, 400, 400), new Scalar(140, 150, 160), -1);
        Cv2.Rectangle(mat, new Rect(50, 50, 400, 400), new Scalar(40, 40, 40), 4);
        // Left door
        Cv2.Rectangle(mat, new Rect(70, 70, 160, 360), new Scalar(180, 190, 200), -1);
        Cv2.Rectangle(mat, new Rect(70, 70, 160, 360), new Scalar(40, 40, 40), 4);
        // Right door
        Cv2.Rectangle(mat, new Rect(270, 70, 160, 360), new Scalar(180, 190, 200), -1);
        Cv2.Rectangle(mat, new Rect(270, 70, 160, 360), new Scalar(40, 40, 40), 4);
        // Handles
        Cv2.Circle(mat, new Point(210, 250), 6, new Scalar(20, 20, 20), -1);
        Cv2.Circle(mat, new Point(290, 250), 6, new Scalar(20, 20, 20), -1);
        return mat;
    }

    private FurnitureAnalysis CreateCabinetAnalysis()
    {
        return new FurnitureAnalysis
        {
            FurnitureType = "cabinet",
            GeometryDescription = "Two-door wall cabinet",
            Components = new List<FurnitureComponent>
            {
                new()
                {
                    Id = "left_door",
                    Type = "door",
                    Color = "white",
                    Material = "melamine",
                    IsStructural = true,
                    Importance = "critical",
                    Region = new ProtectedRegion { X = 0.14, Y = 0.14, Width = 0.32, Height = 0.72, RegionType = "door" }
                },
                new()
                {
                    Id = "right_door",
                    Type = "door",
                    Color = "white",
                    Material = "melamine",
                    IsStructural = true,
                    Importance = "critical",
                    Region = new ProtectedRegion { X = 0.54, Y = 0.14, Width = 0.32, Height = 0.72, RegionType = "door" }
                }
            },
            ProtectedRegions = new List<ProtectedRegion>()
        };
    }

    // CASE 1: Same component, strong sharpening -> Expected: no Critical physical-change evidence
    [Fact]
    public async Task Case1_StrongSharpening_NoCriticalPhysicalChangeEvidence()
    {
        var img1 = Path.Combine(_tempDir, "c1_orig.png");
        var img2 = Path.Combine(_tempDir, "c1_sharp.png");
        using var mat1 = CreateBaseCabinetImage();
        Cv2.ImWrite(img1, mat1);

        using var mat2 = new Mat();
        // Unsharp mask filter
        using var blurred = new Mat();
        Cv2.GaussianBlur(mat1, blurred, new Size(0, 0), 3.0);
        Cv2.AddWeighted(mat1, 1.8, blurred, -0.8, 0, mat2);
        Cv2.ImWrite(img2, mat2);

        var report = await _validator.ValidateAsync(img1, img2, CreateCabinetAnalysis(), _tempDir, "case1");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        // Verify no Critical physical change evidence
        var criticalPhysical = evidences.Where(e =>
            (e.Category == ValidationEvidenceCategory.Structural ||
             e.Category == ValidationEvidenceCategory.Component ||
             e.Category == ValidationEvidenceCategory.Geometry) &&
            e.Severity == ValidationSeverity.Critical && !e.Passed).ToList();

        Assert.Empty(criticalPhysical);
        Assert.NotEqual(ValidationDecision.Rejected, decision);
    }

    // CASE 2: Same component, contrast enhancement -> Expected: no Critical physical-change evidence
    [Fact]
    public async Task Case2_ContrastEnhancement_NoCriticalPhysicalChangeEvidence()
    {
        var img1 = Path.Combine(_tempDir, "c2_orig.png");
        var img2 = Path.Combine(_tempDir, "c2_contrast.png");
        using var mat1 = CreateBaseCabinetImage();
        Cv2.ImWrite(img1, mat1);

        using var mat2 = new Mat();
        mat1.ConvertTo(mat2, -1, 1.15, -15);
        Cv2.ImWrite(img2, mat2);

        var report = await _validator.ValidateAsync(img1, img2, CreateCabinetAnalysis(), _tempDir, "case2");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        var criticalPhysical = evidences.Where(e =>
            (e.Category == ValidationEvidenceCategory.Structural ||
             e.Category == ValidationEvidenceCategory.Component ||
             e.Category == ValidationEvidenceCategory.Geometry) &&
            e.Severity == ValidationSeverity.Critical && !e.Passed).ToList();

        Assert.Empty(criticalPhysical);
        Assert.NotEqual(ValidationDecision.Rejected, decision);
    }

    // CASE 3: Same component, exposure improvement -> Expected: no recoloring evidence
    [Fact]
    public async Task Case3_ExposureImprovement_NoRecoloringEvidence()
    {
        var img1 = Path.Combine(_tempDir, "c3_orig.png");
        var img2 = Path.Combine(_tempDir, "c3_bright.png");
        using var mat1 = CreateBaseCabinetImage();
        Cv2.ImWrite(img1, mat1);

        using var mat2 = new Mat();
        mat1.ConvertTo(mat2, -1, 1.0, 18); // slight brightening
        Cv2.ImWrite(img2, mat2);

        var report = await _validator.ValidateAsync(img1, img2, CreateCabinetAnalysis(), _tempDir, "case3");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        // Verify no recoloring evidence
        var recolorEvidence = evidences.Where(e =>
            e.Type == "ComponentColorIdentityChanged" ||
            (e.Category == ValidationEvidenceCategory.Color && e.Severity == ValidationSeverity.Critical && !e.Passed)).ToList();

        Assert.Empty(recolorEvidence);
    }

    // CASE 4: Same component, white-balance correction preserving color identity -> Expected: no Critical physical-change evidence
    [Fact]
    public async Task Case4_WhiteBalanceCorrection_NoCriticalPhysicalChangeEvidence()
    {
        var img1 = Path.Combine(_tempDir, "c4_orig.png");
        var img2 = Path.Combine(_tempDir, "c4_wb.png");
        using var mat1 = CreateBaseCabinetImage();
        Cv2.ImWrite(img1, mat1);

        using var mat2 = mat1.Clone();
        // Slight white balance adjustment (cool down slightly)
        Mat[] channels = Cv2.Split(mat2);
        Cv2.Add(channels[0], new Scalar(6), channels[0]); // Blue slightly up
        Cv2.Subtract(channels[2], new Scalar(4), channels[2]); // Red slightly down
        Cv2.Merge(channels, mat2);
        foreach (var ch in channels) ch.Dispose();
        Cv2.ImWrite(img2, mat2);

        var report = await _validator.ValidateAsync(img1, img2, CreateCabinetAnalysis(), _tempDir, "case4");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        var criticalPhysical = evidences.Where(e =>
            (e.Category == ValidationEvidenceCategory.Structural ||
             e.Category == ValidationEvidenceCategory.Component ||
             e.Category == ValidationEvidenceCategory.Geometry) &&
            e.Severity == ValidationSeverity.Critical && !e.Passed).ToList();

        Assert.Empty(criticalPhysical);
        Assert.NotEqual(ValidationDecision.Rejected, decision);
    }

    // CASE 5: New hardware added -> Expected: Critical structural evidence remains
    [Fact]
    public async Task Case5_NewHardwareAdded_CriticalStructuralEvidenceRemains()
    {
        var img1 = Path.Combine(_tempDir, "c5_orig.png");
        var img2 = Path.Combine(_tempDir, "c5_hw.png");
        using var mat1 = CreateBaseCabinetImage();
        Cv2.ImWrite(img1, mat1);

        using var mat2 = mat1.Clone();
        // Add a prominent unexpected new vertical pull handle in the middle of the left door
        Cv2.Rectangle(mat2, new Rect(145, 200, 16, 70), new Scalar(10, 10, 10), -1);
        Cv2.ImWrite(img2, mat2);

        var report = await _validator.ValidateAsync(img1, img2, CreateCabinetAnalysis(), _tempDir, "case5");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.Contains(evidences, e =>
            (e.Category == ValidationEvidenceCategory.Structural ||
             e.Category == ValidationEvidenceCategory.Component ||
             e.Category == ValidationEvidenceCategory.Geometry) &&
            e.Severity == ValidationSeverity.Critical && !e.Passed);
    }

    // CASE 6: Panel removed -> Expected: Critical structural evidence remains
    [Fact]
    public async Task Case6_PanelRemoved_CriticalStructuralEvidenceRemains()
    {
        var img1 = Path.Combine(_tempDir, "c6_orig.png");
        var img2 = Path.Combine(_tempDir, "c6_panel_removed.png");
        using var mat1 = CreateBaseCabinetImage();
        Cv2.ImWrite(img1, mat1);

        using var mat2 = mat1.Clone();
        // Erase right door panel boundary and content entirely
        Cv2.Rectangle(mat2, new Rect(260, 60, 180, 380), new Scalar(255, 255, 255), -1);
        Cv2.ImWrite(img2, mat2);

        var report = await _validator.ValidateAsync(img1, img2, CreateCabinetAnalysis(), _tempDir, "case6");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.Contains(evidences, e =>
            (e.Category == ValidationEvidenceCategory.Structural ||
             e.Category == ValidationEvidenceCategory.Component ||
             e.Category == ValidationEvidenceCategory.Geometry) &&
            e.Severity == ValidationSeverity.Critical && !e.Passed);
    }

    // CASE 7: New interior rectangular structure -> Expected: Critical structural evidence remains
    [Fact]
    public async Task Case7_NewInteriorRectangularStructure_CriticalStructuralEvidenceRemains()
    {
        var img1 = Path.Combine(_tempDir, "c7_orig.png");
        var img2 = Path.Combine(_tempDir, "c7_rect.png");
        using var mat1 = CreateBaseCabinetImage();
        Cv2.ImWrite(img1, mat1);

        using var mat2 = mat1.Clone();
        // Draw an interior rectangular cutout / sub-panel on left door
        Cv2.Rectangle(mat2, new Rect(100, 150, 80, 120), new Scalar(30, 30, 30), -1);
        Cv2.ImWrite(img2, mat2);

        var report = await _validator.ValidateAsync(img1, img2, CreateCabinetAnalysis(), _tempDir, "case7");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.Contains(evidences, e =>
            (e.Category == ValidationEvidenceCategory.Structural ||
             e.Category == ValidationEvidenceCategory.Component ||
             e.Category == ValidationEvidenceCategory.Geometry) &&
            e.Severity == ValidationSeverity.Critical && !e.Passed);
    }

    // CASE 8: Component recolored to another hue family -> Expected: ComponentColorIdentityChanged
    [Fact]
    public async Task Case8_ComponentRecoloredToAnotherHueFamily_EmitsComponentColorIdentityChanged()
    {
        var img1 = Path.Combine(_tempDir, "c8_orig.png");
        var img2 = Path.Combine(_tempDir, "c8_recolor.png");
        using var mat1 = CreateBaseCabinetImage();
        Cv2.ImWrite(img1, mat1);

        using var mat2 = mat1.Clone();
        // Recolor left door completely to strong bright cyan-blue
        Cv2.Rectangle(mat2, new Rect(72, 72, 156, 356), new Scalar(220, 140, 20), -1);
        Cv2.ImWrite(img2, mat2);

        var report = await _validator.ValidateAsync(img1, img2, CreateCabinetAnalysis(), _tempDir, "case8");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.Contains(evidences, e =>
            (e.Type == "ComponentColorIdentityChanged" || e.Category == ValidationEvidenceCategory.Color) &&
            e.Severity == ValidationSeverity.Critical && !e.Passed);
    }

    // CASE 9: Small micro-region with mostly edge-aligned changes -> Expected: Warning/Info, not Critical
    [Fact]
    public async Task Case9_MicroRegionMostlyEdgeAligned_WarningOrInfoNotCritical()
    {
        var img1 = Path.Combine(_tempDir, "c9_orig.png");
        var img2 = Path.Combine(_tempDir, "c9_micro_edge.png");
        using var mat1 = CreateBaseCabinetImage();
        // Add a micro decorative inset at (100, 100, 40, 40) inside left door
        Cv2.Rectangle(mat1, new Rect(100, 100, 40, 40), new Scalar(40, 40, 40), -1);
        Cv2.ImWrite(img1, mat1);

        using var mat2 = mat1.Clone();
        // Sharpen the micro-region (photometric edge enhancement)
        using (var sub1 = new Mat(mat1, new Rect(90, 90, 60, 60)))
        using (var sub2 = new Mat(mat2, new Rect(90, 90, 60, 60)))
        using (var blurred = new Mat())
        {
            Cv2.GaussianBlur(sub1, blurred, new Size(0, 0), 2.0);
            Cv2.AddWeighted(sub1, 1.8, blurred, -0.8, 0, sub2);
        }
        Cv2.ImWrite(img2, mat2);

        var microAnalysis = CreateCabinetAnalysis();
        microAnalysis.Components.Add(new FurnitureComponent
        {
            Id = "micro_inset",
            Type = "panel_insert",
            IsStructural = true,
            Importance = "critical",
            Region = new ProtectedRegion { X = 100.0 / 500, Y = 100.0 / 500, Width = 40.0 / 500, Height = 40.0 / 500, RegionType = "panel" }
        });

        var report = await _validator.ValidateAsync(img1, img2, microAnalysis, _tempDir, "case9");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        // Should not have Critical component change solely from edge-aligned pixels
        var compCritical = evidences.Where(e =>
            e.Region == "micro_inset" &&
            e.Severity == ValidationSeverity.Critical && !e.Passed).ToList();

        Assert.Empty(compCritical);
        Assert.NotEqual(ValidationDecision.Rejected, decision);
    }

    // CASE 10: Small micro-region with coherent interior change -> Expected: Critical or NeedsReview depending on confidence
    [Fact]
    public async Task Case10_MicroRegionCoherentInteriorChange_CriticalOrNeedsReview()
    {
        var img1 = Path.Combine(_tempDir, "c10_orig.png");
        var img2 = Path.Combine(_tempDir, "c10_micro_interior.png");
        using var mat1 = CreateBaseCabinetImage();
        // Add a micro component at (100, 100, 40, 40)
        Cv2.Rectangle(mat1, new Rect(100, 100, 40, 40), new Scalar(40, 40, 40), -1);
        Cv2.ImWrite(img1, mat1);

        using var mat2 = mat1.Clone();
        // Modify the interior of the micro-region with a coherent block (20x20 = 400px > 20px, 25% of region)
        Cv2.Rectangle(mat2, new Rect(110, 110, 20, 20), new Scalar(220, 220, 220), -1);
        Cv2.ImWrite(img2, mat2);

        var microAnalysis = CreateCabinetAnalysis();
        microAnalysis.Components.Add(new FurnitureComponent
        {
            Id = "micro_inset",
            Type = "panel_insert",
            IsStructural = true,
            Importance = "critical",
            Region = new ProtectedRegion { X = 100.0 / 500, Y = 100.0 / 500, Width = 40.0 / 500, Height = 40.0 / 500, RegionType = "panel" }
        });

        var report = await _validator.ValidateAsync(img1, img2, microAnalysis, _tempDir, "case10");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        // Coherent interior modification must NOT be excused
        Assert.True(decision == ValidationDecision.Rejected || decision == ValidationDecision.NeedsReview);
        var interiorEvidence = evidences.Where(e =>
            (e.Type == "InteriorComponentChange" || e.Type == "ComponentStructureAdded") &&
            !e.Passed).ToList();

        Assert.NotEmpty(interiorEvidence);
    }
}
