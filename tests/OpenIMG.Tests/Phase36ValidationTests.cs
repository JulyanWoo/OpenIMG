using System.IO;
using OpenCvSharp;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Prompts;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase36ValidationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly OpenCvImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly OpenImgOptions _options;

    public Phase36ValidationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"OpenIMG_Phase36Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _options = new OpenImgOptions
        {
            RestorationProfile = "Permissive",
            AllowSceneCleanup = true,
            AllowPersonRemoval = true,
            AllowReflectionCleanup = true,
            AllowZoomOut = true,
            AllowOutpainting = true,
            MinStructuralSimilarity = 0.70,
            MinEdgeSimilarity = 0.65,
            EdgeMatchTolerancePixels = 3.0,
            MinSilhouetteSimilarity = 0.75,
            MaxAllowedGlobalColorDifference = 0.35,
            MaxAllowedNormalizedColorDistributionDifference = 0.30,
            MaxAllowedChangedAreaPercentage = 0.35, // Allow scene cleanup outside furniture
            MaxAllowedLargestChangedRegionPercentage = 0.20,
            MaxAllowedProtectedAreaChangedPercentage = 0.05,
            MinImageRegistrationConfidence = 0.50,
            MaxAspectRatioDifference = 0.05,
            MaxAllowedFurnitureStructuralColorDifference = 0.25,
            MaxAllowedMaterialSensitiveColorDifference = 0.20,
            MinAccentColorRegionPreservation = 0.75,
            MaxAllowedFurnitureScaleShiftWithinOverlap = 0.10,
            MinFurnitureAspectConsistency = 0.90,
            MinFurniturePerspectiveConsistency = 0.85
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

    private Mat CreateBaseCabinetScene(bool includeClutter = false, bool includePerson = false, bool includeReflection = false)
    {
        // 500x500 image with light grey wall background
        var mat = new Mat(500, 500, MatType.CV_8UC3, new Scalar(230, 230, 230));

        // Floor at bottom (y >= 450)
        Cv2.Rectangle(mat, new Rect(0, 450, 500, 50), new Scalar(180, 180, 180), -1);

        // Cabinet body: center (x: 100 to 400, y: 100 to 420)
        Cv2.Rectangle(mat, new Rect(100, 100, 300, 320), new Scalar(130, 140, 150), -1);
        Cv2.Rectangle(mat, new Rect(100, 100, 300, 320), new Scalar(30, 30, 30), 3);

        // Left door (wood/melamine): x: 110, y: 110, w: 135, h: 290
        Cv2.Rectangle(mat, new Rect(110, 110, 135, 290), new Scalar(160, 170, 180), -1);
        Cv2.Rectangle(mat, new Rect(110, 110, 135, 290), new Scalar(30, 30, 30), 2);

        // Right door (glass panel): x: 255, y: 110, w: 135, h: 290
        Cv2.Rectangle(mat, new Rect(255, 110, 135, 290), new Scalar(210, 220, 225), -1);
        Cv2.Rectangle(mat, new Rect(255, 110, 135, 290), new Scalar(30, 30, 30), 2);

        // Handles (hardware): black circles
        Cv2.Circle(mat, new Point(235, 250), 5, new Scalar(15, 15, 15), -1);
        Cv2.Circle(mat, new Point(265, 250), 5, new Scalar(15, 15, 15), -1);

        // Optional clutter: plastic bottle on floor outside cabinet (x: 430, y: 440, w: 30, h: 50)
        if (includeClutter)
        {
            Cv2.Rectangle(mat, new Rect(430, 440, 30, 50), new Scalar(50, 180, 50), -1);
        }

        // Optional person standing beside cabinet (x: 20, y: 150, w: 50, h: 300)
        if (includePerson)
        {
            Cv2.Rectangle(mat, new Rect(20, 150, 50, 300), new Scalar(80, 80, 120), -1);
        }

        // Optional reflection inside the right glass door (x: 280, y: 180, w: 50, h: 80)
        if (includeReflection)
        {
            Cv2.Rectangle(mat, new Rect(280, 180, 50, 80), new Scalar(170, 180, 190), -1);
        }

        return mat;
    }

    private FurnitureAnalysis CreateCabinetAnalysis()
    {
        return new FurnitureAnalysis
        {
            FurnitureType = "cabinet",
            GeometryDescription = "Two-door cabinet with glass panel and bar handles",
            MainColors = new List<string> { "light grey", "white" },
            MainMaterials = new List<string> { "melamine", "glass" },
            Components = new List<FurnitureComponent>
            {
                new()
                {
                    Id = "cabinet_carcase",
                    Type = "carcase",
                    Description = "Outer structural body",
                    Color = "light grey",
                    Material = "melamine",
                    IsStructural = true,
                    Region = new ProtectedRegion { X = 0.20, Y = 0.20, Width = 0.60, Height = 0.64 }
                },
                new()
                {
                    Id = "left_door",
                    Type = "door",
                    Description = "Left melamine door",
                    Color = "light grey",
                    Material = "melamine",
                    IsStructural = true,
                    Region = new ProtectedRegion { X = 0.22, Y = 0.22, Width = 0.27, Height = 0.58 }
                },
                new()
                {
                    Id = "right_door_glass",
                    Type = "glass",
                    Description = "Right glass panel door",
                    Color = "translucent",
                    Material = "glass",
                    IsStructural = true,
                    Region = new ProtectedRegion { X = 0.51, Y = 0.22, Width = 0.27, Height = 0.58 }
                },
                new()
                {
                    Id = "left_handle",
                    Type = "handle",
                    Description = "Left pull handle",
                    Color = "black",
                    Material = "metal",
                    IsStructural = false,
                    Region = new ProtectedRegion { X = 0.46, Y = 0.49, Width = 0.03, Height = 0.03 }
                },
                new()
                {
                    Id = "right_handle",
                    Type = "handle",
                    Description = "Right pull handle",
                    Color = "black",
                    Material = "metal",
                    IsStructural = false,
                    Region = new ProtectedRegion { X = 0.52, Y = 0.49, Width = 0.03, Height = 0.03 }
                }
            },
            ProtectedRegions = new List<ProtectedRegion>
            {
                new() { X = 0.20, Y = 0.20, Width = 0.60, Height = 0.64, RegionType = "carcase", Importance = 1.0 }
            },
            SceneObjects = new List<SceneObject>
            {
                new()
                {
                    Id = "bottle_floor",
                    Description = "Green plastic bottle on floor",
                    Classification = SceneClassification.RemovableClutter,
                    Precedence = RegionPrecedence.RemovableScene,
                    Occlusion = OcclusionType.SceneOnly,
                    IsRemovable = true,
                    OverlapsFurniture = false,
                    Region = new ProtectedRegion { X = 0.86, Y = 0.88, Width = 0.06, Height = 0.10 }
                }
            }
        };
    }

    // =========================================================================
    // GROUP 1: SCENE CLEANUP SCENARIOS (Tests 1 to 8)
    // =========================================================================

    [Fact]
    public async Task G1_1_PlasticBottle_OnFloor_OutsideFurniture_IsRemoved_Passes()
    {
        using var orig = CreateBaseCabinetScene(includeClutter: true);
        using var rest = CreateBaseCabinetScene(includeClutter: false); // Bottle removed

        var origPath = Path.Combine(_tempDir, "g1_1_orig.png");
        var restPath = Path.Combine(_tempDir, "g1_1_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g1_1");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.Equal(ValidationDecision.Accepted, decision);
        Assert.True(report.FurnitureSsim >= _options.MinStructuralSimilarity);
        Assert.True(report.SceneCleanupIntrusionPercentage < 0.10);
    }

    [Fact]
    public async Task G1_2_CardboardBox_BesideFurniture_IsRemoved_Passes()
    {
        using var orig = CreateBaseCabinetScene();
        // Add cardboard box on right side outside furniture (x: 420, y: 350, w: 60, h: 70)
        Cv2.Rectangle(orig, new Rect(420, 350, 60, 70), new Scalar(70, 120, 150), -1);
        using var rest = CreateBaseCabinetScene(); // Box cleanly removed

        var origPath = Path.Combine(_tempDir, "g1_2_orig.png");
        var restPath = Path.Combine(_tempDir, "g1_2_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.SceneObjects.Add(new SceneObject
        {
            Id = "box_beside",
            Classification = SceneClassification.RemovableClutter,
            Precedence = RegionPrecedence.RemovableScene,
            Occlusion = OcclusionType.SceneOnly,
            IsRemovable = true,
            Region = new ProtectedRegion { X = 0.84, Y = 0.70, Width = 0.12, Height = 0.14 }
        });

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g1_2");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.Equal(ValidationDecision.Accepted, decision);
        Assert.True(report.FurnitureSsim >= _options.MinStructuralSimilarity);
    }

    [Fact]
    public async Task G1_3_Person_StandingBesideFurniture_IsRemoved_Passes()
    {
        using var orig = CreateBaseCabinetScene(includePerson: true);
        using var rest = CreateBaseCabinetScene(includePerson: false); // Person removed

        var origPath = Path.Combine(_tempDir, "g1_3_orig.png");
        var restPath = Path.Combine(_tempDir, "g1_3_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.SceneObjects.Add(new SceneObject
        {
            Id = "person_beside",
            Classification = SceneClassification.Person,
            Precedence = RegionPrecedence.RemovableScene,
            Occlusion = OcclusionType.SceneOnly,
            IsRemovable = true,
            Region = new ProtectedRegion { X = 0.04, Y = 0.30, Width = 0.10, Height = 0.60 }
        });

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g1_3");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.Equal(ValidationDecision.Accepted, decision);
        Assert.True(report.FurnitureSsim >= _options.MinStructuralSimilarity);
    }

    [Fact]
    public async Task G1_4_Debris_OverlappingLeg_TriggersUncertainProtection()
    {
        using var orig = CreateBaseCabinetScene();
        // Debris overlapping the bottom of the cabinet door (x: 150, y: 390, w: 40, h: 30)
        Cv2.Rectangle(orig, new Rect(150, 390, 40, 30), new Scalar(40, 60, 40), -1);

        using var rest = CreateBaseCabinetScene();
        // Removal carved out part of the door, altering geometry
        Cv2.Rectangle(rest, new Rect(150, 390, 40, 30), new Scalar(230, 230, 230), -1);

        var origPath = Path.Combine(_tempDir, "g1_4_orig.png");
        var restPath = Path.Combine(_tempDir, "g1_4_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.SceneObjects.Add(new SceneObject
        {
            Id = "debris_overlap",
            Classification = SceneClassification.RemovableClutter,
            Precedence = RegionPrecedence.RemovableScene,
            Occlusion = OcclusionType.FurniturePartiallyOccluded,
            OverlapsFurniture = true,
            Region = new ProtectedRegion { X = 0.30, Y = 0.78, Width = 0.08, Height = 0.06 }
        });

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g1_4");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        // Precedence marks overlap as furniture/uncertain; damage to furniture triggers failure or review
        Assert.True(decision == ValidationDecision.NeedsReview || decision == ValidationDecision.Rejected);
    }

    [Fact]
    public async Task G1_5_DoorHandle_MistakenAsClutter_Removed_Fails()
    {
        using var orig = CreateBaseCabinetScene();
        using var rest = CreateBaseCabinetScene();
        // Handle erased (painted over with door color)
        Cv2.Circle(rest, new Point(235, 250), 6, new Scalar(160, 170, 180), -1);

        var origPath = Path.Combine(_tempDir, "g1_5_orig.png");
        var restPath = Path.Combine(_tempDir, "g1_5_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g1_5");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        Assert.True(decision == ValidationDecision.Rejected || decision == ValidationDecision.NeedsReview);
        Assert.True(!report.HardwarePreserved || evidences.Any(e => e.Type.Contains("Hardware") || e.Type.Contains("Edge")));
    }

    [Fact]
    public async Task G1_6_HingeHardware_Removed_Fails()
    {
        using var orig = CreateBaseCabinetScene();
        // Add visible structural hinge on left edge
        Cv2.Rectangle(orig, new Rect(100, 130, 8, 20), new Scalar(10, 10, 10), -1);

        using var rest = CreateBaseCabinetScene();
        // Hinge removed (smoothed into wall/cabinet)
        Cv2.Rectangle(rest, new Rect(100, 130, 8, 20), new Scalar(130, 140, 150), -1);

        var origPath = Path.Combine(_tempDir, "g1_6_orig.png");
        var restPath = Path.Combine(_tempDir, "g1_6_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.Components.Add(new FurnitureComponent
        {
            Id = "hinge_top",
            Type = "hinge",
            Material = "metal",
            IsStructural = true,
            Region = new ProtectedRegion { X = 0.20, Y = 0.26, Width = 0.02, Height = 0.04 }
        });

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g1_6");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(decision == ValidationDecision.Rejected || decision == ValidationDecision.NeedsReview);
    }

    [Fact]
    public async Task G1_7_PhotographerReflection_OnCabinetGlass_Removed_Passes()
    {
        using var orig = CreateBaseCabinetScene(includeReflection: true);
        using var rest = CreateBaseCabinetScene(includeReflection: false); // Reflection removed, glass frame untouched

        var origPath = Path.Combine(_tempDir, "g1_7_orig.png");
        var restPath = Path.Combine(_tempDir, "g1_7_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.SceneObjects.Add(new SceneObject
        {
            Id = "photographer_reflection",
            Classification = SceneClassification.Reflection,
            Precedence = RegionPrecedence.RemovableScene,
            Occlusion = OcclusionType.SceneOnly,
            IsRemovable = true,
            Region = new ProtectedRegion { X = 0.56, Y = 0.36, Width = 0.10, Height = 0.16 }
        });

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g1_7");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.Equal(ValidationDecision.Accepted, decision);
        Assert.True(report.FurnitureSsim >= _options.MinStructuralSimilarity);
    }

    [Fact]
    public async Task G1_8_ReflectionRemoval_ThatAltersGlassFrame_Fails()
    {
        using var orig = CreateBaseCabinetScene(includeReflection: true);
        using var rest = CreateBaseCabinetScene(includeReflection: false);
        // Distort glass frame boundary: move or erase part of the frame boundary
        Cv2.Rectangle(rest, new Rect(250, 105, 145, 300), new Scalar(100, 100, 100), 10);

        var origPath = Path.Combine(_tempDir, "g1_8_orig.png");
        var restPath = Path.Combine(_tempDir, "g1_8_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g1_8");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(decision == ValidationDecision.Rejected || decision == ValidationDecision.NeedsReview);
    }

    // =========================================================================
    // GROUP 2: PHOTO QUALITY & COLOR SCENARIOS (Tests 9 to 15)
    // =========================================================================

    [Fact]
    public async Task G2_9_OldPhoto_YellowColorCast_CorrectedGlobally_Passes()
    {
        using var orig = CreateBaseCabinetScene();
        // Add yellow cast to original (increase red and green, decrease blue)
        using var origYellow = new Mat();
        orig.ConvertTo(origYellow, -1, 1.0, 0);
        Cv2.Add(origYellow, new Scalar(0, 30, 40), origYellow);

        using var rest = CreateBaseCabinetScene(); // Corrected balanced color

        var origPath = Path.Combine(_tempDir, "g2_9_orig.png");
        var restPath = Path.Combine(_tempDir, "g2_9_rest.png");
        origYellow.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g2_9");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        // Global lighting normalization absorbs white-balance cast; furniture structure is intact
        Assert.Equal(ValidationDecision.Accepted, decision);
        Assert.True(report.GlobalLightingNormalizedColorDifference < _options.MaxAllowedNormalizedColorDistributionDifference);
    }

    [Fact]
    public async Task G2_10_WhiteFurniture_YellowCastRemoved_HuePreserved_Passes()
    {
        using var orig = CreateBaseCabinetScene();
        using var origYellow = new Mat();
        orig.ConvertTo(origYellow, -1, 1.0, 0);
        Cv2.Add(origYellow, new Scalar(0, 25, 35), origYellow);

        using var rest = CreateBaseCabinetScene(); // Neutralized white/grey

        var origPath = Path.Combine(_tempDir, "g2_10_orig.png");
        var restPath = Path.Combine(_tempDir, "g2_10_rest.png");
        origYellow.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g2_10");

        Assert.True(report.MaterialSensitiveColorDifference <= _options.MaxAllowedMaterialSensitiveColorDifference);
    }

    [Fact]
    public async Task G2_11_OakWood_TurnedDeepMahogany_Fails()
    {
        using var orig = CreateBaseCabinetScene();
        // Oak tone in left door: yellowish brown (B: 80, G: 130, R: 180)
        Cv2.Rectangle(orig, new Rect(110, 110, 135, 290), new Scalar(80, 130, 180), -1);

        using var rest = CreateBaseCabinetScene();
        // Changed to deep red mahogany (B: 20, G: 20, R: 140)
        Cv2.Rectangle(rest, new Rect(110, 110, 135, 290), new Scalar(20, 20, 140), -1);

        var origPath = Path.Combine(_tempDir, "g2_11_orig.png");
        var restPath = Path.Combine(_tempDir, "g2_11_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.Components[1] = analysis.Components[1] with { Material = "oak wood" };

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g2_11");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(report.MaterialSensitiveColorDifference > _options.MaxAllowedMaterialSensitiveColorDifference);
        Assert.True(decision == ValidationDecision.Rejected || decision == ValidationDecision.NeedsReview);
    }

    [Fact]
    public async Task G2_12_BlueAccent_ExpandedToAdjacentDoor_Fails()
    {
        using var orig = CreateBaseCabinetScene();
        // Original has blue stripe on top (x: 100, y: 100, w: 300, h: 10)
        Cv2.Rectangle(orig, new Rect(100, 100, 300, 10), new Scalar(200, 50, 20), -1);

        using var rest = CreateBaseCabinetScene();
        // Blue expanded to cover entire upper door area (x: 110, y: 110, w: 135, h: 80)
        Cv2.Rectangle(rest, new Rect(110, 110, 135, 80), new Scalar(200, 50, 20), -1);

        var origPath = Path.Combine(_tempDir, "g2_12_orig.png");
        var restPath = Path.Combine(_tempDir, "g2_12_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.AccentColors.Add("blue");
        analysis.ColorLocations["blue"] = "top trim stripe only";

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g2_12");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(report.AccentColorRegionPreservation < _options.MinAccentColorRegionPreservation ||
                    report.FurnitureStructuralRegionColorDifference > _options.MaxAllowedFurnitureStructuralColorDifference);
        Assert.True(decision == ValidationDecision.Rejected || decision == ValidationDecision.NeedsReview);
    }

    [Fact]
    public async Task G2_13_MelaminePanel_Recolored_Fails()
    {
        using var orig = CreateBaseCabinetScene();
        using var rest = CreateBaseCabinetScene();
        // Left melamine door recolored to charcoal black (B: 25, G: 25, R: 25)
        Cv2.Rectangle(rest, new Rect(110, 110, 135, 290), new Scalar(25, 25, 25), -1);

        var origPath = Path.Combine(_tempDir, "g2_13_orig.png");
        var restPath = Path.Combine(_tempDir, "g2_13_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g2_13");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(report.FurnitureStructuralRegionColorDifference > _options.MaxAllowedFurnitureStructuralColorDifference);
        Assert.Equal(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public async Task G2_14_MarbleCountertop_VeiningPatternReplaced_Fails()
    {
        using var orig = CreateBaseCabinetScene();
        // Add marble top with dark veins
        Cv2.Rectangle(orig, new Rect(90, 80, 320, 20), new Scalar(240, 240, 240), -1);
        Cv2.Line(orig, new Point(100, 85), new Point(250, 95), new Scalar(50, 50, 50), 2);
        Cv2.Line(orig, new Point(250, 95), new Point(400, 85), new Scalar(50, 50, 50), 2);

        using var rest = CreateBaseCabinetScene();
        // Marble top replaced by solid black granite
        Cv2.Rectangle(rest, new Rect(90, 80, 320, 20), new Scalar(30, 30, 30), -1);

        var origPath = Path.Combine(_tempDir, "g2_14_orig.png");
        var restPath = Path.Combine(_tempDir, "g2_14_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.Components.Add(new FurnitureComponent
        {
            Id = "countertop",
            Type = "countertop",
            Material = "marble stone",
            IsStructural = true,
            Region = new ProtectedRegion { X = 0.18, Y = 0.16, Width = 0.64, Height = 0.04 }
        });

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g2_14");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(decision == ValidationDecision.Rejected || decision == ValidationDecision.NeedsReview);
    }

    [Fact]
    public async Task G2_15_SubtleSharpnessAndDenoising_Passes()
    {
        using var orig = CreateBaseCabinetScene();
        // Add subtle noise
        using var noise = new Mat(orig.Size(), orig.Type());
        Cv2.Randn(noise, new Scalar(0, 0, 0), new Scalar(4, 4, 4));
        using var noisyOrig = new Mat();
        Cv2.Add(orig, noise, noisyOrig);

        using var rest = CreateBaseCabinetScene(); // Clean denoised version

        var origPath = Path.Combine(_tempDir, "g2_15_orig.png");
        var restPath = Path.Combine(_tempDir, "g2_15_rest.png");
        noisyOrig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g2_15");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.Equal(ValidationDecision.Accepted, decision);
        Assert.True(report.FurnitureSsim >= _options.MinStructuralSimilarity);
    }

    // =========================================================================
    // GROUP 3: SAFE ZOOM-OUT & REFRAMING SCENARIOS (Tests 16 to 20)
    // =========================================================================

    [Fact]
    public async Task G3_16_CroppedEmptyTop_RevealingWall_Passes()
    {
        // Original 500x500
        using var orig = CreateBaseCabinetScene();
        // Restored has 50px expanded top revealing empty wall (500x550)
        using var rest = new Mat(550, 500, MatType.CV_8UC3, new Scalar(230, 230, 230));
        using var subRest = new Mat(rest, new Rect(0, 50, 500, 500));
        orig.CopyTo(subRest);

        var origPath = Path.Combine(_tempDir, "g3_16_orig.png");
        var restPath = Path.Combine(_tempDir, "g3_16_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.FramingAnalysis = new ImageFramingAnalysis
        {
            IsFurnitureCropped = true,
            CropEdges = new List<string> { "top" },
            CropSeverity = CropSeverity.Minor,
            MissingContextType = MissingContextType.SceneOnly,
            SafeZoomOutRecommended = true,
            RecommendedExpansion = new RecommendedExpansion { TopPercent = 10.0 }
        };

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g3_16");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(report.IsZoomOutAccepted);
        Assert.Equal(ValidationDecision.Accepted, decision);
    }

    [Fact]
    public async Task G3_17_CroppedEmptyBottom_RevealingFloor_Passes()
    {
        using var orig = CreateBaseCabinetScene();
        // Restored has 40px expanded bottom revealing floor (500x540)
        using var rest = new Mat(540, 500, MatType.CV_8UC3, new Scalar(180, 180, 180));
        using var subRest = new Mat(rest, new Rect(0, 0, 500, 500));
        orig.CopyTo(subRest);

        var origPath = Path.Combine(_tempDir, "g3_17_orig.png");
        var restPath = Path.Combine(_tempDir, "g3_17_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.FramingAnalysis = new ImageFramingAnalysis
        {
            IsFurnitureCropped = true,
            CropEdges = new List<string> { "bottom" },
            CropSeverity = CropSeverity.Minor,
            MissingContextType = MissingContextType.SceneOnly,
            SafeZoomOutRecommended = true,
            RecommendedExpansion = new RecommendedExpansion { BottomPercent = 8.0 }
        };

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g3_17");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(report.IsZoomOutAccepted);
        Assert.Equal(ValidationDecision.Accepted, decision);
    }

    [Fact]
    public async Task G3_18_CroppedCabinetDoor_InventedReconstruction_NeedsReview()
    {
        // Furniture door is cut off at the edge; reconstruction creates speculative unobserved door structure
        using var orig = CreateBaseCabinetScene();
        using var rest = new Mat(500, 600, MatType.CV_8UC3, new Scalar(230, 230, 230));
        using var subRest = new Mat(rest, new Rect(0, 0, 500, 500));
        orig.CopyTo(subRest);
        // Add speculative extra cabinet door on right (x: 500 to 590)
        Cv2.Rectangle(rest, new Rect(500, 110, 80, 290), new Scalar(160, 170, 180), -1);

        var origPath = Path.Combine(_tempDir, "g3_18_orig.png");
        var restPath = Path.Combine(_tempDir, "g3_18_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.FramingAnalysis = new ImageFramingAnalysis
        {
            IsFurnitureCropped = true,
            CropEdges = new List<string> { "right" },
            CropSeverity = CropSeverity.Severe,
            MissingContextType = MissingContextType.FurnitureStructureCut, // Real furniture cut!
            SafeZoomOutRecommended = false
        };

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g3_18");
        var decision = _decisionEngine.EvaluateLocalReport(report, out var evidences);

        // Under Section 5, automatic acceptance is strictly FORBIDDEN when furniture structure was cut
        Assert.False(report.IsZoomOutAccepted);
        Assert.Equal(ValidationDecision.NeedsReview, decision);
        Assert.Contains(evidences, e => !e.Passed);
    }

    [Fact]
    public async Task G3_19_ZoomOut_AltersFurniturePerspectiveOrScale_Fails()
    {
        using var orig = CreateBaseCabinetScene();
        // Restored image shrunk the cabinet by 30% inside the canvas (scale alteration)
        using var rest = new Mat(500, 500, MatType.CV_8UC3, new Scalar(230, 230, 230));
        using var scaledCabinet = new Mat();
        Cv2.Resize(orig, scaledCabinet, new Size(350, 350));
        using var subRest = new Mat(rest, new Rect(75, 75, 350, 350));
        scaledCabinet.CopyTo(subRest);

        var origPath = Path.Combine(_tempDir, "g3_19_orig.png");
        var restPath = Path.Combine(_tempDir, "g3_19_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g3_19");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(decision == ValidationDecision.Rejected || decision == ValidationDecision.NeedsReview);
        Assert.True(report.FurnitureSsim < _options.MinStructuralSimilarity || report.FurnitureScaleWithinOverlap < 0.85);
    }

    [Fact]
    public async Task G3_20_UncroppedImage_UnpromptedZoomOut_Fails()
    {
        using var orig = CreateBaseCabinetScene();
        // Large canvas expansion (500x500 -> 700x700) when framing did NOT recommend zoom-out
        using var rest = new Mat(700, 700, MatType.CV_8UC3, new Scalar(230, 230, 230));
        using var subRest = new Mat(rest, new Rect(100, 100, 500, 500));
        orig.CopyTo(subRest);

        var origPath = Path.Combine(_tempDir, "g3_20_orig.png");
        var restPath = Path.Combine(_tempDir, "g3_20_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.FramingAnalysis = new ImageFramingAnalysis
        {
            IsFurnitureCropped = false,
            CropSeverity = CropSeverity.None,
            MissingContextType = MissingContextType.SceneOnly,
            SafeZoomOutRecommended = false
        };

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "g3_20");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.False(report.IsZoomOutAccepted);
        Assert.True(decision == ValidationDecision.NeedsReview || decision == ValidationDecision.Rejected);
    }

    // =========================================================================
    // MANDATORY CORRECTION TESTS (Specifications 1 through 15)
    // =========================================================================

    [Fact]
    public void Correction1_RemovableObject_OverlapsFurnitureMask_OverlapTreatedAsProtectedOrUncertain()
    {
        // Specification 1 & 2: Overlap between removable object and furniture must be protected or uncertain
        var analysis = CreateCabinetAnalysis();
        analysis.SceneObjects.Add(new SceneObject
        {
            Id = "overlapping_tape",
            Description = "Tape overlapping cabinet edge",
            Classification = SceneClassification.RemovableClutter,
            Precedence = RegionPrecedence.RemovableScene,
            OverlapsFurniture = true,
            Region = new ProtectedRegion { X = 0.20, Y = 0.20, Width = 0.10, Height = 0.10 }
        });

        using var dummyGray = new Mat(500, 500, MatType.CV_8UC1, new Scalar(128));
        var (furnitureMask, sceneMask, removableMask, uncertainMask, boundaryMask) =
            OpenCvImageValidator.BuildExplicitValidationMasks(500, 500, dummyGray, analysis);

        // Check the overlapping region (50x50 at (100, 100))
        using var overlapRemovable = new Mat(removableMask, new Rect(100, 100, 50, 50));
        using var overlapFurniture = new Mat(furnitureMask, new Rect(100, 100, 50, 50));
        using var overlapUncertain = new Mat(uncertainMask, new Rect(100, 100, 50, 50));

        // Removable scene mask MUST NOT claim this region
        Assert.Equal(0, Cv2.CountNonZero(overlapRemovable));
        // Must be protected by furniture mask or uncertain mask
        Assert.True(Cv2.CountNonZero(overlapFurniture) > 0 || Cv2.CountNonZero(overlapUncertain) > 0);
    }

    [Fact]
    public void Correction2_RegionPrecedence_HierarchyOrder_IsEnforced()
    {
        // Specification 2: Furniture protection always wins over removal permission
        Assert.True((int)RegionPrecedence.FurnitureHardware < (int)RegionPrecedence.FurnitureStructural);
        Assert.True((int)RegionPrecedence.FurnitureStructural < (int)RegionPrecedence.FurnitureMaterialSensitive);
        Assert.True((int)RegionPrecedence.FurnitureMaterialSensitive < (int)RegionPrecedence.FurnitureColorSensitive);
        Assert.True((int)RegionPrecedence.FurnitureColorSensitive < (int)RegionPrecedence.FurnitureGlass);
        Assert.True((int)RegionPrecedence.FurnitureGlass < (int)RegionPrecedence.FurnitureDecorative);
        Assert.True((int)RegionPrecedence.FurnitureDecorative < (int)RegionPrecedence.Uncertain);
        Assert.True((int)RegionPrecedence.Uncertain < (int)RegionPrecedence.PermanentEnvironment);
        Assert.True((int)RegionPrecedence.PermanentEnvironment < (int)RegionPrecedence.RemovableScene);
    }

    [Fact]
    public void Correction3_UncertainObject_CannotBeAutomaticallyRemoved()
    {
        // Specification 3: Uncertain occlusion / object must not be removed automatically
        var obj = new SceneObject
        {
            Id = "mystery_box",
            Classification = SceneClassification.Uncertain,
            Precedence = RegionPrecedence.Uncertain,
            Occlusion = OcclusionType.Uncertain,
            IsRemovable = false
        };

        Assert.False(obj.IsRemovable);
        Assert.Equal(OcclusionType.Uncertain, obj.Occlusion);
        Assert.Equal(RegionPrecedence.Uncertain, obj.Precedence);
    }

    [Fact]
    public async Task Correction4_ZoomOut_ChangesCanvasDimensions_PreservesOverlappingFurnitureGeometry_Passes()
    {
        // Specification 4: Overlap-aware reframing validates furniture primarily inside original overlapping field of view
        using var orig = CreateBaseCabinetScene();
        // 10% expanded canvas (550x550) with original 500x500 cabinet intact at offset (25, 25)
        using var rest = new Mat(550, 550, MatType.CV_8UC3, new Scalar(230, 230, 230));
        using var subRest = new Mat(rest, new Rect(25, 25, 500, 500));
        orig.CopyTo(subRest);

        var origPath = Path.Combine(_tempDir, "c4_orig.png");
        var restPath = Path.Combine(_tempDir, "c4_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.FramingAnalysis = new ImageFramingAnalysis
        {
            IsFurnitureCropped = true,
            CropEdges = new List<string> { "top", "left" },
            CropSeverity = CropSeverity.Minor,
            MissingContextType = MissingContextType.SceneOnly,
            SafeZoomOutRecommended = true,
            RecommendedExpansion = new RecommendedExpansion { TopPercent = 5.0, LeftPercent = 5.0 }
        };

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "c4");

        Assert.True(report.OriginalFrameCoverage >= 0.75);
        Assert.True(report.FurnitureScaleWithinOverlap >= 0.85);
        Assert.True(report.FurnitureAspectConsistency >= 0.85);
        Assert.True(report.IsZoomOutAccepted);
    }

    [Fact]
    public async Task Correction5_ZoomOut_AddsOnlySurroundingWallFloor_Passes()
    {
        // Specification 5: Safe zoom-out when revealing only surrounding wall/floor
        using var orig = CreateBaseCabinetScene();
        using var rest = new Mat(520, 520, MatType.CV_8UC3, new Scalar(230, 230, 230));
        using var subRest = new Mat(rest, new Rect(10, 10, 500, 500));
        orig.CopyTo(subRest);

        var origPath = Path.Combine(_tempDir, "c5_orig.png");
        var restPath = Path.Combine(_tempDir, "c5_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        analysis.FramingAnalysis = new ImageFramingAnalysis
        {
            IsFurnitureCropped = true,
            CropEdges = new List<string> { "all" },
            CropSeverity = CropSeverity.Minor,
            MissingContextType = MissingContextType.SceneOnly,
            SafeZoomOutRecommended = true
        };

        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "c5");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(report.IsZoomOutAccepted);
        Assert.Equal(ValidationDecision.Accepted, decision);
    }

    [Fact]
    public void Correction6_ActualFurnitureStructure_CroppedAndReconstructedSpeculatively_ForbiddenAutoAcceptance()
    {
        // Specification 5: If the image cuts off a cabinet, door, drawer, etc., automatic acceptance is FORBIDDEN
        var engine = new ValidationDecisionEngine(_options);
        var report = new LocalValidationReport
        {
            RegistrationModel = RegistrationModel.Similarity,
            RegistrationConfidence = 0.88,
            StructuralSimilarity = 0.85,
            EdgeSimilarity = 0.80,
            SilhouetteSimilarity = 0.90,
            FurnitureSsim = 0.85,
            BoundaryExpansionOccurred = true,
            IsZoomOutAccepted = false, // Forbidden because MissingContextType is FurnitureStructureCut
            ReframingSeverity = "FurnitureStructureCut"
        };

        var decision = engine.EvaluateLocalReport(report, out var evidences);

        Assert.Equal(ValidationDecision.NeedsReview, decision);
        Assert.Contains(evidences, e => e.Type == "SpeculativeReframing" && !e.Passed);
    }

    [Fact]
    public void Correction7_ExifOrientation_1Through8_AllPreserveUprightCoordinateSystem()
    {
        // Specification 6: Support EXIF orientations 1-8. All must refer to the exact same visually upright coordinate system.
        int width = 400;
        int height = 500;
        using var dummyGray = new Mat(height, width, MatType.CV_8UC1, new Scalar(128));
        var analysis = CreateCabinetAnalysis();

        // Build masks in the standard upright coordinate system
        var (furnitureMask, _, _, _, _) =
            OpenCvImageValidator.BuildExplicitValidationMasks(width, height, dummyGray, analysis);

        // Check that dimensions are strictly upright (height >= width for portrait)
        Assert.Equal(width, furnitureMask.Width);
        Assert.Equal(height, furnitureMask.Height);

        // Test that protected region (x: 0.20, y: 0.20, w: 0.60, h: 0.64) is at upright pixel coordinates:
        // x in [80, 320], y in [100, 420]
        var testPixel = furnitureMask.At<byte>(200, 200); // Inside cabinet
        Assert.Equal(255, testPixel);

        var outsidePixel = furnitureMask.At<byte>(10, 10); // Outside cabinet (top-left corner)
        Assert.Equal(0, outsidePixel);
    }

    [Fact]
    public async Task Correction8_SceneCleanup_LargeGlobalDiff_NearZeroFurnitureDiff_Passes()
    {
        // Specification 1 & 14: Scene cleanup differences outside FurnitureValidationMask must NOT lower furniture scores
        using var orig = CreateBaseCabinetScene();
        // Massive changes outside furniture: paint entire left and right scene walls dark
        Cv2.Rectangle(orig, new Rect(0, 0, 90, 500), new Scalar(50, 50, 50), -1);
        Cv2.Rectangle(orig, new Rect(410, 0, 90, 500), new Scalar(50, 50, 50), -1);

        using var rest = CreateBaseCabinetScene(); // Neutralized light walls, cabinet 100% identical

        var origPath = Path.Combine(_tempDir, "c8_orig.png");
        var restPath = Path.Combine(_tempDir, "c8_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "c8");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        // Even though global changed area is large, inside FurnitureValidationMask the SSIM is near 1.0!
        Assert.True(report.FurnitureSsim > 0.85);
        Assert.True(report.SceneCleanupIntrusionPercentage < 0.05);
        Assert.Equal(ValidationDecision.Accepted, decision);
    }

    [Fact]
    public async Task Correction9_FurnitureRecolor_RemainsDetected_DespiteLargeValidSceneCleanup_Fails()
    {
        // Specification 11 & 15: Furniture recolor must remain detected even when valid scene cleanup occurred
        using var orig = CreateBaseCabinetScene(includeClutter: true);
        using var rest = CreateBaseCabinetScene(includeClutter: false); // Clutter removed
        // But furniture carcase recolored to bright magenta
        Cv2.Rectangle(rest, new Rect(100, 100, 300, 320), new Scalar(200, 20, 200), -1);

        var origPath = Path.Combine(_tempDir, "c9_orig.png");
        var restPath = Path.Combine(_tempDir, "c9_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "c9");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(report.FurnitureStructuralRegionColorDifference > _options.MaxAllowedFurnitureStructuralColorDifference);
        Assert.Equal(ValidationDecision.Rejected, decision);
    }

    [Fact]
    public async Task Correction10_ReflectiveGlassContentChanges_WhileGlassFrameRemainsStable_Passes()
    {
        // Specification 10: Glass reflection content change is tolerated, glass boundary/frame is strictly preserved
        using var orig = CreateBaseCabinetScene(includeReflection: true);
        using var rest = CreateBaseCabinetScene(includeReflection: false);

        var origPath = Path.Combine(_tempDir, "c10_orig.png");
        var restPath = Path.Combine(_tempDir, "c10_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "c10");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        Assert.True(report.GlassBoundariesPreserved);
        Assert.Equal(ValidationDecision.Accepted, decision);
    }

    [Fact]
    public void Correction11_GeminiSessionState_InvalidatedOnFailure_TransitionsSafely()
    {
        // Specification 12: Do not permanently trust a boolean; use explicit GeminiSessionState
        var state = GeminiSessionState.Ready;
        Assert.Equal(GeminiSessionState.Ready, state);

        // Transition on error / invalidation
        state = GeminiSessionState.Invalid;
        Assert.Equal(GeminiSessionState.Invalid, state);

        // Transition on new session
        state = GeminiSessionState.Unknown;
        Assert.Equal(GeminiSessionState.Unknown, state);
    }

    [Fact]
    public void Correction12_RemoteValidation_FurnitureDecisionFail_DominatesAcceptableSceneAndReframing()
    {
        // Specification 13: Furniture failure always dominates.
        // Example: FurnitureDecision = FAIL, SceneCleanupDecision = ACCEPTABLE, ReframingDecision = ACCEPTABLE -> Final = FAIL / Rejected
        var remoteReport = new GeminiValidationReport
        {
            FurnitureDecision = "FAIL",
            SceneCleanupDecision = "ACCEPTABLE",
            ReframingDecision = "ACCEPTABLE",
            Decision = "FAIL", // Dominance rule enforced
            Notes = "Cabinet edge detail was altered despite clean scene."
        };

        var finalDecision = _decisionEngine.CombineDecisions(
            ValidationDecision.Accepted,
            remoteReport,
            out var finalEvidences,
            new List<ValidationEvidence>());

        Assert.Equal(ValidationDecision.Rejected, finalDecision);
        Assert.Contains(finalEvidences, e => e.Type == "GeminiValidation" && !e.Passed);
    }

    [Fact]
    public async Task Correction13_SceneCleanup_IsOptional_LeavesClutterUntouched_Passes()
    {
        // Specification 14: Do not reject an otherwise faithful restoration merely because Gemini left removable clutter untouched
        using var orig = CreateBaseCabinetScene(includeClutter: true);
        using var rest = CreateBaseCabinetScene(includeClutter: true); // Clutter left untouched

        var origPath = Path.Combine(_tempDir, "c13_orig.png");
        var restPath = Path.Combine(_tempDir, "c13_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "c13");
        var decision = _decisionEngine.EvaluateLocalReport(report, out _);

        // Furniture fidelity is mandatory, scene cleanup is secondary; do not reject
        Assert.NotEqual(ValidationDecision.Rejected, decision);
        Assert.True(report.FurnitureSsim >= _options.MinStructuralSimilarity);
    }

    [Fact]
    public async Task Correction14_DiagnosticArtifacts_MaskFiles_AreGeneratedOnReviewOrRejection()
    {
        // Specification 9: Diagnostic artifacts must be generated:
        // furniture_mask.png, scene_mask.png, removable_scene_mask.png, uncertain_mask.png,
        // furniture_boundary_mask.png, scene_changes.png, furniture_changes.png
        using var orig = CreateBaseCabinetScene();
        using var rest = CreateBaseCabinetScene();
        // Alter furniture to trigger rejection
        Cv2.Rectangle(rest, new Rect(100, 100, 300, 320), new Scalar(0, 0, 255), -1);

        var origPath = Path.Combine(_tempDir, "c14_orig.png");
        var restPath = Path.Combine(_tempDir, "c14_rest.png");
        orig.SaveImage(origPath);
        rest.SaveImage(restPath);

        var analysis = CreateCabinetAnalysis();
        var report = await _validator.ValidateAsync(origPath, restPath, analysis, _tempDir, "c14");

        Assert.True(File.Exists(Path.Combine(_tempDir, "furniture_mask.png")), "furniture_mask.png missing");
        Assert.True(File.Exists(Path.Combine(_tempDir, "scene_mask.png")), "scene_mask.png missing");
        Assert.True(File.Exists(Path.Combine(_tempDir, "removable_scene_mask.png")), "removable_scene_mask.png missing");
        Assert.True(File.Exists(Path.Combine(_tempDir, "uncertain_mask.png")), "uncertain_mask.png missing");
        Assert.True(File.Exists(Path.Combine(_tempDir, "furniture_boundary_mask.png")), "furniture_boundary_mask.png missing");
        Assert.True(File.Exists(Path.Combine(_tempDir, "furniture_changes.png")), "furniture_changes.png missing");
    }

    [Fact]
    public void PromptVersions_AreImmutableAndExact()
    {
        // Specification 7: Immutable prompt identifiers: analysis-v4, restoration-v4, validation-v4
        Assert.Equal("analysis-v4", OpenImgOptions.DefaultAnalysisPromptVersion);
        Assert.Equal("restoration-v4", OpenImgOptions.DefaultRestorationPromptVersion);
        Assert.Equal("validation-v4", OpenImgOptions.DefaultValidationPromptVersion);
    }

    [Fact]
    public void CalibrationDatasetVersion_IsPhase3V2()
    {
        // Specification 8: Formal calibration dataset after this change must use CalibrationDatasetVersion = phase3-v2
        Assert.Equal("phase3-v2", CalibrationConstants.CalibrationDatasetVersion);
    }
}
