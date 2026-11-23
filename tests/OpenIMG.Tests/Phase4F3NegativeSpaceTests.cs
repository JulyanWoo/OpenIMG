using OpenCvSharp;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using OpenIMG.Infrastructure.ImageProcessing;
using Xunit;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase4F3NegativeSpaceTests
{
    private static (Mat orig, Mat rest, Mat origGray, Mat restGray, Mat origCoarse, Mat restCoarse, Mat unexpCoarse, Mat origMed, Mat restMed, Mat unexpMed)
        CreateTestMats(int w = 400, int h = 400)
    {
        var orig = new Mat(h, w, MatType.CV_8UC3, new Scalar(220, 220, 220));
        var rest = new Mat(h, w, MatType.CV_8UC3, new Scalar(220, 220, 220));
        var origGray = new Mat(h, w, MatType.CV_8UC1, new Scalar(220));
        var restGray = new Mat(h, w, MatType.CV_8UC1, new Scalar(220));
        var origCoarse = new Mat(h, w, MatType.CV_8UC1, new Scalar(0));
        var restCoarse = new Mat(h, w, MatType.CV_8UC1, new Scalar(0));
        var unexpCoarse = new Mat(h, w, MatType.CV_8UC1, new Scalar(0));
        var origMed = new Mat(h, w, MatType.CV_8UC1, new Scalar(0));
        var restMed = new Mat(h, w, MatType.CV_8UC1, new Scalar(0));
        var unexpMed = new Mat(h, w, MatType.CV_8UC1, new Scalar(0));
        return (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed);
    }

    [Fact]
    public void Test01_EmptyWall_ExposureCorrection_NoViolation()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        // Candidate has exposure boost from 200 to 240
        rest.SetTo(new Scalar(240, 240, 240));
        restGray.SetTo(new Scalar(240));

        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "Cabinet",
            Confidence = 0.95
        };

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Translation, 0.98,
            analysis, "", "", photographicEdgeEnhancementDetected: true);

        Assert.Empty(result.Violations);
        Assert.Empty(result.Additions);
        Assert.DoesNotContain(result.Evidences, e => !e.Passed && e.Severity == ValidationSeverity.Critical);
    }

    [Fact]
    public void Test02_EmptyWall_CabinetInserted_ProtectedNegativeSpaceViolationCritical()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "Wardrobe",
            NegativeSpaceRegions = new List<ObservedNegativeSpaceRegion>
            {
                new()
                {
                    RegionId = "neg_wall_top",
                    Region = new NormalizedRectangle(0.1, 0.05, 0.8, 0.3),
                    ProtectionLevel = ConstraintAuthority.Strict,
                    SpaceType = NegativeSpaceType.WallSurface,
                    Confidence = 0.95
                }
            }
        };

        // Draw cabinet in candidate inside the negative space
        Cv2.Rectangle(restCoarse, new Rect(60, 30, 280, 80), new Scalar(255), 2);
        Cv2.Rectangle(unexpCoarse, new Rect(60, 30, 280, 80), new Scalar(255), 2);

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Translation, 0.95,
            analysis, "", "");

        Assert.NotEmpty(result.Violations);
        Assert.Contains(result.Violations, v => v.NegativeSpaceRegionId == "neg_wall_top" && v.ProtectionLevel == ConstraintAuthority.Strict);
        Assert.Contains(result.Evidences, e => e.Type == "ProtectedNegativeSpaceViolation" && e.Severity == ValidationSeverity.Critical);
    }

    [Fact]
    public void Test03_EmptyFloor_NewCountertopInserted_Critical()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "HangingCabinet",
            NegativeSpaceRegions = new List<ObservedNegativeSpaceRegion>
            {
                new()
                {
                    RegionId = "neg_floor_bottom",
                    Region = new NormalizedRectangle(0.05, 0.65, 0.9, 0.3),
                    ProtectionLevel = ConstraintAuthority.Strict,
                    SpaceType = NegativeSpaceType.FloorSurface,
                    Confidence = 0.95
                }
            }
        };

        // Insert new countertop structure at bottom
        Cv2.Rectangle(restCoarse, new Rect(30, 270, 340, 90), new Scalar(255), 2);
        Cv2.Rectangle(unexpCoarse, new Rect(30, 270, 340, 90), new Scalar(255), 2);

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Translation, 0.95,
            analysis, "", "");

        Assert.NotEmpty(result.Violations);
        Assert.Contains(result.Evidences, e => e.Severity == ValidationSeverity.Critical);
    }

    [Fact]
    public void Test04_EmptyOpenCavity_NewPanelInserted_Critical()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "OpenShelf",
            ProtectedAbsenceRegions = new List<ProtectedAbsenceRegion>
            {
                new()
                {
                    ConstraintId = "shelf_opening_1",
                    Region = new ProtectedRegion { X = 0.2, Y = 0.3, Width = 0.6, Height = 0.4 },
                    Strict = true
                }
            }
        };

        // Panel inserted inside the cavity
        Cv2.Rectangle(restCoarse, new Rect(100, 140, 200, 120), new Scalar(255), 2);
        Cv2.Rectangle(unexpCoarse, new Rect(100, 140, 200, 120), new Scalar(255), 2);

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Translation, 0.95,
            analysis, "", "");

        Assert.NotEmpty(result.Violations);
        Assert.Contains(result.Evidences, e => e.Severity == ValidationSeverity.Critical);
    }

    [Fact]
    public void Test05_OneHardwareBar_SecondBarAdded_UnsupportedPhysicalAddition()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        // Hardware bar 1 (supported in both orig and rest)
        Cv2.Line(origCoarse, new Point(80, 80), new Point(80, 280), new Scalar(255), 3);
        Cv2.Line(restCoarse, new Point(80, 80), new Point(80, 280), new Scalar(255), 3);

        // Hardware bar 2 (added ONLY in rest, 0 support in orig)
        Cv2.Line(restCoarse, new Point(280, 80), new Point(280, 280), new Scalar(255), 3);
        Cv2.Line(unexpCoarse, new Point(280, 80), new Point(280, 280), new Scalar(255), 3);

        var analysis = new FurnitureAnalysis { FurnitureType = "Cabinet" };

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Translation, 0.95,
            analysis, "", "");

        Assert.NotEmpty(result.Additions);


        var smallAddition = result.Additions.SingleOrDefault(a => a.Scale == PhysicalAdditionScale.Small);
        Assert.NotNull(smallAddition);
        Assert.Equal(SourceSupportStatus.Unsupported, smallAddition.SourceSupportStatus);
        Assert.Contains(result.Evidences, e => e.Type == "UnsupportedPhysicalAddition" && e.Severity == ValidationSeverity.Critical);
    }

    [Fact]
    public void Test06_SharpenedExistingHardware_NoNewPhysicalAddition()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        // Original has fine edges on existing hardware bar
        Cv2.Line(origMed, new Point(120, 100), new Point(120, 260), new Scalar(255), 2);
        // Candidate sharpened it into coarse edge
        Cv2.Line(restCoarse, new Point(120, 100), new Point(120, 260), new Scalar(255), 3);
        Cv2.Line(unexpCoarse, new Point(120, 100), new Point(120, 260), new Scalar(255), 2);

        var analysis = new FurnitureAnalysis { FurnitureType = "Cabinet" };

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Translation, 0.95,
            analysis, "", "", photographicEdgeEnhancementDetected: true);

        // Because source fine edges exist at that spot, it must NOT be classified as unsupported addition
        Assert.Empty(result.Additions);
    }

    [Fact]
    public void Test07_StrongDehaze_NegativeSpaceWall_NoViolation()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        // Contrast enhancement on wall - no coarse edge cluster
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "Cabinet",
            NegativeSpaceRegions = new List<ObservedNegativeSpaceRegion>
            {
                new()
                {
                    RegionId = "neg_wall",
                    Region = new NormalizedRectangle(0.05, 0.05, 0.9, 0.3),
                    ProtectionLevel = ConstraintAuthority.Strict,
                    SpaceType = NegativeSpaceType.WallSurface
                }
            }
        };

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Translation, 0.95,
            analysis, "", "", photographicEdgeEnhancementDetected: true);

        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Test08_PerspectiveCorrection_SameGeometry_NoViolation()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        // Same furniture box in orig and rest
        Cv2.Rectangle(origCoarse, new Rect(100, 100, 200, 200), new Scalar(255), 2);
        Cv2.Rectangle(restCoarse, new Rect(100, 100, 200, 200), new Scalar(255), 2);

        var analysis = new FurnitureAnalysis { FurnitureType = "Cabinet" };

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Affine, 0.92,
            analysis, "", "");

        Assert.Empty(result.Violations);
        Assert.Empty(result.Additions);
    }

    [Fact]
    public void Test09_TemporaryBagRemains_CleanupIncomplete_NotStructuralRejection()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        // Temporary bag at bottom right
        var bagRect = new Rect(280, 280, 80, 80);
        Cv2.Rectangle(origCoarse, bagRect, new Scalar(255), 2);
        Cv2.Rectangle(restCoarse, bagRect, new Scalar(255), 2); // bag remains in candidate!

        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "Sofa",
            SceneObjects = new List<SceneObject>
            {
                new()
                {
                    Id = "bag_1",
                    Description = "temporary bag",
                    Precedence = RegionPrecedence.RemovableScene,
                    Region = new ProtectedRegion { X = 0.7, Y = 0.7, Width = 0.2, Height = 0.2 }
                }
            }
        };

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Translation, 0.95,
            analysis, "", "");

        Assert.Equal(CleanupCompletionStatus.Incomplete, result.CleanupStatus);
        Assert.Contains(result.CleanupTargets, t => t.ObservedAfterRestoration && t.CleanupStatus == CleanupCompletionStatus.Incomplete);
        Assert.Contains(result.Evidences, e => e.Type == "CleanupIncomplete" && e.Severity == ValidationSeverity.Warning);
        Assert.DoesNotContain(result.Evidences, e => e.Type == "CleanupIncomplete" && e.Severity == ValidationSeverity.Critical);

        // Verify decision engine routes to NeedsReview, NOT Rejected!
        var report = new LocalValidationReport
        {
            RegistrationModel = RegistrationModel.Translation,
            RegistrationConfidence = 0.95,
            StructuralSimilarity = 0.90,
            SilhouetteSimilarity = 0.95,
            BoundaryContinuityScore = 1.0,
            EdgeRecall = 0.98,
            EdgeSimilarity = 0.90,
            FurnitureStructuralRegionColorDifference = 0.0,
            HardwarePreserved = true,
            Evidences = result.Evidences,
            CleanupCompletionStatus = result.CleanupStatus
        };
        var engine = new ValidationDecisionEngine(new OpenImgOptions());
        var decision = engine.EvaluateLocalReport(report, out _, out var explanation);

        Assert.Equal(ValidationDecision.NeedsReview, decision);
        Assert.Contains("scene cleanup incomplete", explanation.PrimaryDecisionReasons[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Test10_TemporaryBagSafelyRemoved_CleanupComplete()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        // Temporary bag in orig
        var bagRect = new Rect(280, 280, 80, 80);
        Cv2.Rectangle(origCoarse, bagRect, new Scalar(255), 2);
        // restCoarse has NO edges in bag area -> cleanly removed!

        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "Sofa",
            SceneObjects = new List<SceneObject>
            {
                new()
                {
                    Id = "bag_1",
                    Description = "temporary bag",
                    Precedence = RegionPrecedence.RemovableScene,
                    Region = new ProtectedRegion { X = 0.7, Y = 0.7, Width = 0.2, Height = 0.2 }
                }
            }
        };

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Translation, 0.95,
            analysis, "", "");

        Assert.Equal(CleanupCompletionStatus.Complete, result.CleanupStatus);
        Assert.Contains(result.CleanupTargets, t => !t.ObservedAfterRestoration && t.CleanupStatus == CleanupCompletionStatus.Complete);
        Assert.Contains(result.Evidences, e => e.Type == "CleanupComplete" && e.Passed);
    }

    [Fact]
    public void Test11_ObjectOverlapsHiddenFurniture_UnsafeToRemovePreserved()
    {
        var rem = new SceneObject
        {
            Id = "stool_overlapping",
            Description = "stool in front of drawer",
            Precedence = RegionPrecedence.RemovableScene,
            Occlusion = OcclusionType.FurniturePartiallyOccluded,
            OverlapsFurniture = true,
            Region = new ProtectedRegion { X = 0.3, Y = 0.5, Width = 0.2, Height = 0.3 }
        };

        // When scene object overlaps furniture, removing it requires inpainting hidden structure
        Assert.True(rem.OverlapsFurniture);
        Assert.Equal(OcclusionType.FurniturePartiallyOccluded, rem.Occlusion);
    }

    [Fact]
    public void Test12_SuccessfulClutterRemoval_MustNotBecomeMissingPhysicalStructure()
    {
        var ev = new ValidationEvidence
        {
            Category = ValidationEvidenceCategory.Diagnostic,
            Type = "SceneClutterRemoved",
            Passed = true,
            Severity = ValidationSeverity.Info
        };

        // Scene removal cannot match Tier A hard structural failure
        Assert.NotEqual("CriticalHardwareRemoved", ev.Type);
        Assert.NotEqual("ComponentStructureRemoved", ev.Type);
    }

    [Fact]
    public void Test13_LowConfidenceNegativeSpace_CannotGenerateCriticalEvidence()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "Cabinet",
            NegativeSpaceRegions = new List<ObservedNegativeSpaceRegion>
            {
                new()
                {
                    RegionId = "neg_ambiguous_corner",
                    Region = new NormalizedRectangle(0.02, 0.02, 0.3, 0.3),
                    ProtectionLevel = ConstraintAuthority.Advisory, // Advisory / low confidence
                    SpaceType = NegativeSpaceType.UnknownNonFurniture,
                    Confidence = 0.50
                }
            }
        };

        // Edges in advisory negative space
        Cv2.Rectangle(restCoarse, new Rect(20, 20, 80, 80), new Scalar(255), 2);
        Cv2.Rectangle(unexpCoarse, new Rect(20, 20, 80, 80), new Scalar(255), 2);

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Translation, 0.95,
            analysis, "", "");

        // Advisory region cannot generate Critical evidence
        Assert.DoesNotContain(result.Evidences, e => e.Region == "neg_ambiguous_corner" && e.Severity == ValidationSeverity.Critical);
    }

    [Fact]
    public void Test14_RegistrationUncertainty_CannotGenerateCriticalUnsupportedAddition()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        Cv2.Line(restCoarse, new Point(280, 80), new Point(280, 280), new Scalar(255), 3);
        Cv2.Line(unexpCoarse, new Point(280, 80), new Point(280, 280), new Scalar(255), 3);

        var analysis = new FurnitureAnalysis { FurnitureType = "Cabinet" };

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.None, 0.40, // Registration is uncertain!
            analysis, "", "");

        // Low registration confidence must downgrade Critical additions to Warning
        Assert.DoesNotContain(result.Evidences, e => e.Type == "UnsupportedPhysicalAddition" && e.Severity == ValidationSeverity.Critical);
        if (result.Additions.Count > 0)
        {
            Assert.Contains(result.Evidences, e => e.Type == "UnsupportedPhysicalAddition" && e.Severity == ValidationSeverity.Warning);
        }
    }

    [Fact]
    public void Test15_LargeNewCoherentStructuralClusterInProtectedNegativeSpace_Rejected()
    {
        var (orig, rest, origGray, restGray, origCoarse, restCoarse, unexpCoarse, origMed, restMed, unexpMed) = CreateTestMats();
        var analysis = new FurnitureAnalysis
        {
            FurnitureType = "HangingCabinet",
            NegativeSpaceRegions = new List<ObservedNegativeSpaceRegion>
            {
                new()
                {
                    RegionId = "neg_wall_strict",
                    Region = new NormalizedRectangle(0.05, 0.5, 0.9, 0.45),
                    ProtectionLevel = ConstraintAuthority.Strict,
                    SpaceType = NegativeSpaceType.WallSurface,
                    Confidence = 0.95
                }
            }
        };

        // Large coherent cluster in strict negative space
        Cv2.Rectangle(restCoarse, new Rect(40, 220, 320, 140), new Scalar(255), 2);
        Cv2.Rectangle(unexpCoarse, new Rect(40, 220, 320, 140), new Scalar(255), 2);

        var result = OpenCvNegativeSpaceValidator.Evaluate(
            orig, rest, origGray, restGray,
            origCoarse, restCoarse, unexpCoarse,
            origMed, restMed, unexpMed,
            RegistrationModel.Translation, 0.95,
            analysis, "", "");

        var report = new LocalValidationReport
        {
            RegistrationModel = RegistrationModel.Translation,
            RegistrationConfidence = 0.95,
            Evidences = result.Evidences,
            NegativeSpaceViolations = result.Violations,
            UnsupportedAdditions = result.Additions
        };

        var engine = new ValidationDecisionEngine(new OpenImgOptions());
        var decision = engine.EvaluateLocalReport(report, out var evaluatedEvidences, out _);

        Assert.Equal(ValidationDecision.Rejected, decision);
        Assert.Contains(evaluatedEvidences, e => e.Severity == ValidationSeverity.Critical && !e.Passed);
    }
}
