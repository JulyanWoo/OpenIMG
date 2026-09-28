using System.IO;
using OpenCvSharp;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Configuration;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Infrastructure.ImageProcessing;

public class OpenCvImageValidator : ILocalImageValidator
{
    private const int AnalysisMaxDimension = 1024;
    private readonly OpenImgOptions _options;

    public OpenCvImageValidator(OpenImgOptions? options = null)
    {
        _options = options ?? new OpenImgOptions();
    }

    public Task<LocalValidationReport> ValidateAsync(
        string originalImagePath,
        string restoredImagePath,
        FurnitureAnalysis analysis,
        string diagnosticsDirectory,
        string assetBaseName,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var diagnosticPaths = new Dictionary<string, string>();
            var failureReasons = new List<string>();
            var evidences = new List<ValidationEvidence>();

            using var origMatRaw = Cv2.ImRead(originalImagePath, ImreadModes.Color);
            using var restMatRaw = Cv2.ImRead(restoredImagePath, ImreadModes.Color);

            if (origMatRaw.Empty() || restMatRaw.Empty())
            {
                return new LocalValidationReport
                {
                    Passed = false,
                    Notes = "Failed to load image files into OpenCV.",
                    FailureReasons = new List<string> { "One or both image files could not be decoded." }
                };
            }

            // Aspect ratio check on raw dimensions
            var origAspect = (double)origMatRaw.Width / origMatRaw.Height;
            var restAspect = (double)restMatRaw.Width / restMatRaw.Height;
            var aspectDiff = Math.Abs(origAspect - restAspect) / origAspect;

            // Scale down to analysis resolution for CPU efficiency
            bool hasDimensionChange = origMatRaw.Width != restMatRaw.Width || origMatRaw.Height != restMatRaw.Height;
            using var origMat = ResizeToMaxDimension(origMatRaw, AnalysisMaxDimension);
            using var restMat = hasDimensionChange
                ? ResizeToMaxDimension(restMatRaw, AnalysisMaxDimension)
                : ResizeToMatch(restMatRaw, origMat.Width, origMat.Height);

            // 1. Escalated Image Registration
            var (alignedMat, regModel, regConfidence, regScale, regAspectConsistency) = RegisterImages(origMat, restMat);

            // 2. Structural Similarity (SSIM)
            using var origGray = new Mat();
            using var alignedGray = new Mat();
            Cv2.CvtColor(origMat, origGray, ColorConversionCodes.BGR2GRAY);
            Cv2.CvtColor(alignedMat, alignedGray, ColorConversionCodes.BGR2GRAY);

            // Phase 3.6: Explicit Validation Masks & Region Precedence (Computed early for mask-scoped metrics)
            var (furnitureValidationMask, sceneValidationMask, removableSceneMask, uncertainMask, furnitureBoundaryMask) =
                BuildExplicitValidationMasks(origMat.Width, origMat.Height, origGray, analysis);

            var furnitureMaskPixels = Cv2.CountNonZero(furnitureValidationMask);
            var sceneMaskPixels = Cv2.CountNonZero(sceneValidationMask);
            var boundaryMaskPixels = Cv2.CountNonZero(furnitureBoundaryMask);
            var uncertainMaskPixels = Cv2.CountNonZero(uncertainMask);

            var ssim = CalculateSsim(origGray, alignedGray);
            var furnitureSsim = CalculateSsimMasked(origGray, alignedGray, furnitureValidationMask);

            // 3. Multi-Scale Spatially Tolerant Edge Validation
            var maxDim = Math.Max(origMat.Width, origMat.Height);
            var effectiveTolerance = Math.Max(1.0, _options.EdgeMatchTolerancePixels * (maxDim / 1024.0));

            // Scale 1: Coarse Structure (Major furniture boundaries, cabinet frame, shelf lines)
            using var origCoarseBlur = new Mat();
            using var restCoarseBlur = new Mat();
            Cv2.GaussianBlur(origGray, origCoarseBlur, new Size(7, 7), 2.0);
            Cv2.GaussianBlur(alignedGray, restCoarseBlur, new Size(7, 7), 2.0);

            using var origCoarseEdges = new Mat();
            using var restCoarseEdges = new Mat();
            Cv2.Canny(origCoarseBlur, origCoarseEdges, 70, 160);
            Cv2.Canny(restCoarseBlur, restCoarseEdges, 70, 160);

            using var coarseResult = CalculateTolerantEdgeAgreement(origCoarseEdges, restCoarseEdges, effectiveTolerance);

            // Scale 2: Medium Structure (Panel seams, door borders)
            using var origMedBlur = new Mat();
            using var restMedBlur = new Mat();
            Cv2.GaussianBlur(origGray, origMedBlur, new Size(3, 3), 1.0);
            Cv2.GaussianBlur(alignedGray, restMedBlur, new Size(3, 3), 1.0);

            using var origMedEdges = new Mat();
            using var restMedEdges = new Mat();
            Cv2.Canny(origMedBlur, origMedEdges, 40, 120);
            Cv2.Canny(restMedBlur, restMedEdges, 40, 120);

            using var medResult = CalculateTolerantEdgeAgreement(origMedEdges, restMedEdges, effectiveTolerance);

            var coarsePrec = coarseResult.Precision;
            var coarseRec = coarseResult.Recall;
            var coarseF1 = coarseResult.F1;
            var coarseDist = coarseResult.MeanDist;
            var coarseUnexpRatio = coarseResult.UnexpectedEdgeRatio;
            var coarseMissRatio = coarseResult.MissingEdgeRatio;

            var medPrec = medResult.Precision;
            var medRec = medResult.Recall;
            var medF1 = medResult.F1;
            var medDist = medResult.MeanDist;
            var medUnexpRatio = medResult.UnexpectedEdgeRatio;
            var medMissRatio = medResult.MissingEdgeRatio;

            // Weighted multi-scale structural edge agreement (60% coarse major structure, 40% medium panel structure)
            var edgePrecision = (coarsePrec * 0.6) + (medPrec * 0.4);
            var edgeRecall = (coarseRec * 0.6) + (medRec * 0.4);
            var edgeF1 = (coarseF1 * 0.6) + (medF1 * 0.4);
            var meanEdgeDistance = (coarseDist * 0.6) + (medDist * 0.4);
            var edgeSimilarity = edgeF1;

            var unexpectedEdgeRatio = (coarseUnexpRatio * 0.6) + (medUnexpRatio * 0.4);
            var missingEdgeRatio = (coarseMissRatio * 0.6) + (medMissRatio * 0.4);
            var unexpectedPixelCount = coarseResult.UnexpectedEdgePixelCount;
            var missingPixelCount = coarseResult.MissingEdgePixelCount;

            // Masked Furniture Edge Agreement
            using var furnOrigEdges = new Mat();
            using var furnRestEdges = new Mat();
            Cv2.BitwiseAnd(origCoarseEdges, furnitureValidationMask, furnOrigEdges);
            Cv2.BitwiseAnd(restCoarseEdges, furnitureValidationMask, furnRestEdges);
            using var furnEdgeRes = CalculateTolerantEdgeAgreement(furnOrigEdges, furnRestEdges, effectiveTolerance);

            var furnitureEdgePrecision = furnEdgeRes.Precision;
            var furnitureEdgeRecall = furnEdgeRes.Recall;
            var furnitureEdgeSimilarity = furnEdgeRes.F1;

            // Connected component cluster analysis: exclude removable scene clutter from unexpected edge clusters
            using var nonSceneUnexpectedEdges = new Mat();
            var removableCount = Cv2.CountNonZero(removableSceneMask);
            if (removableCount > 0)
            {
                using var notRemovable = new Mat();
                Cv2.BitwiseNot(removableSceneMask, notRemovable);
                Cv2.BitwiseAnd(coarseResult.UnexpectedEdgeMap, notRemovable, nonSceneUnexpectedEdges);
            }
            else
            {
                coarseResult.UnexpectedEdgeMap.CopyTo(nonSceneUnexpectedEdges);
            }

            var (clusterCount, largestClusterPixels, largestClusterRatio, clusterMap) =
                AnalyzeUnexpectedEdgeClusters(nonSceneUnexpectedEdges, Cv2.CountNonZero(restCoarseEdges), _options.MinimumUnexpectedEdgeClusterPixels);

            // 4. Silhouette Similarity scoped inside furniture validation mask
            var silhouetteSimilarity = CalculateSilhouetteSimilarity(origGray, alignedGray, furnitureValidationMask);

            // 5. Color Validation (CIELAB)
            using var origLab = new Mat();
            using var alignedLab = new Mat();
            Cv2.CvtColor(origMat, origLab, ColorConversionCodes.BGR2Lab);
            Cv2.CvtColor(alignedMat, alignedLab, ColorConversionCodes.BGR2Lab);

            var (rawColorDiff, normColorDistDiff) = CalculateColorMetrics(origLab, alignedLab);

            // 6. Difference Map & Region Alterations
            using var diffMap = new Mat();
            Cv2.Absdiff(origMat, alignedMat, diffMap);
            using var diffGray = new Mat();
            Cv2.CvtColor(diffMap, diffGray, ColorConversionCodes.BGR2GRAY);
            using var diffBinary = new Mat();
            Cv2.Threshold(diffGray, diffBinary, 35, 255, ThresholdTypes.Binary);

            // Phase 4C.4 Edge-Aligned vs Interior Change Decomposition (Parts 2-4)
            using var origAllEdges = new Mat();
            Cv2.BitwiseOr(origCoarseEdges, origMedEdges, origAllEdges);

            var edgeRadius = Math.Max(2, (int)Math.Round(effectiveTolerance));
            using var edgeKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(edgeRadius * 2 + 1, edgeRadius * 2 + 1));
            using var edgeDilatedMask = new Mat();
            Cv2.Dilate(origAllEdges, edgeDilatedMask, edgeKernel);

            using var edgeAlignedChanges = new Mat();
            Cv2.BitwiseAnd(diffBinary, edgeDilatedMask, edgeAlignedChanges);

            using var notEdgeDilated = new Mat();
            Cv2.BitwiseNot(edgeDilatedMask, notEdgeDilated);

            using var interiorChanges = new Mat();
            Cv2.BitwiseAnd(diffBinary, notEdgeDilated, interiorChanges);

            // Phase 4C.1 & 4E.2 Photographic Quality & Perspective Metrics
            using var restGray = new Mat();
            Cv2.CvtColor(restMat, restGray, ColorConversionCodes.BGR2GRAY);

            var sourceQualityAssessment = OpenCvQualityAnalyzer.Analyze(origMat);
            var restQualityAssessment = OpenCvQualityAnalyzer.Analyze(restMat);

            double sharpnessBefore = sourceQualityAssessment.SharpnessScore;
            double sharpnessAfter = restQualityAssessment.SharpnessScore;
            double sharpnessGain = sharpnessBefore > 0
                ? Math.Round((sharpnessAfter - sharpnessBefore) / sharpnessBefore, 4)
                : 0.0;

            double noiseBefore = sourceQualityAssessment.NoiseScore;
            double noiseAfter = restQualityAssessment.NoiseScore;

            double localContrastBefore = sourceQualityAssessment.ContrastScore;
            double localContrastAfter = restQualityAssessment.ContrastScore;
            double contrastGain = localContrastBefore > 0
                ? Math.Round((localContrastAfter - localContrastBefore) / localContrastBefore, 4)
                : 0.0;

            double globalContrastBefore = sourceQualityAssessment.ContrastScore;
            double globalContrastAfter = restQualityAssessment.ContrastScore;

            double dynamicRangeBefore = sourceQualityAssessment.DynamicRangeSpan;
            double dynamicRangeAfter = restQualityAssessment.DynamicRangeSpan;
            double dynamicRangeGain = Math.Round(dynamicRangeAfter - dynamicRangeBefore, 2);

            double exposureBefore = sourceQualityAssessment.ExposureMean;
            double exposureAfter = restQualityAssessment.ExposureMean;
            double exposureShift = Math.Round(exposureAfter - exposureBefore, 2);

            double hazeBefore = sourceQualityAssessment.HazeScore;
            double hazeAfter = restQualityAssessment.HazeScore;
            double hazeReduction = Math.Round(hazeBefore - hazeAfter, 2);

            double colorCastBefore = sourceQualityAssessment.ColorCastDelta;
            double colorCastAfter = restQualityAssessment.ColorCastDelta;
            double colorCastReduction = Math.Round(colorCastBefore - colorCastAfter, 2);

            bool photographicEdgeEnhancementDetected = evidences.Any(e => e.Type == "EdgeAlignedPhotometricChange" && e.Passed) ||
                                                       sharpnessGain >= 1.5 ||
                                                       hazeReduction >= 10.0;

            using var sceneChanges = new Mat();
            Cv2.BitwiseAnd(diffBinary, sceneValidationMask, sceneChanges);

            using var furnitureChanges = new Mat();
            Cv2.BitwiseAnd(diffBinary, furnitureValidationMask, furnitureChanges);

            using var boundaryChanges = new Mat();
            if (photographicEdgeEnhancementDetected)
            {
                Cv2.BitwiseAnd(interiorChanges, furnitureBoundaryMask, boundaryChanges);
            }
            else
            {
                Cv2.BitwiseAnd(diffBinary, furnitureBoundaryMask, boundaryChanges);
            }

            var totalPixels = diffBinary.Width * diffBinary.Height;
            var nonZeroPixels = Cv2.CountNonZero(diffBinary);
            var changedAreaPercentage = (double)nonZeroPixels / totalPixels;

            var furnitureChangedAreaPercentage = furnitureMaskPixels > 0
                ? (double)Cv2.CountNonZero(furnitureChanges) / furnitureMaskPixels
                : changedAreaPercentage;

            var sceneCleanupAreaPercentage = sceneMaskPixels > 0
                ? (double)Cv2.CountNonZero(sceneChanges) / sceneMaskPixels
                : 0.0;

            var sceneCleanupIntrusionPercentage = boundaryMaskPixels > 0
                ? (double)Cv2.CountNonZero(boundaryChanges) / boundaryMaskPixels
                : 0.0;

            var boundaryContinuityScore = 1.0 - Math.Clamp(sceneCleanupIntrusionPercentage * 2.5, 0.0, 1.0);

            var largestRegionPercentage = furnitureMaskPixels > 0
                ? CalculateLargestConnectedRegionPercentage(furnitureChanges, furnitureMaskPixels)
                : CalculateLargestConnectedRegionPercentage(diffBinary, totalPixels);

            var (protectedInteriorChangedPercentage, protectedEdgeAlignedChangedPercentage) =
                EvaluateProtectedAreas(diffBinary, edgeAlignedChanges, interiorChanges, origLab, alignedLab, analysis, evidences, _options.MaxAllowedProtectedAreaChangedPercentage);

            // Phase 3.6: Check Uncertain Region Intrusions (Specification 2 & 3)
            if (uncertainMaskPixels > 0)
            {
                using var uncertainChanges = new Mat();
                Cv2.BitwiseAnd(diffBinary, uncertainMask, uncertainChanges);
                var uncertainChangedPixels = Cv2.CountNonZero(uncertainChanges);
                var uncertainRatio = (double)uncertainChangedPixels / uncertainMaskPixels;
                if (uncertainRatio > 0.05)
                {
                    evidences.Add(new ValidationEvidence
                    {
                        Category = ValidationEvidenceCategory.ProtectedRegion,
                        Type = "UncertainRegionIntrusion",
                        Score = uncertainRatio,
                        Threshold = 0.05,
                        Severity = ValidationSeverity.Warning,
                        Passed = false,
                        Message = $"Modifications detected inside uncertain or overlapping region ({uncertainRatio:P1}). Requires human review."
                    });
                }
            }

            // Component-Level Validation (Phase 4C.4 Decomposed Component Evaluation)
            var componentResults = EvaluateComponentLevel(
                origMat, alignedMat, origGray, alignedGray, origCoarseEdges, restCoarseEdges,
                origLab, alignedLab, diffBinary, edgeAlignedChanges, interiorChanges, notEdgeDilated, analysis, effectiveTolerance,
                _options.MinimumUnexpectedEdgeClusterPixels, photographicEdgeEnhancementDetected, evidences, ref protectedInteriorChangedPercentage);

            // Region-Aware & Material-Sensitive Color Metrics
            var furnitureColorDiff = CalculateFurnitureStructuralColorDifference(origLab, alignedLab, furnitureValidationMask, analysis);
            var materialSensitiveColorDiff = CalculateMaterialSensitiveColorDifference(
                origLab, alignedLab, analysis, origMat.Width, origMat.Height,
                out bool hasMaterialColorViolation, out string materialViolationReason);
            var accentColorPreservation = CalculateAccentColorPreservation(origLab, alignedLab, analysis, origMat.Width, origMat.Height);

            if (hasMaterialColorViolation)
            {
                evidences.Add(new ValidationEvidence
                {
                    Category = ValidationEvidenceCategory.Component,
                    Type = "MaterialColorIdentityViolation",
                    Score = materialSensitiveColorDiff,
                    Threshold = _options.MaxAllowedMaterialSensitiveColorDifference,
                    Severity = ValidationSeverity.Critical,
                    Passed = false,
                    Message = materialViolationReason
                });
            }

            // Overlap-Aware Reframing & Zoom-Out
            var reframing = EvaluateOverlapReframing(origMatRaw, restMatRaw, regModel, regConfidence, regScale, regAspectConsistency, analysis);

            // 7. Generate Diagnostic Images if output directory specified
            if (Directory.Exists(diagnosticsDirectory))
            {
                var basePrefix = string.IsNullOrEmpty(assetBaseName) ? "" : $"{assetBaseName}__";

                var alignedPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}aligned.png");
                Cv2.ImWrite(alignedPath, alignedMat);
                diagnosticPaths["aligned"] = alignedPath;

                var origEdgesPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}edges_orig.png");
                Cv2.ImWrite(origEdgesPath, origCoarseEdges);
                diagnosticPaths["edges_orig"] = origEdgesPath;

                var restEdgesPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}edges_rest.png");
                Cv2.ImWrite(restEdgesPath, restCoarseEdges);
                diagnosticPaths["edges_rest"] = restEdgesPath;

                var diffPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}diff.png");
                Cv2.ImWrite(diffPath, diffBinary);
                diagnosticPaths["difference"] = diffPath;

                var unexpEdgesPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}unexpected_edges.png");
                Cv2.ImWrite(unexpEdgesPath, coarseResult.UnexpectedEdgeMap);
                diagnosticPaths["unexpected_edges"] = unexpEdgesPath;

                var missEdgesPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}missing_edges.png");
                Cv2.ImWrite(missEdgesPath, coarseResult.MissingEdgeMap);
                diagnosticPaths["missing_edges"] = missEdgesPath;

                using var clusterOverlay = alignedMat.Clone();
                using var dilatedClusters = new Mat();
                Cv2.Dilate(clusterMap, dilatedClusters, new Mat());
                clusterOverlay.SetTo(new Scalar(0, 0, 255), dilatedClusters);
                var unexpClustersPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}unexpected_clusters.png");
                Cv2.ImWrite(unexpClustersPath, clusterOverlay);
                diagnosticPaths["unexpected_clusters"] = unexpClustersPath;

                using var compRegionsPreview = origMat.Clone();
                DrawComponentRegions(compRegionsPreview, componentResults);
                var compPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}component_regions.png");
                Cv2.ImWrite(compPath, compRegionsPreview);
                diagnosticPaths["component_regions"] = compPath;

                using var regionsPreview = origMat.Clone();
                DrawProtectedRegions(regionsPreview, analysis);
                var regPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}regions.png");
                Cv2.ImWrite(regPath, regionsPreview);
                diagnosticPaths["protected_regions"] = regPath;

                // Phase 3.6 Diagnostic Masks (Specification 9)
                var furnMaskPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}furniture_mask.png");
                Cv2.ImWrite(furnMaskPath, furnitureValidationMask);
                diagnosticPaths["furniture_mask"] = furnMaskPath;
                Cv2.ImWrite(Path.Combine(diagnosticsDirectory, "furniture_mask.png"), furnitureValidationMask);

                var sceneMaskPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}scene_mask.png");
                Cv2.ImWrite(sceneMaskPath, sceneValidationMask);
                diagnosticPaths["scene_mask"] = sceneMaskPath;
                Cv2.ImWrite(Path.Combine(diagnosticsDirectory, "scene_mask.png"), sceneValidationMask);

                var remMaskPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}removable_scene_mask.png");
                Cv2.ImWrite(remMaskPath, removableSceneMask);
                diagnosticPaths["removable_scene_mask"] = remMaskPath;
                Cv2.ImWrite(Path.Combine(diagnosticsDirectory, "removable_scene_mask.png"), removableSceneMask);

                var uncMaskPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}uncertain_mask.png");
                Cv2.ImWrite(uncMaskPath, uncertainMask);
                diagnosticPaths["uncertain_mask"] = uncMaskPath;
                Cv2.ImWrite(Path.Combine(diagnosticsDirectory, "uncertain_mask.png"), uncertainMask);

                var boundMaskPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}furniture_boundary_mask.png");
                Cv2.ImWrite(boundMaskPath, furnitureBoundaryMask);
                diagnosticPaths["furniture_boundary_mask"] = boundMaskPath;
                Cv2.ImWrite(Path.Combine(diagnosticsDirectory, "furniture_boundary_mask.png"), furnitureBoundaryMask);

                var sceneChangesPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}scene_changes.png");
                Cv2.ImWrite(sceneChangesPath, sceneChanges);
                diagnosticPaths["scene_changes"] = sceneChangesPath;
                Cv2.ImWrite(Path.Combine(diagnosticsDirectory, "scene_changes.png"), sceneChanges);

                var furnChangesPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}furniture_changes.png");
                Cv2.ImWrite(furnChangesPath, furnitureChanges);
                diagnosticPaths["furniture_changes"] = furnChangesPath;
                Cv2.ImWrite(Path.Combine(diagnosticsDirectory, "furniture_changes.png"), furnitureChanges);

                // Phase 4C.4 Decomposed Component & Region Change Masks (Part 14)
                var compChangedTotalPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}component_changed_total.png");
                Cv2.ImWrite(compChangedTotalPath, diffBinary);
                diagnosticPaths["component_changed_total"] = compChangedTotalPath;
                Cv2.ImWrite(Path.Combine(diagnosticsDirectory, "component_changed_total.png"), diffBinary);

                var compChangedEdgePath = Path.Combine(diagnosticsDirectory, $"{basePrefix}component_changed_edge_aligned.png");
                Cv2.ImWrite(compChangedEdgePath, edgeAlignedChanges);
                diagnosticPaths["component_changed_edge_aligned"] = compChangedEdgePath;
                Cv2.ImWrite(Path.Combine(diagnosticsDirectory, "component_changed_edge_aligned.png"), edgeAlignedChanges);

                var compChangedInteriorPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}component_changed_interior.png");
                Cv2.ImWrite(compChangedInteriorPath, interiorChanges);
                diagnosticPaths["component_changed_interior"] = compChangedInteriorPath;
                Cv2.ImWrite(Path.Combine(diagnosticsDirectory, "component_changed_interior.png"), interiorChanges);

                using var colorDeltaMap = CreateColorDeltaMap(origLab, alignedLab);
                var compColorDeltaPath = Path.Combine(diagnosticsDirectory, $"{basePrefix}component_color_delta.png");
                Cv2.ImWrite(compColorDeltaPath, colorDeltaMap);
                diagnosticPaths["component_color_delta"] = compColorDeltaPath;
                Cv2.ImWrite(Path.Combine(diagnosticsDirectory, "component_color_delta.png"), colorDeltaMap);
            }

            // Phase 4C.1 & 4E.2 Photographic Quality & Perspective Metrics

            using var origLabFull = new Mat();
            using var restLabFull = new Mat();
            Cv2.CvtColor(origMat, origLabFull, ColorConversionCodes.BGR2Lab);
            Cv2.CvtColor(restMat, restLabFull, ColorConversionCodes.BGR2Lab);
            Cv2.MeanStdDev(origLabFull, out var origLabMean, out _);
            Cv2.MeanStdDev(restLabFull, out var restLabMean, out _);
            double dLabA = restLabMean.Val1 - origLabMean.Val1;
            double dLabB = restLabMean.Val2 - origLabMean.Val2;
            double whiteBalanceShift = Math.Round(Math.Sqrt(dLabA * dLabA + dLabB * dLabB), 2);

            // 6. Perspective and Straightening Detection
            bool perspectiveDetected = regModel == RegistrationModel.Affine || regModel == RegistrationModel.Homography;
            double rotationCorrectionDeg = perspectiveDetected
                ? Math.Round(Math.Abs(1.0 - regAspectConsistency) * 10.0, 2)
                : 0.0;
            double perspectiveTransformMag = perspectiveDetected
                ? Math.Round(Math.Abs(1.0 - regScale), 4)
                : 0.0;
            double cropPctAfterCorrection = Math.Round((1.0 - Math.Min(1.0, reframing.Coverage)) * 100.0, 2);
            bool geometryPreserved = reframing.AspectConsistency > 0.85 && furnitureSsim > 0.40;

            evidences.AddRange(OpenCvVisualArtifactValidator.Validate(origMat, alignedMat, diagnosticsDirectory, assetBaseName));

            // Phase 4F.3 Negative Space, Unsupported Physical Additions & Cleanup Separation
            var negSpaceEval = OpenCvNegativeSpaceValidator.Evaluate(
                origMat,
                alignedMat,
                origGray,
                alignedGray,
                origCoarseEdges,
                restCoarseEdges,
                coarseResult.UnexpectedEdgeMap,
                origMedEdges,
                restMedEdges,
                medResult.UnexpectedEdgeMap,
                regModel,
                regConfidence,
                analysis,
                diagnosticsDirectory,
                assetBaseName,
                photographicEdgeEnhancementDetected);

            evidences.AddRange(negSpaceEval.Evidences);
            foreach (var kvp in negSpaceEval.DiagnosticPaths)
            {
                diagnosticPaths[kvp.Key] = kvp.Value;
            }

            furnitureValidationMask.Dispose();
            sceneValidationMask.Dispose();
            removableSceneMask.Dispose();
            uncertainMask.Dispose();
            furnitureBoundaryMask.Dispose();
            clusterMap.Dispose();
            alignedMat.Dispose();

            evidences.AddRange(OpenCvStructuralSafetyValidator.Validate(origGray, alignedGray, analysis));
            evidences.AddRange(OpenCvHardwareAbsenceValidator.Validate(origGray, alignedGray, analysis));
            evidences.AddRange(new OpenCvComponentCardinalityValidator().Validate(
                originalImagePath,
                restoredImagePath,
                analysis.ComponentCardinalityConstraints,
                diagnosticsDirectory,
                assetBaseName));
            var sceneColorMetrics = OpenCvSceneColorValidator.Validate(origMat, restMat, analysis.SceneColorReferences);
            evidences.AddRange(sceneColorMetrics.Evidences);

            // Phase 4E.2 Photographic Improvement Assessment
            var prelimReport = new LocalValidationReport
            {
                StructuralSimilarity = ssim,
                SharpnessGain = sharpnessGain,
                NoiseEstimateBefore = noiseBefore,
                NoiseEstimateAfter = noiseAfter,
                ContrastGain = contrastGain,
                DynamicRangeGain = dynamicRangeGain,
                HazeReduction = hazeReduction,
                ColorCastReduction = colorCastReduction
            };
            var improvementAssessment = OpenCvQualityAnalyzer.AssessImprovement(sourceQualityAssessment, prelimReport);

            bool enableQualityGainEvaluation = _options != null &&
                (_options.RestorationProfile.Equals("HighQualityConservative", StringComparison.OrdinalIgnoreCase) ||
                 (_options.PhotographicEnhancementProfile == PhotographicEnhancementProfile.Strong &&
                  !string.Equals(_options.RestorationProfile, "Conservative", StringComparison.OrdinalIgnoreCase) &&
                  !string.Equals(_options.RestorationProfile, "Permissive", StringComparison.OrdinalIgnoreCase)));

            if (enableQualityGainEvaluation && improvementAssessment == PhotographicImprovementAssessment.Insufficient)
            {
                evidences.Add(new ValidationEvidence
                {
                    Category = ValidationEvidenceCategory.ImageQuality,
                    Type = "InsufficientPhotographicImprovement",
                    Score = ssim,
                    Threshold = 0.995,
                    Severity = ValidationSeverity.Warning,
                    Passed = false,
                    Message = "Source photograph exhibits clear optical/photographic defects, but candidate output remains nearly unchanged across quality dimensions. Restoration is photographically insufficient; automatic acceptance forbidden."
                });
            }

            return new LocalValidationReport
            {
                Passed = true, // Raw pass flag; ValidationDecisionEngine makes final evaluation
                RegistrationModel = regModel,
                RegistrationConfidence = regConfidence,
                StructuralSimilarity = ssim,
                EdgeSimilarity = edgeSimilarity,
                EdgePrecision = edgePrecision,
                EdgeRecall = edgeRecall,
                EdgeF1 = edgeF1,
                CoarseEdgeF1 = coarseF1,
                MediumEdgeF1 = medF1,
                MeanEdgeDistance = meanEdgeDistance,
                SilhouetteSimilarity = silhouetteSimilarity,
                RawColorDifference = rawColorDiff,
                NormalizedColorDistributionDifference = normColorDistDiff,
                ChangedAreaPercentage = changedAreaPercentage,
                LargestChangedRegionPercentage = largestRegionPercentage,
                ProtectedAreaChangedPercentage = protectedInteriorChangedPercentage,
                ProtectedInteriorAreaChangedPercentage = protectedInteriorChangedPercentage,
                ProtectedEdgeAlignedAreaChangedPercentage = protectedEdgeAlignedChangedPercentage,
                PhotographicEdgeEnhancementDetected = photographicEdgeEnhancementDetected,
                UnexpectedEdgeRatio = unexpectedEdgeRatio,
                MissingEdgeRatio = missingEdgeRatio,
                UnexpectedEdgePixelCount = unexpectedPixelCount,
                MissingEdgePixelCount = missingPixelCount,
                UnexpectedEdgeClusterCount = clusterCount,
                LargestUnexpectedEdgeClusterPixels = largestClusterPixels,
                LargestUnexpectedEdgeClusterRatio = largestClusterRatio,
                CoarseUnexpectedEdgeRatio = coarseUnexpRatio,
                MediumUnexpectedEdgeRatio = medUnexpRatio,

                // Phase 3.6 Explicit Mask Metrics
                FurnitureSsim = furnitureSsim,
                FurnitureEdgeSimilarity = furnitureEdgeSimilarity,
                FurnitureEdgePrecision = furnitureEdgePrecision,
                FurnitureEdgeRecall = furnitureEdgeRecall,
                FurnitureColorDifference = furnitureColorDiff,
                FurnitureChangedAreaPercentage = furnitureChangedAreaPercentage,
                SceneCleanupAreaPercentage = sceneCleanupAreaPercentage,
                SceneCleanupIntrusionPercentage = sceneCleanupIntrusionPercentage,
                BoundaryContinuityScore = boundaryContinuityScore,

                // Phase 3.6 Region-Aware & Material-Sensitive Color Metrics
                GlobalLightingNormalizedColorDifference = normColorDistDiff,
                FurnitureStructuralRegionColorDifference = furnitureColorDiff,
                MaterialSensitiveColorDifference = materialSensitiveColorDiff,
                HasMaterialColorIdentityViolation = hasMaterialColorViolation,
                AccentColorRegionPreservation = accentColorPreservation,

                // Phase 3.6 Overlap-Aware Reframing Metrics
                OriginalFrameCoverage = reframing.Coverage,
                ExpandedCanvasPercentage = reframing.CanvasPercentage,
                FurnitureScaleWithinOverlap = reframing.Scale,
                FurnitureAspectConsistency = reframing.AspectConsistency,
                FurnitureRelativeDimensionConsistency = reframing.RelativeDimConsistency,
                FurniturePerspectiveConsistency = reframing.PerspectiveConsistency,
                OutpaintAreaPercentage = reframing.OutpaintPercentage,
                BoundaryExpansionOccurred = reframing.ExpansionOccurred,
                ReframingSeverity = reframing.Severity,
                IsZoomOutAccepted = reframing.ZoomOutAccepted,

                // Phase 4C.1 & 4E.2 Photo Quality & Gain Metrics
                SharpnessBefore = sharpnessBefore,
                SharpnessAfter = sharpnessAfter,
                NoiseEstimateBefore = noiseBefore,
                NoiseEstimateAfter = noiseAfter,
                LocalContrastBefore = localContrastBefore,
                LocalContrastAfter = localContrastAfter,
                GlobalContrastBefore = globalContrastBefore,
                GlobalContrastAfter = globalContrastAfter,
                DynamicRangeBefore = dynamicRangeBefore,
                DynamicRangeAfter = dynamicRangeAfter,
                ExposureBefore = exposureBefore,
                ExposureAfter = exposureAfter,
                ExposureShift = exposureShift,
                HazeMetricBefore = hazeBefore,
                HazeMetricAfter = hazeAfter,
                ColorCastMetricBefore = colorCastBefore,
                ColorCastMetricAfter = colorCastAfter,
                WhiteBalanceShift = whiteBalanceShift,

                // Phase 4E.2 Gains
                SharpnessGain = sharpnessGain,
                ContrastGain = contrastGain,
                DynamicRangeGain = dynamicRangeGain,
                HazeReduction = hazeReduction,
                ColorCastReduction = colorCastReduction,
                PhotographicImprovement = improvementAssessment,

                // Phase 4C.1 Perspective & Straightening Metrics
                PerspectiveCorrectionDetected = perspectiveDetected,
                RotationCorrectionDegrees = rotationCorrectionDeg,
                PerspectiveTransformMagnitude = perspectiveTransformMag,
                CropPercentageAfterCorrection = cropPctAfterCorrection,
                FurnitureGeometryPreservedAfterRectification = geometryPreserved,

                // Phase 4C.3 Hardware Absence & Scene Color Identity Metrics
                HardwareAbsencePreserved = !evidences.Any(e => e.Type == "HardwareAbsenceViolated" && !e.Passed),
                PermanentSceneColorDeltaE = sceneColorMetrics.DeltaE,
                PermanentSceneHueShift = sceneColorMetrics.HueShift,
                PermanentSceneChromaRatio = sceneColorMetrics.ChromaRatio,
                PermanentSceneWarmCoolBiasDelta = sceneColorMetrics.WarmCoolBiasDelta,
                PermanentSceneLightnessChange = sceneColorMetrics.LightnessChange,
                PermanentSceneColorIdentityPreserved = sceneColorMetrics.ColorIdentityPreserved,

                ComponentResults = componentResults,
                Evidences = evidences,
                FailureReasons = failureReasons,
                DiagnosticImagePaths = diagnosticPaths,

                // Phase 4F.3 Negative Space, Unsupported Physical Additions & Cleanup Separation
                NegativeSpaceRegions = negSpaceEval.NegativeSpaceRegions,
                NegativeSpaceViolations = negSpaceEval.Violations,
                UnsupportedAdditions = negSpaceEval.Additions,
                CleanupTargets = negSpaceEval.CleanupTargets,
                CleanupCompletionStatus = negSpaceEval.CleanupStatus
            };
        }, cancellationToken);
    }

    private static (Mat Aligned, RegistrationModel Model, double Confidence, double Scale, double AspectConsistency) RegisterImages(Mat orig, Mat rest)
    {
        // Step 1: Detect ORB features
        using var orb = ORB.Create(2000);
        using var kptsOrig = new Mat();
        using var kptsRest = new Mat();
        using var descOrig = new Mat();
        using var descRest = new Mat();

        orb.DetectAndCompute(orig, null, out var keypointsOrig, descOrig);
        orb.DetectAndCompute(rest, null, out var keypointsRest, descRest);

        if (keypointsOrig.Length < 10 || keypointsRest.Length < 10 || descOrig.Empty() || descRest.Empty())
        {
            return (CreateFallbackAlignedMat(orig, rest), RegistrationModel.None, 0.0, 1.0, 1.0);
        }

        // Match descriptors using BFMatcher with Hamming norm
        using var matcher = new BFMatcher(NormTypes.Hamming, crossCheck: true);
        var matches = matcher.Match(descOrig, descRest);
        if (matches.Length < 10)
        {
            return (CreateFallbackAlignedMat(orig, rest), RegistrationModel.None, 0.0, 1.0, 1.0);
        }

        var goodMatches = matches.OrderBy(m => m.Distance).Take(Math.Min(200, matches.Length)).ToArray();
        var ptsOrig = goodMatches.Select(m => keypointsOrig[m.QueryIdx].Pt).ToArray();
        var ptsRest = goodMatches.Select(m => keypointsRest[m.TrainIdx].Pt).ToArray();

        // Step 2 & 3: Try Similarity Transform (EstimateAffinePartial2D)
        using var inliers = new Mat();
        using var similarityMatrix = Cv2.EstimateAffinePartial2D(InputArray.Create(ptsRest), InputArray.Create(ptsOrig), inliers, RobustEstimationAlgorithms.RANSAC, 3.0);
        var inlierCount = Cv2.CountNonZero(inliers);
        var inlierRatio = (double)inlierCount / goodMatches.Length;

        if (similarityMatrix != null && !similarityMatrix.Empty() && (inlierRatio >= 0.40 || inlierCount >= 30))
        {
            var m00 = similarityMatrix.At<double>(0, 0);
            var m10 = similarityMatrix.At<double>(1, 0);
            var s = Math.Sqrt(m00 * m00 + m10 * m10);
            var scale = s > 0.001 ? (1.0 / s) : 1.0;

            var aligned = new Mat();
            Cv2.WarpAffine(rest, aligned, similarityMatrix, orig.Size());
            var confidence = Math.Clamp(Math.Max(inlierRatio, (double)inlierCount / 40.0), 0.0, 1.0);
            return (aligned, RegistrationModel.Similarity, confidence, scale, 1.0);
        }

        // Step 4: Limited Affine Transform (EstimateAffine2D)
        using var inliersAffine = new Mat();
        using var affineMatrix = Cv2.EstimateAffine2D(InputArray.Create(ptsRest), InputArray.Create(ptsOrig), inliersAffine, RobustEstimationAlgorithms.RANSAC, 4.0);
        var affineInliers = Cv2.CountNonZero(inliersAffine);
        var affineRatio = (double)affineInliers / goodMatches.Length;

        if (affineMatrix != null && !affineMatrix.Empty() && (affineRatio >= 0.35 || affineInliers >= 25))
        {
            var a00 = affineMatrix.At<double>(0, 0);
            var a01 = affineMatrix.At<double>(0, 1);
            var a10 = affineMatrix.At<double>(1, 0);
            var a11 = affineMatrix.At<double>(1, 1);
            var sx = Math.Sqrt(a00 * a00 + a01 * a01);
            var sy = Math.Sqrt(a10 * a10 + a11 * a11);
            var scale = sx > 0.001 ? (1.0 / sx) : 1.0;
            var maxS = Math.Max(sx, sy);
            var aspectConsistency = maxS > 0.001 ? Math.Min(sx, sy) / maxS : 1.0;

            var aligned = new Mat();
            Cv2.WarpAffine(rest, aligned, affineMatrix, orig.Size());
            var confidence = Math.Clamp(Math.Max(affineRatio, (double)affineInliers / 35.0), 0.0, 1.0);
            return (aligned, RegistrationModel.Affine, confidence, scale, aspectConsistency);
        }

        // Step 5: Homography ONLY as diagnostic fallback
        using var inliersH = new Mat();
        using var hMatrix = Cv2.FindHomography(InputArray.Create(ptsRest), InputArray.Create(ptsOrig), HomographyMethods.Ransac, 5.0, inliersH);
        var hInliers = Cv2.CountNonZero(inliersH);
        var hRatio = (double)hInliers / goodMatches.Length;

        if (hMatrix != null && !hMatrix.Empty() && (hRatio >= 0.30 || hInliers >= 25))
        {
            var aligned = new Mat();
            Cv2.WarpPerspective(rest, aligned, hMatrix, orig.Size());
            var confidence = Math.Clamp(Math.Max(hRatio, (double)hInliers / 35.0), 0.0, 1.0);
            return (aligned, RegistrationModel.Homography, confidence, 1.0, 1.0);
        }

        // Fallback scale estimation from keypoint spread
        double fallbackScale = 1.0;
        if (ptsOrig.Length >= 4 && ptsRest.Length >= 4)
        {
            var cOrigX = ptsOrig.Average(p => p.X);
            var cOrigY = ptsOrig.Average(p => p.Y);
            var cRestX = ptsRest.Average(p => p.X);
            var cRestY = ptsRest.Average(p => p.Y);

            var avgDistOrig = ptsOrig.Average(p => Math.Sqrt(Math.Pow(p.X - cOrigX, 2) + Math.Pow(p.Y - cOrigY, 2)));
            var avgDistRest = ptsRest.Average(p => Math.Sqrt(Math.Pow(p.X - cRestX, 2) + Math.Pow(p.Y - cRestY, 2)));

            if (avgDistOrig > 5.0)
            {
                fallbackScale = avgDistRest / avgDistOrig;
            }
        }

        // If all alignments fail, return unaligned resized to match orig dimensions
        return (CreateFallbackAlignedMat(orig, rest), RegistrationModel.None, 0.0, fallbackScale, 1.0);
    }

    private static Mat CreateFallbackAlignedMat(Mat orig, Mat rest)
    {
        if (rest.Width == orig.Width && rest.Height == orig.Height)
        {
            return rest.Clone();
        }

        var resized = new Mat();
        Cv2.Resize(rest, resized, orig.Size(), 0, 0, InterpolationFlags.Area);
        return resized;
    }

    private static double CalculateSsim(Mat i1, Mat i2)
    {
        if (i1.Width != i2.Width || i1.Height != i2.Height)
        {
            using var resized2 = new Mat();
            Cv2.Resize(i2, resized2, i1.Size(), 0, 0, InterpolationFlags.Area);
            return CalculateSsim(i1, resized2);
        }

        const double c1 = 6.5025, c2 = 58.5225;

        using var i1Double = new Mat();
        using var i2Double = new Mat();
        i1.ConvertTo(i1Double, MatType.CV_32F);
        i2.ConvertTo(i2Double, MatType.CV_32F);

        using var i1Sq = i1Double.Mul(i1Double);
        using var i2Sq = i2Double.Mul(i2Double);
        using var i1I2 = i1Double.Mul(i2Double);

        using var mu1 = new Mat();
        using var mu2 = new Mat();
        Cv2.GaussianBlur(i1Double, mu1, new Size(11, 11), 1.5);
        Cv2.GaussianBlur(i2Double, mu2, new Size(11, 11), 1.5);

        using var mu1Sq = mu1.Mul(mu1);
        using var mu2Sq = mu2.Mul(mu2);
        using var mu1Mu2 = mu1.Mul(mu2);

        using var sigma1Sq = new Mat();
        using var sigma2Sq = new Mat();
        using var sigma12 = new Mat();

        using var g1 = new Mat();
        using var g2 = new Mat();
        using var g3 = new Mat();
        Cv2.GaussianBlur(i1Sq, g1, new Size(11, 11), 1.5);
        Cv2.GaussianBlur(i2Sq, g2, new Size(11, 11), 1.5);
        Cv2.GaussianBlur(i1I2, g3, new Size(11, 11), 1.5);

        Cv2.Subtract(g1, mu1Sq, sigma1Sq);
        Cv2.Subtract(g2, mu2Sq, sigma2Sq);
        Cv2.Subtract(g3, mu1Mu2, sigma12);

        using var t1 = new Mat();
        using var t2 = new Mat();
        using var t3 = new Mat();

        // t1 = 2 * mu1_mu2 + C1
        using var twoMu1Mu2 = mu1Mu2 * 2;
        Cv2.Add(twoMu1Mu2, new Scalar(c1), t1);

        // t2 = 2 * sigma12 + C2
        using var twoSigma12 = sigma12 * 2;
        Cv2.Add(twoSigma12, new Scalar(c2), t2);

        // t3 = t1 * t2
        using var num = t1.Mul(t2);

        // den1 = mu1_sq + mu2_sq + C1
        using var den1 = new Mat();
        using var muSum = new Mat();
        Cv2.Add(mu1Sq, mu2Sq, muSum);
        Cv2.Add(muSum, new Scalar(c1), den1);

        // den2 = sigma1_sq + sigma2_sq + C2
        using var den2 = new Mat();
        using var sigSum = new Mat();
        Cv2.Add(sigma1Sq, sigma2Sq, sigSum);
        Cv2.Add(sigSum, new Scalar(c2), den2);

        using var den = den1.Mul(den2);
        using var ssimMap = new Mat();
        Cv2.Divide(num, den, ssimMap);

        var mean = Cv2.Mean(ssimMap);
        return Math.Clamp(mean.Val0, 0.0, 1.0);
    }

    private sealed record TolerantEdgeResult : IDisposable
    {
        public double Precision { get; init; }
        public double Recall { get; init; }
        public double F1 { get; init; }
        public double MeanDist { get; init; }
        public double UnexpectedEdgeRatio { get; init; }
        public double MissingEdgeRatio { get; init; }
        public int UnexpectedEdgePixelCount { get; init; }
        public int MissingEdgePixelCount { get; init; }
        public Mat UnexpectedEdgeMap { get; init; } = null!;
        public Mat MissingEdgeMap { get; init; } = null!;

        public void Dispose()
        {
            UnexpectedEdgeMap?.Dispose();
            MissingEdgeMap?.Dispose();
        }
    }

    private static TolerantEdgeResult CalculateTolerantEdgeAgreement(
        Mat edgesOrig,
        Mat edgesRest,
        double tolerance)
    {
        var countOrig = Cv2.CountNonZero(edgesOrig);
        var countRest = Cv2.CountNonZero(edgesRest);
        int rows = edgesOrig.Rows;
        int cols = edgesOrig.Cols;

        var unexpectedMap = new Mat(rows, cols, MatType.CV_8UC1, new Scalar(0));
        var missingMap = new Mat(rows, cols, MatType.CV_8UC1, new Scalar(0));

        if (countOrig == 0 && countRest == 0)
        {
            return new TolerantEdgeResult
            {
                Precision = 1.0,
                Recall = 1.0,
                F1 = 1.0,
                MeanDist = 0.0,
                UnexpectedEdgeRatio = 0.0,
                MissingEdgeRatio = 0.0,
                UnexpectedEdgePixelCount = 0,
                MissingEdgePixelCount = 0,
                UnexpectedEdgeMap = unexpectedMap,
                MissingEdgeMap = missingMap
            };
        }

        if (countOrig == 0 && countRest > 0)
        {
            edgesRest.CopyTo(unexpectedMap);
            return new TolerantEdgeResult
            {
                Precision = 0.0,
                Recall = 0.0,
                F1 = 0.0,
                MeanDist = 100.0,
                UnexpectedEdgeRatio = 1.0,
                MissingEdgeRatio = 0.0,
                UnexpectedEdgePixelCount = countRest,
                MissingEdgePixelCount = 0,
                UnexpectedEdgeMap = unexpectedMap,
                MissingEdgeMap = missingMap
            };
        }

        if (countRest == 0 && countOrig > 0)
        {
            edgesOrig.CopyTo(missingMap);
            return new TolerantEdgeResult
            {
                Precision = 0.0,
                Recall = 0.0,
                F1 = 0.0,
                MeanDist = 100.0,
                UnexpectedEdgeRatio = 0.0,
                MissingEdgeRatio = 1.0,
                UnexpectedEdgePixelCount = 0,
                MissingEdgePixelCount = countOrig,
                UnexpectedEdgeMap = unexpectedMap,
                MissingEdgeMap = missingMap
            };
        }

        // Invert edge maps so edge pixels are 0 and background is 255
        using var invOrig = new Mat();
        using var invRest = new Mat();
        Cv2.BitwiseNot(edgesOrig, invOrig);
        Cv2.BitwiseNot(edgesRest, invRest);

        // Compute Euclidean distance transform (CV_32FC1)
        using var distOrig = new Mat();
        using var distRest = new Mat();
        Cv2.DistanceTransform(invOrig, distOrig, DistanceTypes.L2, DistanceTransformMasks.Mask5);
        Cv2.DistanceTransform(invRest, distRest, DistanceTypes.L2, DistanceTransformMasks.Mask5);

        long matchedRest = 0;
        int unexpectedCount = 0;
        double sumDistRestToOrig = 0.0;

        long matchedOrig = 0;
        int missingCount = 0;
        double sumDistOrigToRest = 0.0;

        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < cols; x++)
            {
                if (edgesRest.At<byte>(y, x) > 0)
                {
                    var d = distOrig.At<float>(y, x);
                    sumDistRestToOrig += d;
                    if (d <= tolerance)
                    {
                        matchedRest++;
                    }
                    else
                    {
                        unexpectedCount++;
                        unexpectedMap.Set<byte>(y, x, 255);
                    }
                }

                if (edgesOrig.At<byte>(y, x) > 0)
                {
                    var d = distRest.At<float>(y, x);
                    sumDistOrigToRest += d;
                    if (d <= tolerance)
                    {
                        matchedOrig++;
                    }
                    else
                    {
                        missingCount++;
                        missingMap.Set<byte>(y, x, 255);
                    }
                }
            }
        }

        double precision = countRest > 0 ? (double)matchedRest / countRest : 1.0;
        double recall = countOrig > 0 ? (double)matchedOrig / countOrig : 1.0;
        double f1 = (precision + recall > 0) ? (2.0 * precision * recall / (precision + recall)) : 0.0;
        double meanDist = ((sumDistRestToOrig / countRest) + (sumDistOrigToRest / countOrig)) / 2.0;

        double unexpectedRatio = countRest > 0 ? (double)unexpectedCount / countRest : 0.0;
        double missingRatio = countOrig > 0 ? (double)missingCount / countOrig : 0.0;

        return new TolerantEdgeResult
        {
            Precision = precision,
            Recall = recall,
            F1 = f1,
            MeanDist = meanDist,
            UnexpectedEdgeRatio = unexpectedRatio,
            MissingEdgeRatio = missingRatio,
            UnexpectedEdgePixelCount = unexpectedCount,
            MissingEdgePixelCount = missingCount,
            UnexpectedEdgeMap = unexpectedMap,
            MissingEdgeMap = missingMap
        };
    }

    private static (int ClusterCount, int LargestPixels, double LargestRatio, Mat ClusterMap) AnalyzeUnexpectedEdgeClusters(
        Mat unexpectedEdgeMap,
        int totalRestoredEdges,
        int minClusterPixels)
    {
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();

        var numLabels = Cv2.ConnectedComponentsWithStats(unexpectedEdgeMap, labels, stats, centroids, PixelConnectivity.Connectivity8);
        var clusterCount = 0;
        var largestPixels = 0;
        var clusterMap = new Mat(unexpectedEdgeMap.Rows, unexpectedEdgeMap.Cols, MatType.CV_8UC1, new Scalar(0));

        if (numLabels > 1)
        {
            var isMeaningful = new bool[numLabels];
            for (int i = 1; i < numLabels; i++)
            {
                var area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
                if (area >= minClusterPixels)
                {
                    clusterCount++;
                    isMeaningful[i] = true;
                    if (area > largestPixels)
                    {
                        largestPixels = area;
                    }
                }
            }

            if (clusterCount > 0)
            {
                int mapRows = unexpectedEdgeMap.Rows;
                int mapCols = unexpectedEdgeMap.Cols;
                for (int y = 0; y < mapRows; y++)
                {
                    for (int x = 0; x < mapCols; x++)
                    {
                        if (unexpectedEdgeMap.At<byte>(y, x) > 0)
                        {
                            var lbl = labels.At<int>(y, x);
                            if (lbl > 0 && isMeaningful[lbl])
                            {
                                clusterMap.Set<byte>(y, x, 255);
                            }
                        }
                    }
                }
            }
        }

        var largestRatio = totalRestoredEdges > 0 ? (double)largestPixels / totalRestoredEdges : 0.0;
        return (clusterCount, largestPixels, largestRatio, clusterMap);
    }

    private static bool IsProtectedOrHardwareComponent(FurnitureComponent comp)
    {
        if (comp.Importance?.Equals("protected", StringComparison.OrdinalIgnoreCase) == true) return true;
        var type = (comp.Type ?? "").ToLowerInvariant();
        var id = (comp.Id ?? "").ToLowerInvariant();
        return type.Contains("hinge") || type.Contains("strut") || type.Contains("handle") ||
               type.Contains("door") || type.Contains("drawer") || type.Contains("rail") ||
               type.Contains("glass") || type.Contains("panel") || type.Contains("shelf") ||
               id.Contains("hinge") || id.Contains("strut") || id.Contains("handle") ||
               id.Contains("door") || id.Contains("drawer");
    }

    private static List<ComponentValidationResult> EvaluateComponentLevel(
        Mat origMat,
        Mat alignedMat,
        Mat origGray,
        Mat alignedGray,
        Mat origCoarseEdges,
        Mat restCoarseEdges,
        Mat origLab,
        Mat alignedLab,
        Mat diffBinary,
        Mat edgeAlignedChanges,
        Mat interiorChanges,
        Mat notEdgeDilated,
        FurnitureAnalysis analysis,
        double effectiveTolerance,
        int minClusterPixels,
        bool photographicEdgeEnhancementDetected,
        List<ValidationEvidence> evidences,
        ref double maxInteriorChange)
    {
        var results = new List<ComponentValidationResult>();

        foreach (var comp in analysis.Components)
        {
            if (comp.Region == null) continue;
            var reg = comp.Region;
            if (reg.Width <= 0 || reg.Height <= 0) continue;
            if (reg.X < 0 || reg.Y < 0 || reg.X >= 1.0 || reg.Y >= 1.0) continue;

            int x = Math.Clamp((int)(reg.X * origMat.Width), 0, origMat.Width - 1);
            int y = Math.Clamp((int)(reg.Y * origMat.Height), 0, origMat.Height - 1);
            int w = Math.Clamp((int)(reg.Width * origMat.Width), 1, origMat.Width - x);
            int h = Math.Clamp((int)(reg.Height * origMat.Height), 1, origMat.Height - y);

            if (w < 6 || h < 6) continue;

            var rect = new Rect(x, y, w, h);
            using var subOrigGray = new Mat(origGray, rect);
            using var subAlignedGray = new Mat(alignedGray, rect);
            using var subOrigEdges = new Mat(origCoarseEdges, rect);
            using var subRestEdges = new Mat(restCoarseEdges, rect);
            using var subOrigLab = new Mat(origLab, rect);
            using var subAlignedLab = new Mat(alignedLab, rect);
            using var subDiff = new Mat(diffBinary, rect);
            using var subEdgeAligned = new Mat(edgeAlignedChanges, rect);
            using var subInterior = new Mat(interiorChanges, rect);
            using var subNotEdgeDilated = new Mat(notEdgeDilated, rect);

            var compSsim = CalculateSsim(subOrigGray, subAlignedGray);
            using var compEdgeRes = CalculateTolerantEdgeAgreement(subOrigEdges, subRestEdges, effectiveTolerance);

            // Part 6: Unexpected Edge Cluster in Interior (away from original edges)
            using var interiorUnexpectedEdges = new Mat();
            Cv2.BitwiseAnd(compEdgeRes.UnexpectedEdgeMap, subNotEdgeDilated, interiorUnexpectedEdges);

            var subRestEdgeCount = Cv2.CountNonZero(subRestEdges);
            var compMinCluster = Math.Max(10, minClusterPixels);
            var (clusterCount, largestPixels, largestRatio, compClusterMap) =
                AnalyzeUnexpectedEdgeClusters(interiorUnexpectedEdges, subRestEdgeCount, compMinCluster);
            compClusterMap.Dispose();

            var (_, normColorDiff) = CalculateColorMetrics(subOrigLab, subAlignedLab);
            var (lumDelta, chromaDelta, chromaticDist) = CalculateLabColorShift(subOrigLab, subAlignedLab);

            var totalSubPixels = w * h;
            var totalChangedPixels = Cv2.CountNonZero(subDiff);
            var totalChangedRatio = (double)totalChangedPixels / totalSubPixels;
            var edgeAlignedPixels = Cv2.CountNonZero(subEdgeAligned);
            var edgeAlignedRatio = (double)edgeAlignedPixels / totalSubPixels;
            var interiorPixels = Cv2.CountNonZero(subInterior);
            var interiorRatio = (double)interiorPixels / totalSubPixels;

            var isProtected = IsProtectedOrHardwareComponent(comp);
            var importance = comp.Importance ?? (isProtected ? "high" : "normal");

            var compEvidences = new List<ValidationEvidence>();
            var decisionHint = "Pass";

            var isGlass = comp.Type.Contains("glass", StringComparison.OrdinalIgnoreCase) ||
                          (comp.Material ?? "").Contains("glass", StringComparison.OrdinalIgnoreCase);

            var compChangedAreaThreshold = isGlass ? 0.35 : 0.05;

            // Micro-region size awareness: require at least 20 interior pixels or 15% if region is smaller
            var minInteriorPixels = Math.Min(20, Math.Max(5, (int)(totalSubPixels * 0.15)));
            var isSignificantInterior = interiorRatio > compChangedAreaThreshold && interiorPixels >= minInteriorPixels;

            // Micro-region & edge-corroboration awareness (Phase 4E.3 Tier Separation):
            // In micro-regions where original edges are highly preserved (Recall >= 0.85)
            // and chromatic color identity is intact (Delta C <= 8.0), boundary edge changes
            // reflect photographic sharpening; emit Warning (Tier B / NeedsReview), not Critical.
            var isPhotographicLuminanceShift = chromaticDist <= 8.0;
            var isPhotoEdgeGain = photographicEdgeEnhancementDetected || evidences.Any(e => e.Type == "EdgeAlignedPhotometricChange" && e.Passed);
            var isPhotographicEnhancement = isPhotoEdgeGain &&
                                            isPhotographicLuminanceShift &&
                                            (compEdgeRes.Recall >= 0.85 || Cv2.CountNonZero(subOrigEdges) <= 15);

            var hasNewStructure = clusterCount > 0 && largestPixels >= compMinCluster && largestRatio >= 0.05 && interiorPixels >= minInteriorPixels;
            var hasMissingStructure = compEdgeRes.MissingEdgeRatio > 0.40 && Cv2.CountNonZero(subOrigEdges) > 15;

            var isCorroboratedPhysicalAddition = !isPhotographicEnhancement &&
                                                 (largestPixels >= 60 ||
                                                  interiorPixels >= 80 ||
                                                  (compEdgeRes.Recall < 0.85 && Cv2.CountNonZero(subOrigEdges) > 15) ||
                                                  (interiorRatio > edgeAlignedRatio && totalSubPixels >= 3000));

            if (isProtected && !isGlass && ((chromaticDist > 8.0 && interiorRatio > compChangedAreaThreshold) || (hasNewStructure && isCorroboratedPhysicalAddition) || hasMissingStructure))
            {
                if (interiorRatio > maxInteriorChange)
                    maxInteriorChange = interiorRatio;
            }

            if (hasNewStructure)
            {
                var severity = (isProtected && isCorroboratedPhysicalAddition)
                    ? ValidationSeverity.Critical
                    : ValidationSeverity.Warning;
                decisionHint = "NeedsReview";

                var msg = isProtected
                    ? (severity == ValidationSeverity.Critical
                        ? $"Added structure detected inside protected component: {comp.Id} ({largestPixels} px cluster, {largestRatio:P1} of component edges)."
                        : $"Possible added detail detected inside protected component: {comp.Id} ({largestPixels} px cluster, {largestRatio:P1} of component edges). Requires human review.")
                    : $"Unexpected localized structural cluster detected in component: {comp.Id} ({largestPixels} px cluster).";

                var ev = new ValidationEvidence
                {
                    Category = comp.IsStructural ? ValidationEvidenceCategory.Structural : ValidationEvidenceCategory.Component,
                    Type = "ComponentStructureAdded",
                    Score = largestRatio,
                    Threshold = 0.05,
                    Severity = severity,
                    Passed = false,
                    Region = comp.Id,
                    Message = msg
                };
                compEvidences.Add(ev);
                evidences.Add(ev);
            }

            if (hasMissingStructure)
            {
                var severity = isProtected ? ValidationSeverity.Critical : ValidationSeverity.Warning;
                if (decisionHint == "Pass") decisionHint = "NeedsReview";

                var ev = new ValidationEvidence
                {
                    Category = comp.IsStructural ? ValidationEvidenceCategory.Structural : ValidationEvidenceCategory.Component,
                    Type = "ComponentStructureRemoved",
                    Score = compEdgeRes.MissingEdgeRatio,
                    Threshold = 0.40,
                    Severity = severity,
                    Passed = false,
                    Region = comp.Id,
                    Message = $"Original structural edges missing from component: {comp.Id} ({compEdgeRes.MissingEdgeRatio:P1} missing)."
                };
                compEvidences.Add(ev);
                evidences.Add(ev);
            }

            // Parts 4, 8 & 9: Interior Area Alteration vs. Chromatic Recoloring vs. Photometric Luminance Change
            if (isSignificantInterior)
            {
                if (decisionHint == "Pass") decisionHint = "NeedsReview";

                if (chromaticDist > 8.0)
                {
                    var severity = isProtected ? ValidationSeverity.Critical : ValidationSeverity.Warning;
                    var ev = new ValidationEvidence
                    {
                        Category = ValidationEvidenceCategory.Component,
                        Type = "ComponentColorIdentityChanged",
                        Score = chromaticDist,
                        Threshold = 8.0,
                        Severity = severity,
                        Passed = false,
                        Region = comp.Id,
                        Message = $"Component '{comp.Id}' exhibited chromatic color shift (Delta C = {chromaticDist:F1} > 8.0, interior changed {interiorRatio:P1}). Possible recoloring."
                    };
                    compEvidences.Add(ev);
                    evidences.Add(ev);
                }
                else if (!hasNewStructure)
                {
                    var ev = new ValidationEvidence
                    {
                        Category = comp.IsStructural ? ValidationEvidenceCategory.Structural : ValidationEvidenceCategory.Component,
                        Type = "PhotometricLuminanceChange",
                        Score = interiorRatio,
                        Threshold = compChangedAreaThreshold,
                        Severity = ValidationSeverity.Warning,
                        Passed = false,
                        Region = comp.Id,
                        Message = $"Component '{comp.Id}' interior luminance changed ({interiorRatio:P1} > {compChangedAreaThreshold:P1}, {interiorPixels} interior px, chromatic Delta C = {chromaticDist:F1} <= 8.0)."
                    };
                    compEvidences.Add(ev);
                    evidences.Add(ev);
                }
            }
            else if (totalChangedRatio > compChangedAreaThreshold && !hasNewStructure && !hasMissingStructure && compEdgeRes.Recall >= 0.85)
            {
                // Parts 3 & 5: Edge-Aligned Photometric Enhancement
                var ev = new ValidationEvidence
                {
                    Category = ValidationEvidenceCategory.Component,
                    Type = "EdgeAlignedPhotometricChange",
                    Score = edgeAlignedRatio,
                    Threshold = compChangedAreaThreshold,
                    Severity = ValidationSeverity.Info,
                    Passed = true,
                    Region = comp.Id,
                    Message = $"Component '{comp.Id}' exhibited photographic edge enhancement ({edgeAlignedRatio:P1} edge-aligned, {interiorRatio:P1} interior). Physical geometry preserved."
                };
                compEvidences.Add(ev);
                evidences.Add(ev);
            }

            results.Add(new ComponentValidationResult
            {
                ComponentId = comp.Id,
                ComponentType = comp.Type,
                Region = comp.Region,
                IsStructural = comp.IsStructural,
                Importance = importance,
                StructuralSimilarity = compSsim,
                EdgePrecision = compEdgeRes.Precision,
                EdgeRecall = compEdgeRes.Recall,
                EdgeF1 = compEdgeRes.F1,
                UnexpectedEdgeRatio = compEdgeRes.UnexpectedEdgeRatio,
                MissingEdgeRatio = compEdgeRes.MissingEdgeRatio,
                UnexpectedEdgeClusterCount = clusterCount,
                LargestUnexpectedEdgeClusterPixels = largestPixels,
                LargestUnexpectedEdgeClusterRatio = largestRatio,
                NormalizedColorDifference = normColorDiff,
                ChangedAreaPercentage = totalChangedRatio,
                DecisionHint = decisionHint,
                Evidences = compEvidences,
                TotalChangedAreaRatio = totalChangedRatio,
                EdgeAlignedChangedAreaRatio = edgeAlignedRatio,
                InteriorChangedAreaRatio = interiorRatio,
                TotalPixels = totalSubPixels,
                TotalChangedPixels = totalChangedPixels,
                EdgeAlignedChangedPixels = edgeAlignedPixels,
                InteriorChangedPixels = interiorPixels,
                ColorIdentityDelta = chromaticDist,
                LuminanceDelta = lumDelta,
                ChromaDelta = chromaDelta,
                StructuralBoundaryShift = compEdgeRes.MeanDist
            });
        }

        return results;
    }

    private static void DrawComponentRegions(Mat mat, List<ComponentValidationResult> compResults)
    {
        foreach (var comp in compResults)
        {
            if (comp.Region == null) continue;
            var x = (int)(comp.Region.X * mat.Width);
            var y = (int)(comp.Region.Y * mat.Height);
            var w = (int)(comp.Region.Width * mat.Width);
            var h = (int)(comp.Region.Height * mat.Height);

            var color = comp.DecisionHint switch
            {
                "Reject" => new Scalar(0, 0, 255), // Red
                "NeedsReview" => new Scalar(0, 165, 255), // Orange
                _ => new Scalar(0, 255, 0) // Green
            };

            Cv2.Rectangle(mat, new Rect(x, y, w, h), color, 2);
            var label = $"{comp.ComponentId} ({comp.DecisionHint})";
            Cv2.PutText(mat, label, new Point(x + 4, Math.Max(16, y + 16)), HersheyFonts.HersheySimplex, 0.45, color, 1);
        }
    }

    private static double CalculateSilhouetteSimilarity(Mat gray1, Mat gray2, Mat? mask = null)
    {
        using var sil1 = new Mat();
        using var sil2 = new Mat();

        Cv2.Threshold(gray1, sil1, 0, 255, ThresholdTypes.Otsu | ThresholdTypes.Binary);
        Cv2.Threshold(gray2, sil2, 0, 255, ThresholdTypes.Otsu | ThresholdTypes.Binary);

        if (mask != null && !mask.Empty())
        {
            Cv2.BitwiseAnd(sil1, mask, sil1);
            Cv2.BitwiseAnd(sil2, mask, sil2);
        }

        using var inter = new Mat();
        using var uni = new Mat();
        Cv2.BitwiseAnd(sil1, sil2, inter);
        Cv2.BitwiseOr(sil1, sil2, uni);

        var interCount = Cv2.CountNonZero(inter);
        var uniCount = Cv2.CountNonZero(uni);

        if (uniCount == 0) return 1.0;
        return (double)interCount / uniCount;
    }

    private static (double RawDiff, double NormDiff) CalculateColorMetrics(Mat lab1, Mat lab2)
    {
        var mean1 = Cv2.Mean(lab1);
        var mean2 = Cv2.Mean(lab2);

        // Raw color difference (normalized L*a*b* Euclidean distance of means)
        var dL = (mean1.Val0 - mean2.Val0) / 255.0;
        var da = (mean1.Val1 - mean2.Val1) / 255.0;
        var db = (mean1.Val2 - mean2.Val2) / 255.0;
        var rawDiff = Math.Sqrt(dL * dL + da * da + db * db);

        // Normalized spatial color distribution: subtract global shift before measuring
        using var shifted2 = new Mat();
        Cv2.Subtract(lab2, new Scalar(mean2.Val0 - mean1.Val0, mean2.Val1 - mean1.Val1, mean2.Val2 - mean1.Val2), shifted2);

        using var diff = new Mat();
        Cv2.Absdiff(lab1, shifted2, diff);
        var diffMean = Cv2.Mean(diff);
        var normDiff = (diffMean.Val0 + diffMean.Val1 + diffMean.Val2) / (3.0 * 255.0);

        return (rawDiff, normDiff);
    }

    private static double CalculateLargestConnectedRegionPercentage(Mat diffBinary, int totalPixels)
    {
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();

        var numLabels = Cv2.ConnectedComponentsWithStats(diffBinary, labels, stats, centroids);
        if (numLabels <= 1) return 0.0;

        var maxArea = 0;
        for (int i = 1; i < numLabels; i++)
        {
            var area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            if (area > maxArea)
                maxArea = area;
        }

        return (double)maxArea / totalPixels;
    }

    private static (double MaxInteriorChange, double MaxEdgeAlignedChange) EvaluateProtectedAreas(
        Mat diffBinary,
        Mat edgeAlignedChanges,
        Mat interiorChanges,
        Mat origLab,
        Mat alignedLab,
        FurnitureAnalysis analysis,
        List<ValidationEvidence> evidences,
        double threshold)
    {
        double maxInteriorChange = 0.0;
        double maxEdgeAlignedChange = 0.0;

        foreach (var reg in analysis.ProtectedRegions)
        {
            var x = Math.Clamp((int)(reg.X * diffBinary.Width), 0, diffBinary.Width - 1);
            var y = Math.Clamp((int)(reg.Y * diffBinary.Height), 0, diffBinary.Height - 1);
            var w = Math.Clamp((int)(reg.Width * diffBinary.Width), 1, diffBinary.Width - x);
            var h = Math.Clamp((int)(reg.Height * diffBinary.Height), 1, diffBinary.Height - y);

            var rect = new Rect(x, y, w, h);
            using var subDiff = new Mat(diffBinary, rect);
            using var subEdgeAligned = new Mat(edgeAlignedChanges, rect);
            using var subInterior = new Mat(interiorChanges, rect);
            using var subOrigLab = new Mat(origLab, rect);
            using var subAlignedLab = new Mat(alignedLab, rect);

            var subPixels = w * h;
            var subTotalChanged = Cv2.CountNonZero(subDiff);
            var subEdgeChanged = Cv2.CountNonZero(subEdgeAligned);
            var subInteriorChanged = Cv2.CountNonZero(subInterior);

            var totalRatio = (double)subTotalChanged / subPixels;
            var edgeRatio = (double)subEdgeChanged / subPixels;
            var interiorRatio = (double)subInteriorChanged / subPixels;

            var (lumDelta, chromaDelta, chromaticDist) = CalculateLabColorShift(subOrigLab, subAlignedLab);

            var minInteriorPixels = Math.Min(20, Math.Max(5, (int)(subPixels * 0.15)));
            var isSignificantInterior = interiorRatio > threshold && subInteriorChanged >= minInteriorPixels;

            if (edgeRatio > maxEdgeAlignedChange)
                maxEdgeAlignedChange = edgeRatio;

            if (isSignificantInterior)
            {
                if (chromaticDist > 8.0)
                {
                    if (interiorRatio > maxInteriorChange)
                        maxInteriorChange = interiorRatio;

                    evidences.Add(new ValidationEvidence
                    {
                        Category = ValidationEvidenceCategory.ProtectedRegion,
                        Type = "ComponentColorIdentityChanged",
                        Score = chromaticDist,
                        Threshold = 8.0,
                        Severity = ValidationSeverity.Critical,
                        Passed = false,
                        Region = reg.RegionType,
                        Message = $"Protected region '{reg.RegionType}' exhibited chromatic recoloring ({interiorRatio:P1} > {threshold:P1}, chromatic Delta C = {chromaticDist:F1} > 8.0)."
                    });
                }
                else
                {
                    evidences.Add(new ValidationEvidence
                    {
                        Category = ValidationEvidenceCategory.ProtectedRegion,
                        Type = "PhotometricLuminanceChange",
                        Score = interiorRatio,
                        Threshold = threshold,
                        Severity = ValidationSeverity.Warning,
                        Passed = false,
                        Region = reg.RegionType,
                        Message = $"Protected region '{reg.RegionType}' exhibited interior luminance shift ({interiorRatio:P1} > {threshold:P1}, {subInteriorChanged} interior px, chromatic Delta C = {chromaticDist:F1} <= 8.0)."
                    });
                }
            }
            else if (totalRatio > threshold)
            {
                evidences.Add(new ValidationEvidence
                {
                    Category = ValidationEvidenceCategory.ProtectedRegion,
                    Type = "EdgeAlignedPhotometricChange",
                    Score = edgeRatio,
                    Threshold = threshold,
                    Severity = ValidationSeverity.Info,
                    Passed = true,
                    Region = reg.RegionType,
                    Message = $"Protected region '{reg.RegionType}' exhibited edge-aligned photographic enhancement ({edgeRatio:P1} edge-aligned, {interiorRatio:P1} interior). Physical geometry preserved."
                });
            }
        }

        return (maxInteriorChange, maxEdgeAlignedChange);
    }

    private static (double LumDelta, double ChromaDelta, double ChromaticDist) CalculateLabColorShift(Mat origLab, Mat alignedLab)
    {
        var meanOrig = Cv2.Mean(origLab);
        var meanAligned = Cv2.Mean(alignedLab);

        var lumDelta = Math.Abs(meanAligned[0] - meanOrig[0]);
        var da = meanAligned[1] - meanOrig[1];
        var db = meanAligned[2] - meanOrig[2];
        var chromaticDist = Math.Sqrt(da * da + db * db);

        var cOrig = Math.Sqrt(meanOrig[1] * meanOrig[1] + meanOrig[2] * meanOrig[2]);
        var cAligned = Math.Sqrt(meanAligned[1] * meanAligned[1] + meanAligned[2] * meanAligned[2]);
        var chromaDelta = Math.Abs(cAligned - cOrig);

        return (lumDelta, chromaDelta, chromaticDist);
    }

    private static Mat CreateColorDeltaMap(Mat origLab, Mat alignedLab)
    {
        Cv2.Split(origLab, out var origChannels);
        Cv2.Split(alignedLab, out var alignedChannels);

        using var da = new Mat();
        using var db = new Mat();
        Cv2.Absdiff(alignedChannels[1], origChannels[1], da);
        Cv2.Absdiff(alignedChannels[2], origChannels[2], db);

        using var da16 = new Mat();
        using var db16 = new Mat();
        da.ConvertTo(da16, MatType.CV_16SC1);
        db.ConvertTo(db16, MatType.CV_16SC1);

        using var da2 = new Mat();
        using var db2 = new Mat();
        Cv2.Multiply(da16, da16, da2);
        Cv2.Multiply(db16, db16, db2);

        using var sumSq = new Mat();
        Cv2.Add(da2, db2, sumSq);

        using var sumSq32 = new Mat();
        sumSq.ConvertTo(sumSq32, MatType.CV_32FC1);

        using var dist32 = new Mat();
        Cv2.Sqrt(sumSq32, dist32);

        using var colorDeltaMap = new Mat();
        dist32.ConvertTo(colorDeltaMap, MatType.CV_8UC1, 8.5);
        var colorHeatmap = new Mat();
        Cv2.ApplyColorMap(colorDeltaMap, colorHeatmap, ColormapTypes.Turbo);

        foreach (var c in origChannels) c.Dispose();
        foreach (var c in alignedChannels) c.Dispose();

        return colorHeatmap;
    }

    private static void DrawProtectedRegions(Mat mat, FurnitureAnalysis analysis)
    {
        foreach (var reg in analysis.ProtectedRegions)
        {
            var x = (int)(reg.X * mat.Width);
            var y = (int)(reg.Y * mat.Height);
            var w = (int)(reg.Width * mat.Width);
            var h = (int)(reg.Height * mat.Height);
            Cv2.Rectangle(mat, new Rect(x, y, w, h), new Scalar(0, 255, 0), 2);
            Cv2.PutText(mat, reg.RegionType, new Point(x + 4, y + 16), HersheyFonts.HersheySimplex, 0.5, new Scalar(0, 255, 0), 1);
        }

        foreach (var comp in analysis.Components)
        {
            if (comp.Region != null)
            {
                var x = (int)(comp.Region.X * mat.Width);
                var y = (int)(comp.Region.Y * mat.Height);
                var w = (int)(comp.Region.Width * mat.Width);
                var h = (int)(comp.Region.Height * mat.Height);
                Cv2.Rectangle(mat, new Rect(x, y, w, h), new Scalar(0, 140, 255), 2);
                Cv2.PutText(mat, comp.Id, new Point(x + 4, y + 16), HersheyFonts.HersheySimplex, 0.5, new Scalar(0, 140, 255), 1);
            }
        }
    }

    private static Mat ResizeToMaxDimension(Mat src, int maxDim)
    {
        if (src.Width <= maxDim && src.Height <= maxDim)
            return src.Clone();

        var scale = Math.Min((double)maxDim / src.Width, (double)maxDim / src.Height);
        var newWidth = Math.Max(1, (int)(src.Width * scale));
        var newHeight = Math.Max(1, (int)(src.Height * scale));

        var dst = new Mat();
        Cv2.Resize(src, dst, new Size(newWidth, newHeight), 0, 0, InterpolationFlags.Area);
        return dst;
    }

    private static Mat ResizeToMatch(Mat src, int targetWidth, int targetHeight)
    {
        var dst = new Mat();
        Cv2.Resize(src, dst, new Size(targetWidth, targetHeight), 0, 0, InterpolationFlags.Area);
        return dst;
    }

    public static (Mat FurnitureMask, Mat SceneMask, Mat RemovableMask, Mat UncertainMask, Mat BoundaryMask)
    BuildExplicitValidationMasks(int width, int height, Mat origGray, FurnitureAnalysis analysis)
    {
        var rawFurniture = new Mat(height, width, MatType.CV_8UC1, new Scalar(0));
        var uncertain = new Mat(height, width, MatType.CV_8UC1, new Scalar(0));
        var removable = new Mat(height, width, MatType.CV_8UC1, new Scalar(0));

        // 1. Components
        foreach (var comp in analysis.Components)
        {
            if (comp.Region != null)
            {
                var rx = Math.Clamp((int)(comp.Region.X * width), 0, width - 1);
                var ry = Math.Clamp((int)(comp.Region.Y * height), 0, height - 1);
                var rw = Math.Clamp((int)(comp.Region.Width * width), 1, width - rx);
                var rh = Math.Clamp((int)(comp.Region.Height * height), 1, height - ry);
                Cv2.Rectangle(rawFurniture, new Rect(rx, ry, rw, rh), new Scalar(255), -1);
            }
        }

        // 2. Protected Regions
        foreach (var pr in analysis.ProtectedRegions)
        {
            var rx = Math.Clamp((int)(pr.X * width), 0, width - 1);
            var ry = Math.Clamp((int)(pr.Y * height), 0, height - 1);
            var rw = Math.Clamp((int)(pr.Width * width), 1, width - rx);
            var rh = Math.Clamp((int)(pr.Height * height), 1, height - ry);
            Cv2.Rectangle(rawFurniture, new Rect(rx, ry, rw, rh), new Scalar(255), -1);
        }

        // 3. Scene Objects with Region Precedence, Occlusion Model, & Conservative Ownership Safety
        using var tempDilated = new Mat();
        using var tempEroded = new Mat();
        using var tempDilateKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(9, 9));
        using var tempErodeKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        Cv2.Dilate(rawFurniture, tempDilated, tempDilateKernel);
        Cv2.Erode(rawFurniture, tempEroded, tempErodeKernel);
        using var initialBoundaryMask = new Mat();
        Cv2.Subtract(tempDilated, tempEroded, initialBoundaryMask);

        foreach (var so in analysis.SceneObjects)
        {
            if (so.Region != null)
            {
                var rx = Math.Clamp((int)(so.Region.X * width), 0, width - 1);
                var ry = Math.Clamp((int)(so.Region.Y * height), 0, height - 1);
                var rw = Math.Clamp((int)(so.Region.Width * width), 1, width - rx);
                var rh = Math.Clamp((int)(so.Region.Height * height), 1, height - ry);
                var rect = new Rect(rx, ry, rw, rh);

                // Check overlap with existing furniture mask and furniture boundary mask
                using var subMask = new Mat(rawFurniture, rect);
                using var boundarySub = new Mat(initialBoundaryMask, rect);

                bool isReflectionOnGlass = so.Classification == SceneClassification.Reflection &&
                                           so.Occlusion == OcclusionType.SceneOnly;

                bool hasFurnitureOverlap = (so.OverlapsFurniture || Cv2.CountNonZero(subMask) > 0) && !isReflectionOnGlass;
                bool touchesBoundary = Cv2.CountNonZero(boundarySub) > 0;

                var desc = (so.Id + " " + so.Description).ToLowerInvariant();
                bool isPotentialFurnitureFeature = desc.Contains("appliance") || desc.Contains("microwave") ||
                                                   desc.Contains("oven") || desc.Contains("stove") ||
                                                   desc.Contains("range") || desc.Contains("cooktop") ||
                                                   desc.Contains("dishwasher") || desc.Contains("sink") ||
                                                   desc.Contains("faucet") || desc.Contains("tap") ||
                                                   desc.Contains("fridge") || desc.Contains("refrigerator") ||
                                                   desc.Contains("hood") || desc.Contains("handle") ||
                                                   desc.Contains("knob") || desc.Contains("pull") ||
                                                   desc.Contains("hinge") || desc.Contains("hardware") ||
                                                   desc.Contains("trim") || desc.Contains("moulding") ||
                                                   desc.Contains("molding") || desc.Contains("decoration") ||
                                                   desc.Contains("attached") || desc.Contains("integrated") ||
                                                   desc.Contains("built-in");

                bool isLowConfidence = so.Confidence < 0.85;

                bool isOccludingFurniture = so.Occlusion == OcclusionType.FurniturePartiallyOccluded ||
                                            so.Occlusion == OcclusionType.FurnitureHeavilyOccluded ||
                                            so.Occlusion == OcclusionType.Uncertain;

                bool isOwnershipUnclear = so.Classification == SceneClassification.Uncertain ||
                                          so.Precedence == RegionPrecedence.Uncertain ||
                                          (string.IsNullOrWhiteSpace(so.Id) && string.IsNullOrWhiteSpace(so.Description));

                bool forceUncertain = isLowConfidence ||
                                      hasFurnitureOverlap ||
                                      touchesBoundary ||
                                      isPotentialFurnitureFeature ||
                                      isOccludingFurniture ||
                                      isOwnershipUnclear;

                bool isRemovableClass = so.IsRemovable ||
                                        so.Classification == SceneClassification.RemovableClutter ||
                                        so.Classification == SceneClassification.Person ||
                                        so.Classification == SceneClassification.Reflection;

                // Precedence: Furniture protection always wins over removal permission
                if (forceUncertain)
                {
                    // Overlap, boundary touch, low confidence, or potential furniture element resolves to Uncertain
                    Cv2.Rectangle(uncertain, rect, new Scalar(255), -1);
                    Cv2.Rectangle(rawFurniture, rect, new Scalar(255), -1);
                }
                else if (isRemovableClass && so.Precedence == RegionPrecedence.RemovableScene)
                {
                    Cv2.Rectangle(removable, rect, new Scalar(255), -1);
                }
                else if (so.Classification == SceneClassification.PermanentEnvironment || so.Precedence == RegionPrecedence.PermanentEnvironment)
                {
                    // Permanent environment (e.g. wall/floor), not furniture
                }
                else
                {
                    Cv2.Rectangle(rawFurniture, rect, new Scalar(255), -1);
                }
            }
        }

        // Fallback if no components were given
        if (Cv2.CountNonZero(rawFurniture) == 0)
        {
            using var silMat = new Mat();
            Cv2.Threshold(origGray, silMat, 0, 255, ThresholdTypes.Otsu | ThresholdTypes.Binary);
            silMat.CopyTo(rawFurniture);
        }

        // Dilate to form FurnitureValidationMask with conservative expansion around boundaries (Specification 1)
        var furnitureValidationMask = new Mat();
        using var dilateKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(9, 9));
        Cv2.Dilate(rawFurniture, furnitureValidationMask, dilateKernel);

        // Boundary mask: dilated minus eroded
        var boundaryMask = new Mat();
        using var erodeKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        using var eroded = new Mat();
        Cv2.Erode(rawFurniture, eroded, erodeKernel);
        Cv2.Subtract(furnitureValidationMask, eroded, boundaryMask);
        rawFurniture.Dispose();

        // Scene mask: NOT of FurnitureValidationMask
        var sceneValidationMask = new Mat();
        Cv2.BitwiseNot(furnitureValidationMask, sceneValidationMask);

        // Removable must be outside furnitureValidationMask (unless glass reflection)
        Cv2.BitwiseAnd(removable, sceneValidationMask, removable);

        return (furnitureValidationMask, sceneValidationMask, removable, uncertain, boundaryMask);
    }

    private static double CalculateSsimMasked(Mat img1, Mat img2, Mat mask)
    {
        if (mask == null || Cv2.CountNonZero(mask) == 0)
            return CalculateSsim(img1, img2);

        const double c1 = 6.5025;
        const double c2 = 58.5225;

        using var f1 = new Mat();
        using var f2 = new Mat();
        img1.ConvertTo(f1, MatType.CV_32F);
        img2.ConvertTo(f2, MatType.CV_32F);

        using var mu1 = new Mat();
        using var mu2 = new Mat();
        Cv2.GaussianBlur(f1, mu1, new Size(11, 11), 1.5);
        Cv2.GaussianBlur(f2, mu2, new Size(11, 11), 1.5);

        using var mu1Sq = mu1.Mul(mu1);
        using var mu2Sq = mu2.Mul(mu2);
        using var mu1Mu2 = mu1.Mul(mu2);

        using var f1Sq = f1.Mul(f1);
        using var f2Sq = f2.Mul(f2);
        using var f1F2 = f1.Mul(f2);

        using var sigma1Sq = new Mat();
        using var sigma2Sq = new Mat();
        using var sigma12 = new Mat();
        Cv2.GaussianBlur(f1Sq, sigma1Sq, new Size(11, 11), 1.5);
        Cv2.Subtract(sigma1Sq, mu1Sq, sigma1Sq);

        Cv2.GaussianBlur(f2Sq, sigma2Sq, new Size(11, 11), 1.5);
        Cv2.Subtract(sigma2Sq, mu2Sq, sigma2Sq);

        Cv2.GaussianBlur(f1F2, sigma12, new Size(11, 11), 1.5);
        Cv2.Subtract(sigma12, mu1Mu2, sigma12);

        using var t1 = new Mat();
        using var t2 = new Mat();
        Cv2.Add(mu1Mu2 * 2.0, new Scalar(c1), t1);
        Cv2.Add(sigma12 * 2.0, new Scalar(c2), t2);
        using var num = t1.Mul(t2);

        using var sigSum = new Mat();
        using var den1 = new Mat();
        using var den2 = new Mat();
        Cv2.Add(mu1Sq, mu2Sq, sigSum);
        Cv2.Add(sigSum, new Scalar(c1), den1);

        Cv2.Add(sigma1Sq, sigma2Sq, sigSum);
        Cv2.Add(sigSum, new Scalar(c2), den2);

        using var den = den1.Mul(den2);
        using var ssimMap = new Mat();
        Cv2.Divide(num, den, ssimMap);

        var mean = Cv2.Mean(ssimMap, mask);
        return Math.Clamp(mean.Val0, 0.0, 1.0);
    }

    private static (double RawDiff, double NormDiff) CalculateColorMetricsMasked(Mat lab1, Mat lab2, Mat mask)
    {
        if (mask == null || Cv2.CountNonZero(mask) == 0)
            return CalculateColorMetrics(lab1, lab2);

        var mean1 = Cv2.Mean(lab1, mask);
        var mean2 = Cv2.Mean(lab2, mask);

        var dL = (mean1.Val0 - mean2.Val0) / 255.0;
        var da = (mean1.Val1 - mean2.Val1) / 255.0;
        var db = (mean1.Val2 - mean2.Val2) / 255.0;
        var rawDiff = Math.Sqrt(dL * dL + da * da + db * db);

        using var shifted2 = new Mat();
        Cv2.Subtract(lab2, new Scalar(mean2.Val0 - mean1.Val0, mean2.Val1 - mean1.Val1, mean2.Val2 - mean1.Val2), shifted2);

        using var diff = new Mat();
        Cv2.Absdiff(lab1, shifted2, diff);
        var diffMean = Cv2.Mean(diff, mask);
        var normDiff = (diffMean.Val0 + diffMean.Val1 + diffMean.Val2) / (3.0 * 255.0);

        return (rawDiff, normDiff);
    }

    public static double CalculateFurnitureStructuralColorDifference(
        Mat origLab,
        Mat alignedLab,
        Mat furnitureMask,
        FurnitureAnalysis analysis)
    {
        var (rawDiff, _) = CalculateColorMetricsMasked(origLab, alignedLab, furnitureMask);
        double maxStructuralDiff = rawDiff;

        foreach (var comp in analysis.Components)
        {
            if (!comp.IsStructural || comp.Region == null) continue;

            var rx = Math.Clamp((int)(comp.Region.X * origLab.Width), 0, origLab.Width - 1);
            var ry = Math.Clamp((int)(comp.Region.Y * origLab.Height), 0, origLab.Height - 1);
            var rw = Math.Clamp((int)(comp.Region.Width * origLab.Width), 1, origLab.Width - rx);
            var rh = Math.Clamp((int)(comp.Region.Height * origLab.Height), 1, origLab.Height - ry);
            if (rw < 8 || rh < 8) continue;

            using var sub1 = new Mat(origLab, new Rect(rx, ry, rw, rh));
            using var sub2 = new Mat(alignedLab, new Rect(rx, ry, rw, rh));
            var (cRaw, _) = CalculateColorMetrics(sub1, sub2);

            using var diffSub = new Mat();
            Cv2.Absdiff(sub1, sub2, diffSub);
            var meanDiff = Cv2.Mean(diffSub);
            var pixelDiff = (meanDiff.Val0 + meanDiff.Val1 + meanDiff.Val2) / (3.0 * 255.0);

            var cVal = Math.Max(cRaw, pixelDiff);
            if (cVal > maxStructuralDiff)
                maxStructuralDiff = cVal;
        }

        return maxStructuralDiff;
    }

    public static double CalculateMaterialSensitiveColorDifference(
        Mat origLab,
        Mat alignedLab,
        FurnitureAnalysis analysis,
        int width,
        int height)
    {
        return CalculateMaterialSensitiveColorDifference(origLab, alignedLab, analysis, width, height, out _, out _);
    }

    public static double CalculateMaterialSensitiveColorDifference(
        Mat origLab,
        Mat alignedLab,
        FurnitureAnalysis analysis,
        int width,
        int height,
        out bool hasViolation,
        out string violationReason)
    {
        double maxMaterialDiff = 0.0;
        hasViolation = false;
        violationReason = string.Empty;

        foreach (var comp in analysis.Components)
        {
            if (comp.Region == null) continue;
            var matStr = (comp.Material ?? "").ToLowerInvariant();
            var typeStr = (comp.Type ?? "").ToLowerInvariant();
            bool isWoodOrStone = matStr.Contains("wood") || matStr.Contains("walnut") || matStr.Contains("mahogany") ||
                                matStr.Contains("oak") || matStr.Contains("marble") || matStr.Contains("stone") ||
                                matStr.Contains("granite") || matStr.Contains("quartz");

            bool isStructuralWoodComponent = comp.IsStructural ||
                                             typeStr.Contains("shelf") ||
                                             typeStr.Contains("panel") ||
                                             typeStr.Contains("division") ||
                                             typeStr.Contains("door") ||
                                             typeStr.Contains("countertop");

            if (!isWoodOrStone && !isStructuralWoodComponent) continue;

            var rx = Math.Clamp((int)(comp.Region.X * width), 0, width - 1);
            var ry = Math.Clamp((int)(comp.Region.Y * height), 0, height - 1);
            var rw = Math.Clamp((int)(comp.Region.Width * width), 1, width - rx);
            var rh = Math.Clamp((int)(comp.Region.Height * height), 1, height - ry);
            if (rw < 6 || rh < 6) continue;

            var rect = new Rect(rx, ry, rw, rh);
            using var subOrig = new Mat(origLab, rect);
            using var subRest = new Mat(alignedLab, rect);

            var m1 = Cv2.Mean(subOrig);
            var m2 = Cv2.Mean(subRest);

            var a1 = m1.Val1 - 128.0;
            var b1 = m1.Val2 - 128.0;
            var a2 = m2.Val1 - 128.0;
            var b2 = m2.Val2 - 128.0;

            var chroma1 = Math.Sqrt(a1 * a1 + b1 * b1);
            var chroma2 = Math.Sqrt(a2 * a2 + b2 * b2);

            // Compute hue difference only when chroma is significant to avoid angle noise on near-neutral grays
            double normHueDiff = 0.0;
            if (chroma1 >= 8.0 && chroma2 >= 8.0)
            {
                var hue1 = Math.Atan2(b1, a1);
                var hue2 = Math.Atan2(b2, a2);
                var hueDiff = Math.Abs(hue1 - hue2);
                if (hueDiff > Math.PI) hueDiff = 2 * Math.PI - hueDiff;
                normHueDiff = hueDiff / Math.PI;
            }

            // Material distance measures chromatic alteration (Delta a, Delta b), NOT luminance illumination gain (dL)
            var da = Math.Abs(a1 - a2) / 128.0;
            var db = Math.Abs(b1 - b2) / 128.0;
            var chromaDist = Math.Sqrt(da * da + db * db);

            var compDiff = Math.Max(normHueDiff, chromaDist);

            // Phase 4F.4 Material / Color Identity Shift Detection (Part 9):
            // Original furniture: genuine cool grey / neutral grey appearance (a1 <= 1.0, b1 <= 0.8, Chroma1 <= 2.2).
            // Candidate changed it toward warm amber/brown (a2 >= 2.5, b2 >= 2.2, Chroma2 >= 3.5, delta-a >= 2.5, delta-b >= 2.0).
            // This is a physical material/color identity violation (as demonstrated by CAL06).
            var deltaA = a2 - a1;
            var deltaB = b2 - b1;
            var deltaL = (m2.Val0 - m1.Val0) * (100.0 / 255.0);
            var deltaE = Math.Sqrt(deltaL * deltaL + deltaA * deltaA + deltaB * deltaB);

            bool isCoolGreyToBrownShift = Math.Abs(a1) <= 1.0 && b1 <= 0.8 && chroma1 <= 2.2 &&
                                          a2 >= 2.5 && b2 >= 2.2 && chroma2 >= 3.5 &&
                                          deltaA >= 2.5 && deltaB >= 2.0 && deltaE >= 10.0;

            if (isCoolGreyToBrownShift)
            {
                compDiff = Math.Max(compDiff, 0.35 + (deltaE / 100.0));
                hasViolation = true;
                violationReason = $"Furniture material color identity altered: original cool/neutral grey finish (a={a1:F1}, b={b1:F1}, Chroma={chroma1:F1}) was altered to warm brown (a={a2:F1}, b={b2:F1}, Chroma={chroma2:F1}, DeltaE={deltaE:F1}).";
            }

            if (compDiff > maxMaterialDiff)
                maxMaterialDiff = compDiff;
        }
        return maxMaterialDiff;
    }

    public static double CalculateAccentColorPreservation(
        Mat origLab,
        Mat alignedLab,
        FurnitureAnalysis analysis,
        int width,
        int height)
    {
        if (analysis.AccentColors.Count == 0 || analysis.ColorLocations.Count == 0)
            return 1.0;

        double preservation = 1.0;
        foreach (var comp in analysis.Components)
        {
            if (comp.IsStructural && comp.Region != null)
            {
                var rx = Math.Clamp((int)(comp.Region.X * width), 0, width - 1);
                var ry = Math.Clamp((int)(comp.Region.Y * height), 0, height - 1);
                var rw = Math.Clamp((int)(comp.Region.Width * width), 1, width - rx);
                var rh = Math.Clamp((int)(comp.Region.Height * height), 1, height - ry);
                if (rw < 6 || rh < 6) continue;

                var rect = new Rect(rx, ry, rw, rh);
                using var subOrig = new Mat(origLab, rect);
                using var subRest = new Mat(alignedLab, rect);

                var mean1 = Cv2.Mean(subOrig);
                var mean2 = Cv2.Mean(subRest);
                // Chromatic shift in a* and b* (independent of luminance L changes from exposure/dehazing)
                var da = (mean1.Val1 - mean2.Val1) / 255.0;
                var db = (mean1.Val2 - mean2.Val2) / 255.0;
                var chromaShift = Math.Sqrt(da * da + db * db);

                if (chromaShift > 0.020)
                {
                    preservation = Math.Min(preservation, Math.Max(0.0, 1.0 - (chromaShift - 0.020) * 8.0));
                }
            }
        }
        return Math.Clamp(preservation, 0.0, 1.0);
    }

    public static (
        double Coverage,
        double CanvasPercentage,
        double Scale,
        double AspectConsistency,
        double RelativeDimConsistency,
        double PerspectiveConsistency,
        double OutpaintPercentage,
        bool ExpansionOccurred,
        string Severity,
        bool ZoomOutAccepted)
    EvaluateOverlapReframing(
        Mat origRaw,
        Mat restRaw,
        RegistrationModel regModel,
        double regConfidence,
        double regScale,
        double regAspectConsistency,
        FurnitureAnalysis analysis)
    {
        double origW = origRaw.Width;
        double origH = origRaw.Height;
        double restW = restRaw.Width;
        double restH = restRaw.Height;

        var origAspect = origW / origH;
        var restAspect = restW / restH;
        var aspectDiff = Math.Abs(origAspect - restAspect) / origAspect;

        var framing = analysis.FramingAnalysis;
        bool isCropped = framing?.IsFurnitureCropped ?? false;
        var missingContext = framing?.MissingContextType ?? MissingContextType.SceneOnly;

        bool expansionOccurred = (restW > origW * 1.01) || (restH > origH * 1.01) || aspectDiff > 0.01;

        double coverage = Math.Clamp((origW * origH) / (restW * restH), 0.1, 1.0);
        double canvasPercentage = 1.0 - coverage;
        double scale = regScale;
        double aspectConsistency = regAspectConsistency;
        double relativeDimConsistency = Math.Clamp(scale, 0.0, 1.0);
        double perspectiveConsistency = regConfidence > 0 ? regConfidence : 1.0;
        double outpaintPercentage = expansionOccurred ? canvasPercentage : 0.0;
        string severity = framing?.CropSeverity.ToString() ?? "None";

        bool zoomOutAccepted = true;
        if (expansionOccurred)
        {
            if (framing == null || !framing.SafeZoomOutRecommended || !framing.IsFurnitureCropped)
            {
                // Unprompted canvas expansion / outpainting is forbidden
                zoomOutAccepted = false;
            }
            else if (missingContext == MissingContextType.FurnitureStructureCut)
            {
                // Automatic acceptance is forbidden if invisible furniture structure had to be generated
                zoomOutAccepted = false;
            }
            else if (framing?.CropSeverity == CropSeverity.Severe || framing?.CropSeverity == CropSeverity.Uncertain)
            {
                zoomOutAccepted = false;
            }
        }

        return (
            coverage,
            canvasPercentage,
            scale,
            aspectConsistency,
            relativeDimConsistency,
            perspectiveConsistency,
            outpaintPercentage,
            expansionOccurred,
            severity,
            zoomOutAccepted
        );
    }

    private static double CalculateDynamicRange(Mat gray)
    {
        int total = (int)gray.Total();
        if (total == 0) return 0.0;
        byte[] buffer = new byte[total];
        System.Runtime.InteropServices.Marshal.Copy(gray.Data, buffer, 0, total);
        var hist = new int[256];
        for (int i = 0; i < total; i++)
        {
            hist[buffer[i]]++;
        }

        int p1 = 0, p99 = 255;
        int cumSum = 0;
        bool foundP1 = false;
        for (int i = 0; i < 256; i++)
        {
            cumSum += hist[i];
            if (!foundP1 && cumSum >= total * 0.01)
            {
                p1 = i;
                foundP1 = true;
            }
            if (cumSum >= total * 0.99)
            {
                p99 = i;
                break;
            }
        }
        return Math.Max(0, p99 - p1);
    }
}
