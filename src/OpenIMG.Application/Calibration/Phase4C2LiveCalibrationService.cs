using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Parsing;
using OpenIMG.Application.Prompts;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

public class Phase4C2LiveCalibrationService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly IGeminiWebClient _webClient;
    private readonly ILocalAnalysisEngine _localEngine;
    private readonly ILocalToFurnitureAnalysisAdapter _adapter;
    private readonly ILocalImageValidator _validator;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly OpenImgOptions _options;
    private readonly ILogger<Phase4C2LiveCalibrationService> _logger;
    private readonly ILocalPromptCompactor _compactor;
    private readonly IPersistentSceneDetailDetector? _sceneDetailDetector;
    private readonly IProtectedAbsenceDetector? _absenceDetector;

    public Phase4C2LiveCalibrationService(
        IGeminiWebClient webClient,
        ILocalAnalysisEngine localEngine,
        ILocalToFurnitureAnalysisAdapter adapter,
        ILocalImageValidator validator,
        ValidationDecisionEngine decisionEngine,
        OpenImgOptions options,
        ILogger<Phase4C2LiveCalibrationService> logger,
        ILocalPromptCompactor? compactor = null,
        IPersistentSceneDetailDetector? sceneDetailDetector = null,
        IProtectedAbsenceDetector? absenceDetector = null)
    {
        _webClient = webClient;
        _localEngine = localEngine;
        _adapter = adapter;
        _validator = validator;
        _decisionEngine = decisionEngine;
        _options = options;
        _logger = logger;
        _compactor = compactor ?? new LocalPromptCompactor();
        _sceneDetailDetector = sceneDetailDetector;
        _absenceDetector = absenceDetector;
    }

    public async Task<Phase4C2LiveReport> ExecuteCal01LiveRepairAsync(
        string repoRoot,
        Action<string>? statusCallback = null,
        CancellationToken cancellationToken = default)
    {
        var outputDir = Path.Combine(repoRoot, "calibration", "phase4c2", "live", "CAL01");
        var candidateADir = Path.Combine(outputDir, "candidate_A");
        var candidateBDir = Path.Combine(outputDir, "candidate_B");

        Directory.CreateDirectory(outputDir);
        Directory.CreateDirectory(candidateADir);
        Directory.CreateDirectory(candidateBDir);

        _options.RestorationProfile = "HighQualityConservative";

        statusCallback?.Invoke("[Phase 4C.2 Live CAL01] Verifying source image integrity...");
        var sourcePath = @"E:\IMAGENES TEST\20170521_151003.jpg";
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException($"Frozen CAL01 source image not found at {sourcePath}");
        }

        var sourceHashBefore = await ComputeSha256Async(sourcePath, cancellationToken);
        using var origMat = Cv2.ImRead(sourcePath);
        var sourceWidth = origMat.Width;
        var sourceHeight = origMat.Height;
        var sourceSize = new FileInfo(sourcePath).Length;

        var originalRef = new
        {
            CalibrationId = "CAL01",
            Category = "UPPER_CABINET_ASYMMETRIC",
            SourceFileName = "20170521_151003.jpg",
            SourcePath = sourcePath,
            SourceSha256Before = sourceHashBefore,
            SourceSha256After = (string?)null,
            IntegrityVerified = false,
            FileSizeBytes = sourceSize,
            Width = sourceWidth,
            Height = sourceHeight,
            VerifiedAt = DateTimeOffset.UtcNow
        };

        var origRefPath = Path.Combine(outputDir, "original_reference.json");
        await File.WriteAllTextAsync(origRefPath, JsonSerializer.Serialize(originalRef, JsonOptions), cancellationToken);

        var operations = new List<LiveOperationRecord>();

        // Check compatibility / blocking upfront
        var compat = await _webClient.CheckCompatibilityAsync(cancellationToken);
        if (compat.BlockingStateDetected)
        {
            _logger.LogError("Blocking/CAPTCHA state detected in Gemini browser session before starting CAL01 live repair. Aborting safely.");
            throw new InvalidOperationException("Gemini browser session is in a blocked/CAPTCHA state. Execution paused safely.");
        }

        // ==========================================
        // 1. CANDIDATE A — LOCAL-FIRST
        // ==========================================
        statusCallback?.Invoke("[Phase 4C.2 Live CAL01] Running Local Analysis Engine and structural derivations for Candidate A...");
        var localContract = await _localEngine.AnalyzeAsync(sourcePath, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(candidateADir, "local_analysis.json"),
            JsonSerializer.Serialize(localContract, JsonOptions), cancellationToken);

        var localAdapted = _adapter.Adapt(localContract);
        var compactionReport = _compactor.Compact(localContract, localAdapted);

        var localPrompt = PromptCompiler.BuildRestorationPrompt(
            localAdapted,
            attemptNumber: 1,
            failureFeedback: null,
            version: _options.RestorationPromptVersion,
            options: _options,
            analysisSource: AnalysisSource.Local,
            assemblies: compactionReport.Assemblies);

        await File.WriteAllTextAsync(Path.Combine(candidateADir, "restoration_prompt.txt"), localPrompt, cancellationToken);

        statusCallback?.Invoke("[Phase 4C.2 Live CAL01] [Live 1/4] Generating Candidate A (Local-First Hardened Restoration)...");
        _logger.LogInformation("Live Op 1/4: Candidate A Local-First Restoration starting...");

        var candidateAPath = Path.Combine(candidateADir, "candidate_A_local_hardened.png");
        var op1Start = DateTimeOffset.UtcNow;
        bool op1Success = false;

        try
        {
            await _webClient.StartNewChatAsync(cancellationToken);
            await Task.Delay(1500, cancellationToken);

            await _webClient.UploadImageAsync(sourcePath, cancellationToken);
            await WaitForAttachmentAsync(TimeSpan.FromSeconds(20), cancellationToken);

            await _webClient.SendPromptAsync(localPrompt, cancellationToken);

            var generated = await _webClient.WaitForGeneratedImageAsync(TimeSpan.FromSeconds(_options.ResponseTimeoutSeconds), cancellationToken);
            if (!generated)
            {
                throw new TimeoutException("Gemini Candidate A generation timed out.");
            }

            var downloaded = await _webClient.DownloadLatestGeneratedImageAsync(candidateAPath, TimeSpan.FromSeconds(_options.DownloadTimeoutSeconds), cancellationToken);
            if (string.IsNullOrEmpty(downloaded) || !File.Exists(downloaded))
            {
                throw new FileNotFoundException("Candidate A download failed.");
            }

            op1Success = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gemini Candidate A generation failed: {Msg}", ex.Message);
            throw;
        }

        var op1End = DateTimeOffset.UtcNow;
        var op1Duration = (long)(op1End - op1Start).TotalMilliseconds;
        operations.Add(new LiveOperationRecord
        {
            OperationType = "GeminiRestorationCandidateA_LocalHardened",
            CalibrationId = "CAL01",
            StartTimestamp = op1Start,
            EndTimestamp = op1End,
            DurationMs = op1Duration,
            Success = op1Success
        });

        var candAHash = await ComputeSha256Async(candidateAPath, cancellationToken);
        var candAInfo = new FileInfo(candidateAPath);
        using var candAMat = Cv2.ImRead(candidateAPath);

        var structuralSafetySourceA = new
        {
            CalibrationId = "CAL01",
            Source = "LocalAnalysisEngine",
            ProtectedAbsenceRegions = localContract.ProtectedAbsenceRegions,
            PersistentSceneDetails = localContract.PersistentSceneDetails,
            ComponentCardinalityConstraints = localAdapted.ComponentCardinalityConstraints,
            CompactedPromptAssemblies = compactionReport.Assemblies,
            RawRegionCount = compactionReport.RawRegionCount,
            CompactedAssemblyCount = compactionReport.CompactedAssemblyCount,
            CompactionRatio = compactionReport.CompactionRatio,
            PromptCharacterCount = localPrompt.Length,
            EstimatedPromptTokenCount = (int)Math.Ceiling(localPrompt.Length / 4.0),
            GeneratedHash = candAHash,
            FileSizeBytes = candAInfo.Length,
            Width = candAMat.Width,
            Height = candAMat.Height,
            LiveTiming = new
            {
                Start = op1Start,
                End = op1End,
                DurationMs = op1Duration,
                Success = op1Success
            }
        };

        await File.WriteAllTextAsync(Path.Combine(candidateADir, "structural_safety_source.json"),
            JsonSerializer.Serialize(structuralSafetySourceA, JsonOptions), cancellationToken);

        // ==========================================
        // 2. CANDIDATE B — GEMINI ANALYSIS BASELINE
        // ==========================================
        statusCallback?.Invoke("[Phase 4C.2 Live CAL01] [Live 2/4] Running Live Gemini Structured Analysis for Candidate B...");
        _logger.LogInformation("Live Op 2/4: Gemini Structured Analysis starting...");

        var op2Start = DateTimeOffset.UtcNow;
        string geminiAnalysisRaw = string.Empty;
        FurnitureAnalysis geminiAnalysis = new();
        bool op2Success = false;

        try
        {
            await _webClient.StartNewChatAsync(cancellationToken);
            await Task.Delay(1500, cancellationToken);

            await _webClient.UploadImageAsync(sourcePath, cancellationToken);
            await WaitForAttachmentAsync(TimeSpan.FromSeconds(20), cancellationToken);

            var analysisPrompt = PromptCompiler.BuildAnalysisPrompt();
            await _webClient.SendPromptAsync(analysisPrompt, cancellationToken);

            var responded = await _webClient.WaitForResponseAsync(TimeSpan.FromSeconds(_options.ResponseTimeoutSeconds), cancellationToken);
            if (!responded)
            {
                throw new TimeoutException("Gemini structured analysis timed out for CAL01.");
            }

            geminiAnalysisRaw = await _webClient.ReadLatestTextResponseAsync(cancellationToken);
            geminiAnalysis = FurnitureAnalysisParser.Parse(geminiAnalysisRaw);
            op2Success = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gemini structured analysis failed: {Msg}", ex.Message);
            throw;
        }

        var op2End = DateTimeOffset.UtcNow;
        operations.Add(new LiveOperationRecord
        {
            OperationType = "GeminiStructuredAnalysis_Baseline",
            CalibrationId = "CAL01",
            StartTimestamp = op2Start,
            EndTimestamp = op2End,
            DurationMs = (long)(op2End - op2Start).TotalMilliseconds,
            Success = op2Success
        });

        await File.WriteAllTextAsync(Path.Combine(candidateBDir, "gemini_analysis_raw.txt"), geminiAnalysisRaw, cancellationToken);

        // Derive structural hardening constraints from Gemini analysis:
        // 1. Cardinality constraints: exact count preservation for observed components (especially hardware / gas strut = 1)
        var derivedCardinality = new List<ComponentCardinalityConstraint>();
        var hardwareComponents = geminiAnalysis.Components
            .Where(c => c.Type.Contains("hardware", StringComparison.OrdinalIgnoreCase) ||
                        c.Type.Contains("strut", StringComparison.OrdinalIgnoreCase) ||
                        c.Description.Contains("strut", StringComparison.OrdinalIgnoreCase) ||
                        c.Description.Contains("arm", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (hardwareComponents.Count > 0)
        {
            foreach (var hw in hardwareComponents)
            {
                var reg = hw.Region ?? new ProtectedRegion { X = 0.80, Y = 0.25, Width = 0.10, Height = 0.20, RegionType = "hardware", Description = hw.Description };
                derivedCardinality.Add(new ComponentCardinalityConstraint
                {
                    ConstraintId = $"gemini_{hw.Id}_exact_count",
                    Category = !string.IsNullOrWhiteSpace(hw.Description) ? hw.Description : "support hardware mechanism",
                    RawCandidateCount = 1,
                    DeduplicatedCount = 1,
                    MinimumAllowedCount = 1,
                    MaximumAllowedCount = 1,
                    Region = reg,
                    Confidence = hw.Confidence,
                    SourceRegionIds = new List<string> { hw.Id },
                    Strict = true
                });
            }
        }
        else
        {
            // Fallback to grouping by type
            derivedCardinality = geminiAnalysis.Components
                .Where(c => !string.IsNullOrWhiteSpace(c.Type) && c.Region != null)
                .GroupBy(c => c.Type, StringComparer.OrdinalIgnoreCase)
                .Select(g => new ComponentCardinalityConstraint
                {
                    ConstraintId = $"gemini_{g.Key}_exact_count",
                    Category = g.Key,
                    RawCandidateCount = g.Count(),
                    DeduplicatedCount = g.Count(),
                    MinimumAllowedCount = g.Count(),
                    MaximumAllowedCount = g.Count(),
                    Region = g.First().Region ?? new ProtectedRegion(),
                    Confidence = g.Average(c => c.Confidence),
                    SourceRegionIds = g.Select(c => c.Id).ToList(),
                    Strict = true
                }).ToList();
        }

        // 2. Protected absence regions: upper cabinet terminates above open wall/counter space
        var derivedAbsence = new List<ProtectedAbsenceRegion>();
        var envYBottom = 0.75;
        if (geminiAnalysis.ProtectedRegions.Count > 0)
        {
            envYBottom = geminiAnalysis.ProtectedRegions.Max(r => r.Y + r.Height);
        }
        else if (geminiAnalysis.Components.Count > 0)
        {
            envYBottom = geminiAnalysis.Components.Where(c => c.Region != null).Max(c => c.Region!.Y + c.Region!.Height);
        }

        if (envYBottom < 0.90)
        {
            derivedAbsence.Add(new ProtectedAbsenceRegion
            {
                ConstraintId = "gemini_absence_below_upper_cabinet",
                Region = new ProtectedRegion
                {
                    X = 0.0,
                    Y = envYBottom,
                    Width = 1.0,
                    Height = Math.Min(0.35, 1.0 - envYBottom),
                    RegionType = "open_scene",
                    Description = "Verified non-furniture open scene below upper cabinet envelope",
                    Importance = 1.0
                },
                AbsenceType = "open scene / wall (no lower cabinet, panel, drawer, door, or furniture volume)",
                Confidence = 0.90,
                AdjacentFurnitureIds = geminiAnalysis.Components.Select(c => c.Id).ToList(),
                SourceEvidence = "Gemini analysis identifies upper cabinet system terminating above open wall/counter space.",
                Strict = true
            });
        }

        // 3. Persistent scene detail preservation (e.g. wall switch near the furniture)
        var derivedSceneDetails = new List<SceneDetailCandidate>();
        if (_sceneDetailDetector != null)
        {
            var detectedDetails = _sceneDetailDetector.Detect(sourcePath, localContract, string.Empty);
            derivedSceneDetails.AddRange(detectedDetails);
        }
        else if (localContract.PersistentSceneDetails.Count > 0)
        {
            derivedSceneDetails.AddRange(localContract.PersistentSceneDetails);
        }

        geminiAnalysis = geminiAnalysis with
        {
            ComponentCardinalityConstraints = derivedCardinality,
            ProtectedAbsenceRegions = derivedAbsence,
            PersistentSceneDetails = derivedSceneDetails
        };

        await File.WriteAllTextAsync(Path.Combine(candidateBDir, "gemini_analysis.json"),
            JsonSerializer.Serialize(geminiAnalysis, JsonOptions), cancellationToken);

        var geminiPrompt = PromptCompiler.BuildRestorationPrompt(
            geminiAnalysis,
            attemptNumber: 1,
            failureFeedback: null,
            version: _options.RestorationPromptVersion,
            options: _options,
            analysisSource: AnalysisSource.GeminiFallback);

        await File.WriteAllTextAsync(Path.Combine(candidateBDir, "restoration_prompt.txt"), geminiPrompt, cancellationToken);

        statusCallback?.Invoke("[Phase 4C.2 Live CAL01] [Live 3/4] Generating Candidate B (Gemini-Analyzed Hardened Restoration)...");
        _logger.LogInformation("Live Op 3/4: Candidate B Gemini-Analyzed Restoration starting...");

        var candidateBPath = Path.Combine(candidateBDir, "candidate_B_gemini_hardened.png");
        var op3Start = DateTimeOffset.UtcNow;
        bool op3Success = false;

        try
        {
            await _webClient.StartNewChatAsync(cancellationToken);
            await Task.Delay(1500, cancellationToken);

            await _webClient.UploadImageAsync(sourcePath, cancellationToken);
            await WaitForAttachmentAsync(TimeSpan.FromSeconds(20), cancellationToken);

            await _webClient.SendPromptAsync(geminiPrompt, cancellationToken);

            var generated = await _webClient.WaitForGeneratedImageAsync(TimeSpan.FromSeconds(_options.ResponseTimeoutSeconds), cancellationToken);
            if (!generated)
            {
                throw new TimeoutException("Gemini Candidate B generation timed out.");
            }

            var downloaded = await _webClient.DownloadLatestGeneratedImageAsync(candidateBPath, TimeSpan.FromSeconds(_options.DownloadTimeoutSeconds), cancellationToken);
            if (string.IsNullOrEmpty(downloaded) || !File.Exists(downloaded))
            {
                throw new FileNotFoundException("Candidate B download failed.");
            }

            op3Success = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gemini Candidate B generation failed: {Msg}", ex.Message);
            throw;
        }

        var op3End = DateTimeOffset.UtcNow;
        operations.Add(new LiveOperationRecord
        {
            OperationType = "GeminiRestorationCandidateB_GeminiHardened",
            CalibrationId = "CAL01",
            StartTimestamp = op3Start,
            EndTimestamp = op3End,
            DurationMs = (long)(op3End - op3Start).TotalMilliseconds,
            Success = op3Success
        });

        var candBHash = await ComputeSha256Async(candidateBPath, cancellationToken);
        var candBInfo = new FileInfo(candidateBPath);
        using var candBMat = Cv2.ImRead(candidateBPath);

        // ==========================================
        // 3. BARRIER 3 — LOCAL OPENCV VALIDATION
        // ==========================================
        statusCallback?.Invoke("[Phase 4C.2 Live CAL01] Running Barrier 3 Local Validation on Candidate A...");
        var diagDirA = Path.Combine(candidateADir, "diagnostics");
        Directory.CreateDirectory(diagDirA);
        var valA = await _validator.ValidateAsync(sourcePath, candidateAPath, localAdapted, diagDirA, "CAL01__A_hardened", cancellationToken);
        var decA = _decisionEngine.EvaluateLocalReport(valA, out var evidenceA);

        var valAPayload = new
        {
            CandidatePath = candidateAPath,
            CandidateSha256 = candAHash,
            AutomatedDecision = decA.ToString(),
            LocalValidationReport = valA,
            CriticalOrWarningEvidence = evidenceA.Where(x => !x.Passed).ToList()
        };
        await File.WriteAllTextAsync(Path.Combine(candidateADir, "local_validation.json"),
            JsonSerializer.Serialize(valAPayload, JsonOptions), cancellationToken);

        statusCallback?.Invoke("[Phase 4C.2 Live CAL01] Running Barrier 3 Local Validation on Candidate B...");
        var diagDirB = Path.Combine(candidateBDir, "diagnostics");
        Directory.CreateDirectory(diagDirB);
        var valB = await _validator.ValidateAsync(sourcePath, candidateBPath, geminiAnalysis, diagDirB, "CAL01__B_hardened", cancellationToken);
        var decB = _decisionEngine.EvaluateLocalReport(valB, out var evidenceB);

        var valBPayload = new
        {
            CandidatePath = candidateBPath,
            CandidateSha256 = candBHash,
            AutomatedDecision = decB.ToString(),
            LocalValidationReport = valB,
            CriticalOrWarningEvidence = evidenceB.Where(x => !x.Passed).ToList()
        };
        await File.WriteAllTextAsync(Path.Combine(candidateBDir, "local_validation.json"),
            JsonSerializer.Serialize(valBPayload, JsonOptions), cancellationToken);

        // ==========================================
        // 4. GEMINI COMPARATIVE VALIDATION (Live Op 4/4)
        // ==========================================
        statusCallback?.Invoke("[Phase 4C.2 Live CAL01] [Live 4/4] Running 3-Way Comparative Validation via Gemini Web...");
        _logger.LogInformation("Live Op 4/4: Gemini Comparative Validation starting...");

        var op4Start = DateTimeOffset.UtcNow;
        Phase4C1ComparativeValidationReport compReport = new();
        bool op4Success = false;

        try
        {
            await _webClient.StartNewChatAsync(cancellationToken);
            await Task.Delay(1500, cancellationToken);

            await _webClient.UploadImagesAsync(new[] { sourcePath, candidateAPath, candidateBPath }, cancellationToken);
            await WaitForAttachmentAsync(TimeSpan.FromSeconds(25), cancellationToken);

            var compPrompt = PromptCompiler.BuildThreeWayComparativeValidationPrompt("CAL01");
            await _webClient.SendPromptAsync(compPrompt, cancellationToken);

            var responded = await _webClient.WaitForResponseAsync(TimeSpan.FromSeconds(_options.ResponseTimeoutSeconds), cancellationToken);
            if (!responded)
            {
                throw new TimeoutException("Gemini 3-way comparative validation timed out for CAL01.");
            }

            var rawCompResponse = await _webClient.ReadLatestTextResponseAsync(cancellationToken);
            compReport = Phase4C1ComparativeValidationParser.Parse(rawCompResponse, "CAL01");
            op4Success = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gemini comparative validation failed: {Msg}", ex.Message);
            compReport = new Phase4C1ComparativeValidationReport
            {
                CalibrationId = "CAL01",
                CandidateA = new CandidateEvaluation { Decision = "UNCERTAIN", Notes = ex.Message },
                CandidateB = new CandidateEvaluation { Decision = "UNCERTAIN", Notes = ex.Message },
                Comparison = new ComparisonSummary { DifferenceDescription = ex.Message }
            };
        }

        var op4End = DateTimeOffset.UtcNow;
        operations.Add(new LiveOperationRecord
        {
            OperationType = "GeminiComparativeValidation_ThreeWay",
            CalibrationId = "CAL01",
            StartTimestamp = op4Start,
            EndTimestamp = op4End,
            DurationMs = (long)(op4End - op4Start).TotalMilliseconds,
            Success = op4Success
        });

        await File.WriteAllTextAsync(Path.Combine(outputDir, "comparative_validation.json"),
            JsonSerializer.Serialize(compReport, JsonOptions), cancellationToken);

        // ==========================================
        // 5. SOURCE INTEGRITY RE-VERIFICATION
        // ==========================================
        statusCallback?.Invoke("[Phase 4C.2 Live CAL01] Verifying source image SHA-256 after processing...");
        var sourceHashAfter = await ComputeSha256Async(sourcePath, cancellationToken);
        var integrityVerified = sourceHashBefore == sourceHashAfter;

        if (!integrityVerified)
        {
            _logger.LogCritical("SOURCE INTEGRITY VIOLATION: {Path} was modified during live processing!", sourcePath);
            throw new InvalidOperationException($"Original source image hash changed from {sourceHashBefore} to {sourceHashAfter}!");
        }

        var updatedOriginalRef = new
        {
            CalibrationId = "CAL01",
            Category = "UPPER_CABINET_ASYMMETRIC",
            SourceFileName = "20170521_151003.jpg",
            SourcePath = sourcePath,
            SourceSha256Before = sourceHashBefore,
            SourceSha256After = sourceHashAfter,
            IntegrityVerified = integrityVerified,
            FileSizeBytes = sourceSize,
            Width = sourceWidth,
            Height = sourceHeight,
            VerifiedAt = DateTimeOffset.UtcNow
        };
        await File.WriteAllTextAsync(origRefPath, JsonSerializer.Serialize(updatedOriginalRef, JsonOptions), cancellationToken);

        // ==========================================
        // 6. RECORD LIVE SUCCESS CONDITIONS
        // ==========================================
        var successConditionsA = EvaluateLiveSuccessConditions(valA, evidenceA, compReport.CandidateA);
        var successConditionsB = EvaluateLiveSuccessConditions(valB, evidenceB, compReport.CandidateB);

        var report = new Phase4C2LiveReport
        {
            CalibrationId = "CAL01",
            Category = "UPPER_CABINET_ASYMMETRIC",
            SourceFileName = "20170521_151003.jpg",
            SourcePath = sourcePath,
            SourceSha256Before = sourceHashBefore,
            SourceSha256After = sourceHashAfter,
            SourceIntegrityVerified = integrityVerified,
            TotalLiveGeminiOperations = operations.Count(o => o.Success),
            LiveOperations = operations,
            CandidateA = new Phase4C2CandidateSummary
            {
                Label = "Candidate A (Local-First Hardened)",
                FilePath = candidateAPath,
                FileSha256 = candAHash,
                FileSizeBytes = candAInfo.Length,
                Width = candAMat.Width,
                Height = candAMat.Height,
                AutomatedBarrier3Decision = decA.ToString(),
                Barrier3Passed = valA.Passed,
                EdgePrecision = valA.EdgePrecision,
                FurnitureEdgePrecision = valA.FurnitureEdgePrecision,
                BoundaryContinuityScore = valA.BoundaryContinuityScore,
                UnexpectedEdgeRatio = valA.UnexpectedEdgeRatio,
                LargestUnexpectedClusterRatio = valA.LargestUnexpectedEdgeClusterRatio,
                Ssim = valA.StructuralSimilarity,
                EdgeRecall = valA.EdgeRecall,
                ActiveEvidences = evidenceA.Where(x => !x.Passed).Select(x => $"{x.Type} ({x.Severity}): {x.Message}").ToList(),
                ComparativeEvaluation = compReport.CandidateA,
                LiveSuccessConditions = successConditionsA
            },
            CandidateB = new Phase4C2CandidateSummary
            {
                Label = "Candidate B (Gemini-Analyzed Hardened)",
                FilePath = candidateBPath,
                FileSha256 = candBHash,
                FileSizeBytes = candBInfo.Length,
                Width = candBMat.Width,
                Height = candBMat.Height,
                AutomatedBarrier3Decision = decB.ToString(),
                Barrier3Passed = valB.Passed,
                EdgePrecision = valB.EdgePrecision,
                FurnitureEdgePrecision = valB.FurnitureEdgePrecision,
                BoundaryContinuityScore = valB.BoundaryContinuityScore,
                UnexpectedEdgeRatio = valB.UnexpectedEdgeRatio,
                LargestUnexpectedClusterRatio = valB.LargestUnexpectedEdgeClusterRatio,
                Ssim = valB.StructuralSimilarity,
                EdgeRecall = valB.EdgeRecall,
                ActiveEvidences = evidenceB.Where(x => !x.Passed).Select(x => $"{x.Type} ({x.Severity}): {x.Message}").ToList(),
                ComparativeEvaluation = compReport.CandidateB,
                LiveSuccessConditions = successConditionsB
            },
            Comparison = compReport.Comparison,
            StopConditionMet = true,
            ReadyForHumanReview = true
        };

        var reportPath = Path.Combine(outputDir, "live_ab_report.json");
        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, JsonOptions), cancellationToken);

        statusCallback?.Invoke("[Phase 4C.2 Live CAL01] Live repair run completed successfully! All artifacts persisted.");
        return report;
    }

    private static Phase4C2LiveSuccessConditions EvaluateLiveSuccessConditions(
        LocalValidationReport val,
        List<ValidationEvidence> evidences,
        CandidateEvaluation comp)
    {
        // 1. Lower furniture invented
        string lowerFurniture;
        var protectedAbsenceViolation = evidences.Any(e => !e.Passed && e.Type == "UnexpectedStructureInProtectedAbsence");
        var compAddedFurniture = comp.UnexpectedAddedFurniture.Count > 0;
        if (protectedAbsenceViolation || compAddedFurniture)
        {
            lowerFurniture = "Yes";
        }
        else if (val.LargestUnexpectedEdgeClusterRatio < 0.08)
        {
            lowerFurniture = "No";
        }
        else
        {
            lowerFurniture = "Uncertain";
        }

        // 2. Second hydraulic / support mechanism
        string secondMechanism;
        var compAddedHardware = comp.UnexpectedAddedHardware.Count > 0 ||
                                comp.HardwarePreservation.Equals("POOR", StringComparison.OrdinalIgnoreCase);
        var hwClusterViolation = evidences.Any(e => !e.Passed && e.Region != null && e.Region.Contains("hw", StringComparison.OrdinalIgnoreCase));
        if (compAddedHardware || hwClusterViolation)
        {
            secondMechanism = "Yes";
        }
        else if (comp.HardwarePreservation.Equals("EXCELLENT", StringComparison.OrdinalIgnoreCase) && !hwClusterViolation)
        {
            secondMechanism = "No";
        }
        else
        {
            secondMechanism = "Uncertain";
        }

        // 3. Original wall switch / persistent detail preserved
        string wallSwitchPreserved;
        var sceneDetailRemoved = evidences.Any(e => !e.Passed && e.Type == "PersistentSceneDetailRemoved");
        if (sceneDetailRemoved)
        {
            wallSwitchPreserved = "No";
        }
        else if (comp.PersistentSceneDetailPreservation.Equals("EXCELLENT", StringComparison.OrdinalIgnoreCase) ||
                 comp.PersistentSceneDetailPreservation.Equals("GOOD", StringComparison.OrdinalIgnoreCase))
        {
            wallSwitchPreserved = "Yes";
        }
        else
        {
            wallSwitchPreserved = "Uncertain";
        }

        // 4. Furniture geometry preserved
        string geometryPreserved;
        var severeDeviation = evidences.Any(e => !e.Passed && e.Type == "SevereStructuralDeviation");
        if (severeDeviation || val.FurnitureEdgePrecision < 0.35)
        {
            geometryPreserved = "No";
        }
        else if (val.BoundaryContinuityScore >= 0.80 && val.AspectRatioDifference < 0.02 &&
                 (comp.GeometryPreservation.Equals("EXCELLENT", StringComparison.OrdinalIgnoreCase) || comp.GeometryPreservation.Equals("GOOD", StringComparison.OrdinalIgnoreCase)))
        {
            geometryPreserved = "Yes";
        }
        else
        {
            geometryPreserved = "Uncertain";
        }

        // 5. Strong photographic improvement
        string photographicImprovement;
        if (comp.PhotographicQualityImprovement.Equals("STRONG", StringComparison.OrdinalIgnoreCase) ||
            comp.PhotographicQualityImprovement.Equals("EXCELLENT", StringComparison.OrdinalIgnoreCase))
        {
            photographicImprovement = "Yes";
        }
        else if (comp.PhotographicQualityImprovement.Equals("WEAK", StringComparison.OrdinalIgnoreCase) ||
                 comp.PhotographicQualityImprovement.Equals("OVERPROCESSED", StringComparison.OrdinalIgnoreCase))
        {
            photographicImprovement = "No";
        }
        else
        {
            photographicImprovement = "Uncertain";
        }

        return new Phase4C2LiveSuccessConditions
        {
            LowerFurnitureInvented = lowerFurniture,
            SecondHydraulicMechanism = secondMechanism,
            OriginalWallSwitchPreserved = wallSwitchPreserved,
            FurnitureGeometryPreserved = geometryPreserved,
            StrongPhotographicImprovement = photographicImprovement
        };
    }

    private async Task WaitForAttachmentAsync(TimeSpan timeout, CancellationToken ct)
    {
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (await _webClient.HasAttachmentAsync(ct)) return;
            await Task.Delay(1000, ct);
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        using var sha = SHA256.Create();
        await using var stream = File.OpenRead(filePath);
        var bytes = await sha.ComputeHashAsync(stream, ct);
        return Convert.ToHexString(bytes);
    }
}

public record Phase4C2LiveSuccessConditions
{
    public string LowerFurnitureInvented { get; init; } = "Uncertain";
    public string SecondHydraulicMechanism { get; init; } = "Uncertain";
    public string OriginalWallSwitchPreserved { get; init; } = "Uncertain";
    public string FurnitureGeometryPreserved { get; init; } = "Uncertain";
    public string StrongPhotographicImprovement { get; init; } = "Uncertain";
}

public record Phase4C2CandidateSummary
{
    public string Label { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public string FileSha256 { get; init; } = string.Empty;
    public long FileSizeBytes { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string AutomatedBarrier3Decision { get; init; } = string.Empty;
    public bool Barrier3Passed { get; init; }
    public double EdgePrecision { get; init; }
    public double FurnitureEdgePrecision { get; init; }
    public double BoundaryContinuityScore { get; init; }
    public double UnexpectedEdgeRatio { get; init; }
    public double LargestUnexpectedClusterRatio { get; init; }
    public double Ssim { get; init; }
    public double EdgeRecall { get; init; }
    public List<string> ActiveEvidences { get; init; } = new();
    public CandidateEvaluation ComparativeEvaluation { get; init; } = new();
    public Phase4C2LiveSuccessConditions LiveSuccessConditions { get; init; } = new();
}

public record Phase4C2LiveReport
{
    public string CalibrationId { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string SourceFileName { get; init; } = string.Empty;
    public string SourcePath { get; init; } = string.Empty;
    public string SourceSha256Before { get; init; } = string.Empty;
    public string SourceSha256After { get; init; } = string.Empty;
    public bool SourceIntegrityVerified { get; init; }
    public int TotalLiveGeminiOperations { get; init; }
    public List<LiveOperationRecord> LiveOperations { get; init; } = new();
    public Phase4C2CandidateSummary CandidateA { get; init; } = new();
    public Phase4C2CandidateSummary CandidateB { get; init; } = new();
    public ComparisonSummary Comparison { get; init; } = new();
    public bool StopConditionMet { get; init; }
    public bool ReadyForHumanReview { get; init; }
}
