using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Orchestration;
using OpenIMG.Application.Abstractions.Persistence;
using OpenIMG.Application.Abstractions.Storage;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Parsing;
using OpenIMG.Application.Prompts;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Entities;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Analysis;

namespace OpenIMG.Application.Orchestration;

public class ImageProcessingOrchestrator : IImageProcessingOrchestrator
{
    private readonly IImageAiProvider _aiProvider;
    private readonly ILocalImageValidator _localValidator;
    private readonly IFileSystemService _fileService;
    private readonly IImageAssetRepository _assetRepository;
    private readonly ValidationDecisionEngine _decisionEngine;
    private readonly RetryPolicy _retryPolicy;
    private readonly OpenImgOptions _options;
    private readonly ILogger<ImageProcessingOrchestrator> _logger;
    private readonly ILocalAnalysisEngine? _localAnalysisEngine;
    private readonly IAnalysisComparator? _analysisComparator;
    private readonly ILocalToFurnitureAnalysisAdapter _localToFurnitureAdapter;
    private readonly ILocalPromptCompactor _localPromptCompactor;
    private readonly IRemoteValidationPolicy _remoteValidationPolicy;
    private GeminiSessionState _sessionState = GeminiSessionState.Unknown;

    public void InvalidateSession() => _sessionState = GeminiSessionState.Invalid;

    public ImageProcessingOrchestrator(
        IImageAiProvider aiProvider,
        ILocalImageValidator localValidator,
        IFileSystemService fileService,
        IImageAssetRepository assetRepository,
        ValidationDecisionEngine decisionEngine,
        OpenImgOptions options,
        ILogger<ImageProcessingOrchestrator> logger,
        RetryPolicy? retryPolicy = null,
        ILocalAnalysisEngine? localAnalysisEngine = null,
        IAnalysisComparator? analysisComparator = null,
        ILocalToFurnitureAnalysisAdapter? localToFurnitureAdapter = null,
        IRemoteValidationPolicy? remoteValidationPolicy = null,
        ILocalPromptCompactor? localPromptCompactor = null)
    {
        _aiProvider = aiProvider;
        _localValidator = localValidator;
        _fileService = fileService;
        _assetRepository = assetRepository;
        _decisionEngine = decisionEngine;
        _options = options;
        _logger = logger;
        _retryPolicy = retryPolicy ?? new RetryPolicy(options.MaxAutomaticAttempts);
        _localAnalysisEngine = localAnalysisEngine;
        _analysisComparator = analysisComparator;
        _localToFurnitureAdapter = localToFurnitureAdapter ?? new Analysis.LocalToFurnitureAnalysisAdapter();
        _remoteValidationPolicy = remoteValidationPolicy ?? new RemoteValidationPolicy(options);
        _localPromptCompactor = localPromptCompactor ?? new Analysis.LocalPromptCompactor();
    }

    public async Task<ProcessingResult> ProcessAssetAsync(
        Project project,
        ImageAsset asset,
        Action<string>? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Starting 8-step pipeline for asset: {FileName} (ID: {AssetId})", asset.OriginalFileName, asset.Id);
        var totalSw = Stopwatch.StartNew();
        var analysisDuration = TimeSpan.Zero;

        var outputDir = project.OutputDirectory;
        var acceptedDir = Path.Combine(outputDir, "Accepted");
        var reviewDir = Path.Combine(outputDir, "Review");
        var failedDir = Path.Combine(outputDir, "Failed");
        var metadataDir = Path.Combine(outputDir, "Metadata");
        var diagnosticsDir = Path.Combine(outputDir, "Diagnostics");
        var tempDir = Path.Combine(outputDir, "Temp");

        _fileService.EnsureProjectOutputDirectories(outputDir);

        var baseName = Path.GetFileNameWithoutExtension(asset.OriginalFileName);
        var ext = Path.GetExtension(asset.OriginalFileName);

        // Step 1: Source Verification & Hashing
        progressReporter?.Invoke("Verifying source file integrity and hashing...");
        if (!File.Exists(asset.OriginalFilePath))
        {
            return FailResult(asset, RestorationFailureReason.Unknown, $"Original file does not exist: {asset.OriginalFilePath}");
        }

        var sourceHashBefore = await _fileService.ComputeSha256Async(asset.OriginalFilePath, cancellationToken);
        if (!string.IsNullOrEmpty(asset.Sha256Hash) && !string.Equals(sourceHashBefore, asset.Sha256Hash, StringComparison.OrdinalIgnoreCase))
        {
            return FailResult(asset, RestorationFailureReason.SourceIntegrityFailed, "Source file SHA-256 hash changed prior to processing!");
        }

        _fileService.NormalizeOrientation(asset.OriginalFilePath);

        // Get or create ProcessingJob
        var job = await _assetRepository.GetLatestJobForAssetAsync(asset.Id, cancellationToken)
                  ?? await _assetRepository.CreateJobAsync(asset.Id, cancellationToken);

        // Crash Recovery / Resume check:
        // Clear any incomplete attempt records from an interrupted run, and sync AttemptCount to completed attempts.
        await _assetRepository.RemoveIncompleteAttemptsAsync(job.Id, cancellationToken);
        var completedAttempts = (await _assetRepository.GetAttemptsForJobAsync(job.Id, cancellationToken))
            .Count(a => a.CompletedAt != null);

        if (asset.Status == ImageProcessingStatus.Pending && job.AttemptCount >= _options.MaxAutomaticAttempts)
        {
            job.AttemptCount = 0;
            await _assetRepository.UpdateJobAsync(job, cancellationToken);
        }
        else if (job.AttemptCount != completedAttempts)
        {
            _logger.LogInformation("Crash recovery detected for asset {FileName}: syncing AttemptCount from {OldCount} to completed attempts ({CompletedCount})",
                asset.OriginalFileName, job.AttemptCount, completedAttempts);
            job.AttemptCount = completedAttempts;
            await _assetRepository.UpdateJobAsync(job, cancellationToken);
        }

        // Step 2: Browser & AI Compatibility Check
        progressReporter?.Invoke("Checking Gemini web readiness...");
        var compat = await _aiProvider.CheckCompatibilityAsync(cancellationToken);
        if (!compat.PageLoaded || !compat.Authenticated)
        {
            _sessionState = GeminiSessionState.Invalid;
            job.Status = ImageProcessingStatus.Paused;
            job.FailureReason = RestorationFailureReason.AuthenticationRequired;
            job.ErrorMessage = "Gemini is not authenticated or page not ready.";
            await _assetRepository.UpdateJobAsync(job, cancellationToken);
            return new ProcessingResult
            {
                Success = false,
                Decision = ValidationDecision.NeedsReview,
                FailureReason = RestorationFailureReason.AuthenticationRequired,
                ErrorMessage = "Gemini session requires user sign-in."
            };
        }

        // Step 2b: Text-Only Handshake Verification (run once per valid Gemini browser session)
        if (_sessionState != GeminiSessionState.Ready)
        {
            progressReporter?.Invoke("Performing text-only handshake (OPENIMG_READY)...");
            var (handshakeSuccess, handshakeResponse) = await _aiProvider.PerformHandshakeAsync(cancellationToken);
            if (!handshakeSuccess)
            {
                _sessionState = GeminiSessionState.Invalid;
                _logger.LogError("Text-only handshake failed. Received: '{Response}'. Halting pipeline.", handshakeResponse);
                job.Status = ImageProcessingStatus.Paused;
                job.FailureReason = RestorationFailureReason.Unknown;
                job.ErrorMessage = $"Handshake failed: expected OPENIMG_READY, received: '{handshakeResponse}'.";
                await _assetRepository.UpdateJobAsync(job, cancellationToken);
                return new ProcessingResult
                {
                    Success = false,
                    Decision = ValidationDecision.NeedsReview,
                    FailureReason = RestorationFailureReason.Unknown,
                    ErrorMessage = $"Handshake failed: '{handshakeResponse}'"
                };
            }
            _sessionState = GeminiSessionState.Ready;
            _logger.LogInformation("Text-only handshake succeeded: OPENIMG_READY verified.");
        }

        // Step 3A: Local Analysis Engine (Shadow Mode in Phase 4A)
        LocalFurnitureContract? localContract = null;
        if (!string.IsNullOrWhiteSpace(job.LocalFurnitureContractJson))
        {
            try { localContract = JsonSerializer.Deserialize<LocalFurnitureContract>(job.LocalFurnitureContractJson); } catch { }
        }

        // Never reuse a cached raw/local contract under a newer authority policy.
        // This refresh is local-only and preserves the immutable original image.
        var mustRefreshLocalContract = localContract != null &&
            !string.Equals(localContract.AuthorityPolicyVersion, LocalContractConflictDetector.CurrentAuthorityPolicyVersion, StringComparison.Ordinal);
        if (mustRefreshLocalContract)
        {
            _logger.LogInformation("Refreshing stale local contract for {FileName}: authority policy {CachedVersion} -> {CurrentVersion}.",
                asset.OriginalFileName, localContract!.AuthorityPolicyVersion, LocalContractConflictDetector.CurrentAuthorityPolicyVersion);
            localContract = null;
            job.LocalFurnitureContractJson = null;
            job.FurnitureAnalysisJson = null;
            await _assetRepository.UpdateJobAsync(job, cancellationToken);
        }

        if (localContract == null && _localAnalysisEngine != null && _options.LocalAnalysisMode != LocalAnalysisMode.Disabled)
        {
            try
            {
                progressReporter?.Invoke("Running local analysis engine (Shadow Mode)...");
                _logger.LogInformation("Executing local analysis engine in {Mode} mode for {FileName}...", _options.LocalAnalysisMode, asset.OriginalFileName);
                localContract = await _localAnalysisEngine.AnalyzeAsync(asset.OriginalFilePath, cancellationToken);
                job.LocalFurnitureContractJson = JsonSerializer.Serialize(localContract);
                await _assetRepository.UpdateJobAsync(job, cancellationToken);

                var localContractJson = JsonSerializer.Serialize(localContract, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(Path.Combine(metadataDir, $"{baseName}__local_analysis.json"), localContractJson, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Local analysis encountered an error in shadow mode for {FileName}. Production pipeline unaffected.", asset.OriginalFileName);
            }
        }

        // Step 3B: Analysis Contract Determination (Local-First or Gemini Fallback)
        var analysisSource = AnalysisSource.GeminiFallback;
        FurnitureAnalysis analysis;

        if (!string.IsNullOrWhiteSpace(job.FurnitureAnalysisJson))
        {
            progressReporter?.Invoke("Loading existing furniture analysis contract...");
            analysis = FurnitureAnalysisParser.Parse(job.FurnitureAnalysisJson);
        }
        else if (_options.LocalAnalysisMode == LocalAnalysisMode.Preferred && localContract != null)
        {
            // Evaluate Phase 4B Fallback Policy
            var fallbackReport = AnalysisComparator.EvaluatePhase4BFallbacks(
                baseName,
                asset.OriginalFileName,
                localContract,
                structuralCoverage: null,
                structuralStatus: StructuralComparisonStatus.Measured,
                hardwareOverlap: null,
                hardwareStatus: HardwareComparisonStatus.Measured,
                dominantColorAgreement: null,
                furnitureRegionOverlap: null,
                furnitureStatus: FurnitureRegionComparisonStatus.Measured,
                iouClassification: FurnitureIoUClassification.EquivalentEnough);

            if (!fallbackReport.RequiresGeminiAnalysis)
            {
                // Local-First: Adapt local contract without calling Gemini Analysis
                analysisSource = AnalysisSource.Local;
                _logger.LogInformation("Local-First active: Local analysis succeeded without blocking conditions. Adapting contract for {FileName}.", asset.OriginalFileName);
                analysis = _localToFurnitureAdapter.Adapt(localContract);

                job.FurnitureAnalysisJson = JsonSerializer.Serialize(analysis);
                job.Status = ImageProcessingStatus.AnalysisCompleted;
                await _assetRepository.UpdateJobAsync(job, cancellationToken);

                var adaptedJson = JsonSerializer.Serialize(analysis, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(Path.Combine(metadataDir, $"{baseName}__analysis.json"), adaptedJson, cancellationToken);
                await File.WriteAllTextAsync(Path.Combine(metadataDir, $"{baseName}__adapted_analysis.json"), adaptedJson, cancellationToken);
            }
            else
            {
                _logger.LogInformation("Local analysis encountered blocking conditions ({Reasons}). Falling back to Gemini Structured Analysis for {FileName}.",
                    string.Join("; ", fallbackReport.BlockingReasons.Select(b => b.Code)), asset.OriginalFileName);
                analysisSource = AnalysisSource.GeminiFallback;
                analysis = await RunGeminiAnalysisAsync();
            }
        }
        else
        {
            analysis = await RunGeminiAnalysisAsync();
        }

        async Task<FurnitureAnalysis> RunGeminiAnalysisAsync()
        {
            progressReporter?.Invoke("Requesting structured furniture analysis from Gemini...");
            _logger.LogInformation("[{Timestamp}] State Transition: Asset {FileName} (ID: {AssetId}) -> Analyzing",
                DateTimeOffset.UtcNow.ToString("o"), asset.OriginalFileName, asset.Id);

            asset.Status = ImageProcessingStatus.Analyzing;
            job.Status = ImageProcessingStatus.Analyzing;
            job.CurrentStep = "Furniture Analysis";
            await _assetRepository.UpdateAsync(asset, cancellationToken);
            await _assetRepository.UpdateJobAsync(job, cancellationToken);

            try
            {
                var analysisSw = Stopwatch.StartNew();
                var analysisPrompt = PromptCompiler.BuildAnalysisPrompt(_options.AnalysisPromptVersion);
                var geminiAnalysis = await _aiProvider.AnalyzeFurnitureImageAsync(asset.OriginalFilePath, analysisPrompt, cancellationToken);
                analysisDuration = analysisSw.Elapsed;

                // Contract inspection
                _logger.LogInformation("Inspecting furniture contract for {FileName}: Type='{Type}', Components={Count}, Materials={Mats}, Colors={Colors}",
                    asset.OriginalFileName, geminiAnalysis.FurnitureType, geminiAnalysis.Components.Count,
                    string.Join(", ", geminiAnalysis.MainMaterials), string.Join(", ", geminiAnalysis.MainColors));

                if (string.IsNullOrWhiteSpace(geminiAnalysis.FurnitureType) && geminiAnalysis.Components.Count == 0)
                {
                    _logger.LogError("Furniture analysis contract is empty or invalid. Halting before restoration.");
                    await HandleFailureAsync(asset, job, RestorationFailureReason.AnalysisFailed, "Furniture contract was empty or invalid.", cancellationToken);
                    throw new InvalidOperationException("Furniture analysis contract was empty or invalid.");
                }

                job.FurnitureAnalysisJson = JsonSerializer.Serialize(geminiAnalysis);
                job.Status = ImageProcessingStatus.AnalysisCompleted;
                await _assetRepository.UpdateJobAsync(job, cancellationToken);

                _logger.LogInformation("[{Timestamp}] State Transition: Asset {FileName} (ID: {AssetId}) -> AnalysisCompleted",
                    DateTimeOffset.UtcNow.ToString("o"), asset.OriginalFileName, asset.Id);

                // Persist structured analysis contract artifact
                var analysisArtifact = new
                {
                    analysisPrompt,
                    promptVersion = _options.AnalysisPromptVersion,
                    rawGeminiResponse = geminiAnalysis.RawAnalysisJson,
                    parsedAnalysis = geminiAnalysis,
                    timestamp = DateTimeOffset.UtcNow
                };
                var analysisArtifactJson = JsonSerializer.Serialize(analysisArtifact, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(Path.Combine(metadataDir, $"{baseName}__analysis.json"), analysisArtifactJson, cancellationToken);

                // Inspection pause
                await Task.Delay(2000, cancellationToken);
                return geminiAnalysis;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Analysis failed for asset {FileName}", asset.OriginalFileName);
                await HandleFailureAsync(asset, job, RestorationFailureReason.AnalysisFailed, $"Analysis failed: {ex.Message}", cancellationToken);
                throw;
            }
        }

        // Step 3C: Shadow Mode Comparison Report
        AnalysisComparisonReport? comparisonReport = null;
        if (localContract != null && _analysisComparator != null)
        {
            try
            {
                comparisonReport = _analysisComparator.Compare(
                    baseName,
                    asset.OriginalFileName,
                    localContract.SourceSha256,
                    analysis,
                    localContract);

                job.AnalysisComparisonJson = JsonSerializer.Serialize(comparisonReport);
                await _assetRepository.UpdateJobAsync(job, cancellationToken);

                var comparisonJson = JsonSerializer.Serialize(comparisonReport, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(Path.Combine(metadataDir, $"{baseName}__analysis_comparison.json"), comparisonJson, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to generate analysis comparison report for {FileName}", asset.OriginalFileName);
            }
        }

        // Execution of Restoration Attempts (Loop up to MaxAutomaticAttempts)
        string? failureFeedback = null;
        ProcessingResult? finalResult = null;

        for (int attemptNum = job.AttemptCount + 1; attemptNum <= _options.MaxAutomaticAttempts; attemptNum++)
        {
            job.AttemptCount = attemptNum;
            _logger.LogInformation("Processing attempt {Attempt} for asset {FileName}", attemptNum, asset.OriginalFileName);

            // Step 4: Prompt Compilation
            progressReporter?.Invoke($"Compiling deterministic restoration prompt (Attempt {attemptNum})...");
            PromptCompactionReport? localCompaction = null;
            if (analysisSource == AnalysisSource.Local && localContract != null)
            {
                localCompaction = _localPromptCompactor.Compact(localContract, analysis);
                await File.WriteAllTextAsync(
                    Path.Combine(metadataDir, $"{baseName}__prompt_compaction.json"),
                    JsonSerializer.Serialize(localCompaction, new JsonSerializerOptions { WriteIndented = true }),
                    cancellationToken);
            }

            var prompt = PromptCompiler.BuildRestorationPrompt(
                analysis,
                attemptNum,
                failureFeedback,
                _options.RestorationPromptVersion,
                _options,
                analysisSource,
                localCompaction?.Assemblies,
                localCompaction?.IndividualCriticalRegionIds);

            var attempt = new RestorationAttempt
            {
                ProcessingJobId = job.Id,
                AttemptNumber = attemptNum,
                PromptVersion = _options.RestorationPromptVersion,
                RestorationPrompt = prompt,
                AnalysisSource = analysisSource,
                CreatedAt = DateTimeOffset.UtcNow
            };
            await _assetRepository.AddAttemptAsync(attempt, cancellationToken);

            // Step 5: Restoration Generation & Download
            progressReporter?.Invoke($"Generating conservative restoration via Gemini (Attempt {attemptNum})...");
            _logger.LogInformation("[{Timestamp}] State Transition: Asset {FileName} (ID: {AssetId}) -> Restoring (Attempt {Attempt})",
                DateTimeOffset.UtcNow.ToString("o"), asset.OriginalFileName, asset.Id, attemptNum);

            asset.Status = ImageProcessingStatus.Restoring;
            job.Status = ImageProcessingStatus.Restoring;
            job.CurrentStep = $"Restoration Attempt {attemptNum}";
            await _assetRepository.UpdateAsync(asset, cancellationToken);
            await _assetRepository.UpdateJobAsync(job, cancellationToken);

            string downloadedTempPath;
            TimeSpan restorationDuration = TimeSpan.Zero;
            var generationOpId = $"{asset.Id}_att{attemptNum}_{Guid.NewGuid():N}";
            var ownershipContext = new GenerationOwnershipContext
            {
                GenerationOperationId = generationOpId,
                AssetId = asset.Id.ToString(),
                ExpectedSourcePath = asset.OriginalFilePath,
                ExpectedSourceSha256 = asset.Sha256Hash
            };

            try
            {
                var restoreSw = Stopwatch.StartNew();
                downloadedTempPath = await _aiProvider.GenerateRestorationScopedAsync(asset.OriginalFilePath, prompt, tempDir, ownershipContext, cancellationToken);
                restorationDuration = restoreSw.Elapsed;
                _logger.LogInformation("[{Timestamp}] State Transition: Asset {FileName} (ID: {AssetId}) -> RestorationCompleted (Attempt {Attempt}, OpId: {OpId})",
                    DateTimeOffset.UtcNow.ToString("o"), asset.OriginalFileName, asset.Id, attemptNum, generationOpId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Restoration generation failed on attempt {Attempt} (OpId: {OpId})", attemptNum, generationOpId);
                attempt.FailureReason = RestorationFailureReason.RestorationFailed;
                attempt.FailureDetails = ex.Message;
                attempt.FinalDecision = ValidationDecision.Rejected;
                attempt.CompletedAt = DateTimeOffset.UtcNow;
                await _assetRepository.UpdateAttemptAsync(attempt, cancellationToken);
                continue;
            }

            attempt.GeneratedImagePath = downloadedTempPath;
            attempt.GeneratedSha256 = await _fileService.ComputeSha256Async(downloadedTempPath, cancellationToken);
            ownershipContext.PersistedCandidateOperationId = generationOpId;
            ownershipContext.AssertPersistenceOwnership(downloadedTempPath, attempt.GeneratedSha256, asset.Id.ToString());

            // Step 6: Local OpenCV Validation (Barrier 3)
            progressReporter?.Invoke($"Executing local OpenCV geometric & color validation (Attempt {attemptNum})...");
            _logger.LogInformation("[{Timestamp}] State Transition: Asset {FileName} (ID: {AssetId}) -> LocalValidation (Attempt {Attempt})",
                DateTimeOffset.UtcNow.ToString("o"), asset.OriginalFileName, asset.Id, attemptNum);

            asset.Status = ImageProcessingStatus.LocalValidation;
            job.Status = ImageProcessingStatus.LocalValidation;
            await _assetRepository.UpdateAsync(asset, cancellationToken);
            await _assetRepository.UpdateJobAsync(job, cancellationToken);

            var localValSw = Stopwatch.StartNew();
            var localReport = await _localValidator.ValidateAsync(
                asset.OriginalFilePath,
                downloadedTempPath,
                analysis,
                diagnosticsDir,
                $"{baseName}__openimg_v{attemptNum}",
                cancellationToken);
            var localValidationDuration = localValSw.Elapsed;

            attempt.LocalValidationReportJson = JsonSerializer.Serialize(localReport);

            var localDecision = _decisionEngine.EvaluateLocalReport(localReport, out var localEvidences);
            _logger.LogInformation("Attempt {Attempt} Local Decision: {Decision}", attemptNum, localDecision);

            // Phase 4D: Remote Validation Policy Evaluation
            var remotePolicyResult = _remoteValidationPolicy.Evaluate(
                localReport,
                localDecision,
                localContract,
                analysisRisk: null);

            _logger.LogInformation("Attempt {Attempt} Remote Validation Policy: Requirement={Requirement}, Reasons=[{Reasons}]",
                attemptNum, remotePolicyResult.Requirement, string.Join(", ", remotePolicyResult.Reasons));

            // Determine if Remote Gemini Comparative Validation (Barrier 4) should execute
            bool shouldRunRemoteValidation;
            bool remoteValidationSkipped = false;

            if (_options.ComparativeValidationMode == ComparativeValidationMode.Conditional)
            {
                shouldRunRemoteValidation = remotePolicyResult.Requirement == RemoteValidationRequirement.Required;
                remoteValidationSkipped = remotePolicyResult.Requirement == RemoteValidationRequirement.NotRequired;
            }
            else if (_options.ComparativeValidationMode == ComparativeValidationMode.Always)
            {
                // Always mode runs remote validation on any Accepted attempt (legacy behavior)
                shouldRunRemoteValidation = localDecision == ValidationDecision.Accepted;
            }
            else // Shadow mode (default for Phase 4D)
            {
                // Shadow mode records what conditional policy would do, while executing baseline behavior
                shouldRunRemoteValidation = localDecision == ValidationDecision.Accepted;
            }

            GeminiValidationReport? remoteReport = null;
            ValidationDecision combinedDecision = localDecision;
            var allEvidences = localEvidences;
            TimeSpan remoteValidationDuration = TimeSpan.Zero;

            // Step 7: Remote Gemini Validation (Barrier 4)
            if (shouldRunRemoteValidation)
            {
                progressReporter?.Invoke($"Performing comparative Gemini validation (Attempt {attemptNum})...");
                _logger.LogInformation("[{Timestamp}] State Transition: Asset {FileName} (ID: {AssetId}) -> RemoteValidation (Attempt {Attempt})",
                    DateTimeOffset.UtcNow.ToString("o"), asset.OriginalFileName, asset.Id, attemptNum);

                asset.Status = ImageProcessingStatus.RemoteValidation;
                job.Status = ImageProcessingStatus.RemoteValidation;
                await _assetRepository.UpdateAsync(asset, cancellationToken);
                await _assetRepository.UpdateJobAsync(job, cancellationToken);

                try
                {
                    var remoteSw = Stopwatch.StartNew();
                    var compPrompt = PromptCompiler.BuildComparativeValidationPrompt(_options.ValidationPromptVersion);
                    remoteReport = await _aiProvider.ValidateRestorationAsync(asset.OriginalFilePath, downloadedTempPath, compPrompt, cancellationToken);
                    remoteValidationDuration = remoteSw.Elapsed;
                    attempt.GeminiValidationReportJson = JsonSerializer.Serialize(remoteReport);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Gemini comparative validation failed for attempt {Attempt}", attemptNum);
                    remoteReport = new GeminiValidationReport
                    {
                        Decision = "UNCERTAIN",
                        Notes = $"Comparative validation error: {ex.Message}"
                    };
                }

                var allowSemanticResolution = _options.ComparativeValidationMode == ComparativeValidationMode.Conditional;
                combinedDecision = _decisionEngine.CombineDecisions(localDecision, remoteReport, out allEvidences, localEvidences, allowSemanticResolution);
            }
            else
            {
                _logger.LogInformation("Attempt {Attempt} Gemini remote validation not run (Requirement: {Requirement}, Mode: {Mode}).",
                    attemptNum, remotePolicyResult.Requirement, _options.ComparativeValidationMode);

                combinedDecision = localDecision;
                allEvidences = localEvidences;

                // Calibration-only developer option: collect Barrier 4 evidence without altering local decision or production gating
                if (_options.RunRemoteValidationForCalibration && _options.ComparativeValidationMode != ComparativeValidationMode.Conditional)
                {
                    try
                    {
                        progressReporter?.Invoke($"Collecting calibration-only comparative Gemini validation (Attempt {attemptNum})...");
                        _logger.LogInformation("Collecting calibration-only comparative Gemini validation for attempt {Attempt}", attemptNum);
                        var compPrompt = PromptCompiler.BuildComparativeValidationPrompt(_options.ValidationPromptVersion);
                        var calibRemoteReport = await _aiProvider.ValidateRestorationAsync(asset.OriginalFilePath, downloadedTempPath, compPrompt, cancellationToken);
                        attempt.CalibrationRemoteValidationJson = JsonSerializer.Serialize(calibRemoteReport);
                        _logger.LogInformation("Attempt {Attempt} Calibration Remote Validation Decision: {Decision}", attemptNum, calibRemoteReport.Decision);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Calibration remote validation failed for attempt {Attempt}", attemptNum);
                    }
                }
            }

            // Quota Accounting & Remote Validation Telemetry
            attempt.GeminiStructuredAnalysisUsed = (analysisSource == AnalysisSource.GeminiFallback);
            attempt.GeminiRestorationUsed = true;
            attempt.GeminiComparativeValidationUsed = (remoteReport != null && !remoteValidationSkipped);
            attempt.GeminiOperationsTotal = (attempt.GeminiStructuredAnalysisUsed ? 1 : 0) +
                                            (attempt.GeminiRestorationUsed ? 1 : 0) +
                                            (attempt.GeminiComparativeValidationUsed ? 1 : 0);
            attempt.RemoteValidationSkipped = remoteValidationSkipped;
            attempt.RemoteValidationSkipReason = remoteValidationSkipped ? "LowRiskLocalAcceptance" : null;
            attempt.RemoteValidationRequirement = remotePolicyResult.Requirement.ToString();
            attempt.RemoteValidationReasonsJson = JsonSerializer.Serialize(remotePolicyResult.Reasons.Select(r => r.ToString()));

            attempt.FinalDecision = combinedDecision;
            attempt.CompletedAt = DateTimeOffset.UtcNow;
            await _assetRepository.UpdateAttemptAsync(attempt, cancellationToken);

            // Step 8: Final Safeguard & Persistence
            progressReporter?.Invoke("Running final source integrity safeguard check...");
            var sourceHashAfter = await _fileService.ComputeSha256Async(asset.OriginalFilePath, cancellationToken);
            if (!string.Equals(sourceHashBefore, sourceHashAfter, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogCritical("CRITICAL: Original file was modified during processing! {FilePath}", asset.OriginalFilePath);
                throw new InvalidOperationException($"CRITICAL SECURITY VIOLATION: Source photograph {asset.OriginalFilePath} hash altered during execution!");
            }

            // Evaluate Retry Policy
            var retryEval = _retryPolicy.EvaluateRetry(attemptNum, combinedDecision, localReport, remoteReport, allEvidences);

            // Move files to target destination
            string finalImagePath;
            string targetFolder;

            if (combinedDecision == ValidationDecision.Accepted)
            {
                targetFolder = acceptedDir;
                asset.Status = ImageProcessingStatus.Accepted;
                job.Status = ImageProcessingStatus.Accepted;
            }
            else if (combinedDecision == ValidationDecision.NeedsReview || !retryEval.ShouldRetry)
            {
                // Non-retryable rejection (uncertainty, homography, conflict, or attempts exhausted) routes strictly to Review
                targetFolder = reviewDir;
                asset.Status = ImageProcessingStatus.NeedsReview;
                job.Status = ImageProcessingStatus.NeedsReview;
            }
            else
            {
                // Actionable failure with retries remaining
                targetFolder = failedDir;
                asset.Status = ImageProcessingStatus.Failed;
                job.Status = ImageProcessingStatus.Failed;
            }

            _logger.LogInformation("[{Timestamp}] State Transition: Asset {FileName} (ID: {AssetId}) -> {FinalStatus} (Attempt {Attempt}, Decision: {Decision})",
                DateTimeOffset.UtcNow.ToString("o"), asset.OriginalFileName, asset.Id, asset.Status, attemptNum, combinedDecision);

            var destFileName = $"{baseName}__openimg_v{attemptNum}{ext}";
            finalImagePath = Path.Combine(targetFolder, destFileName);
            File.Copy(downloadedTempPath, finalImagePath, overwrite: true);

            // Save sidecar metadata
            var sidecarData = new
            {
                sourceFileName = asset.OriginalFileName,
                sourceOriginalPath = asset.OriginalFilePath,
                sourceSha256 = sourceHashBefore,
                generatedSha256 = attempt.GeneratedSha256,
                analysis,
                attemptNumber = attemptNum,
                promptVersion = attempt.PromptVersion,
                localValidation = localReport,
                remoteValidation = remoteReport,
                evidences = allEvidences,
                finalDecision = combinedDecision.ToString(),
                retryReason = retryEval.Reason.ToString(),
                retryExplanation = retryEval.Explanation,
                remoteValidationRouting = new
                {
                    requirement = remotePolicyResult.Requirement.ToString(),
                    reasons = remotePolicyResult.Reasons.Select(r => r.ToString()).ToList(),
                    wouldCallGemini = remotePolicyResult.WouldCallGemini,
                    explanation = remotePolicyResult.Explanation,
                    mode = _options.ComparativeValidationMode.ToString()
                },
                quotaAccounting = new
                {
                    geminiStructuredAnalysisUsed = attempt.GeminiStructuredAnalysisUsed,
                    geminiRestorationUsed = attempt.GeminiRestorationUsed,
                    geminiComparativeValidationUsed = attempt.GeminiComparativeValidationUsed,
                    geminiOperationsTotal = attempt.GeminiOperationsTotal,
                    remoteValidationSkipped = attempt.RemoteValidationSkipped,
                    remoteValidationSkipReason = attempt.RemoteValidationSkipReason
                },
                manualApproval = false,
                timestamp = DateTimeOffset.UtcNow
            };

            await _fileService.SaveSidecarMetadataAsync(metadataDir, $"{baseName}__openimg", sidecarData, cancellationToken);

            if (attemptNum == 1)
            {
                var effectiveRemoteReport = remoteReport ?? (!string.IsNullOrEmpty(attempt.CalibrationRemoteValidationJson)
                    ? JsonSerializer.Deserialize<GeminiValidationReport>(attempt.CalibrationRemoteValidationJson)
                    : null);

                await TryPreserveCalibrationFirstAttemptAsync(
                    asset,
                    attempt,
                    analysis,
                    localReport,
                    effectiveRemoteReport,
                    localDecision,
                    combinedDecision,
                    diagnosticsDir,
                    sourceHashBefore,
                    analysisDuration,
                    restorationDuration,
                    localValidationDuration,
                    remoteValidationDuration,
                    totalSw.Elapsed,
                    localContract,
                    comparisonReport,
                    cancellationToken);
            }

            await _assetRepository.UpdateAsync(asset, cancellationToken);
            await _assetRepository.UpdateJobAsync(job, cancellationToken);

            finalResult = new ProcessingResult
            {
                Success = combinedDecision == ValidationDecision.Accepted,
                Decision = combinedDecision,
                AttemptNumber = attemptNum,
                OutputPath = finalImagePath,
                MetadataPath = Path.Combine(metadataDir, $"{baseName}__openimg.json"),
                GeneratedSha256 = attempt.GeneratedSha256,
                Evidences = allEvidences,
                RemoteValidationRequirement = remotePolicyResult.Requirement,
                RemoteValidationReasons = remotePolicyResult.Reasons,
                RemoteValidationSkipped = remoteValidationSkipped,
                GeminiOperationsTotal = attempt.GeminiOperationsTotal
            };

            if (combinedDecision == ValidationDecision.Accepted || !retryEval.ShouldRetry)
            {
                if (!retryEval.ShouldRetry && combinedDecision != ValidationDecision.Accepted)
                {
                    _logger.LogInformation("Attempt {Attempt} will not be retried. Reason: {Reason} ({Explanation})",
                        attemptNum, retryEval.Reason, retryEval.Explanation);
                }
                break;
            }

            failureFeedback = retryEval.CorrectiveConstraint;
            _logger.LogInformation("Automatic retry approved for attempt {NextAttempt} ({Reason}). Corrective constraint: {Constraint}",
                attemptNum + 1, retryEval.Reason, failureFeedback);
        }

        progressReporter?.Invoke($"Finished processing {asset.OriginalFileName}: {finalResult?.Decision}");
        if (finalResult == null)
        {
            asset.Status = ImageProcessingStatus.Failed;
            await _assetRepository.UpdateAsync(asset, cancellationToken);
            return FailResult(asset, RestorationFailureReason.Unknown, "No attempts produced a valid result.");
        }
        return finalResult;
    }

    private ProcessingResult FailResult(ImageAsset asset, RestorationFailureReason reason, string message)
    {
        asset.Status = ImageProcessingStatus.Failed;
        return new ProcessingResult
        {
            Success = false,
            Decision = ValidationDecision.Rejected,
            FailureReason = reason,
            ErrorMessage = message
        };
    }

    private async Task<ProcessingResult> HandleFailureAsync(
        ImageAsset asset,
        ProcessingJob job,
        RestorationFailureReason reason,
        string message,
        CancellationToken cancellationToken)
    {
        asset.Status = ImageProcessingStatus.Failed;
        job.Status = ImageProcessingStatus.Failed;
        job.FailureReason = reason;
        job.ErrorMessage = message;
        await _assetRepository.UpdateAsync(asset, cancellationToken);
        await _assetRepository.UpdateJobAsync(job, cancellationToken);

        return new ProcessingResult
        {
            Success = false,
            Decision = ValidationDecision.Rejected,
            FailureReason = reason,
            ErrorMessage = message
        };
    }

    private async Task TryPreserveCalibrationFirstAttemptAsync(
        ImageAsset asset,
        RestorationAttempt attempt,
        FurnitureAnalysis analysis,
        LocalValidationReport localReport,
        GeminiValidationReport? remoteReport,
        ValidationDecision localDecision,
        ValidationDecision combinedDecision,
        string diagnosticsDir,
        string sourceHashBefore,
        TimeSpan analysisDuration,
        TimeSpan restorationDuration,
        TimeSpan localValidationDuration,
        TimeSpan remoteValidationDuration,
        TimeSpan totalDuration,
        LocalFurnitureContract? localContract,
        AnalysisComparisonReport? comparisonReport,
        CancellationToken cancellationToken)
    {
        try
        {
            string current = Directory.GetCurrentDirectory();
            while (!string.IsNullOrEmpty(current) && !File.Exists(Path.Combine(current, "OpenIMG.slnx")))
            {
                var parent = Directory.GetParent(current);
                if (parent == null) break;
                current = parent.FullName;
            }

            var manifestPath = Path.Combine(current, "calibration", "phase3", "calibration_manifest.json");
            if (File.Exists(manifestPath))
            {
                var manifestText = await File.ReadAllTextAsync(manifestPath, cancellationToken);
                var items = JsonSerializer.Deserialize<List<CalibrationManifestItem>>(manifestText);
                var matched = items?.FirstOrDefault(i =>
                    string.Equals(i.SourceSha256, sourceHashBefore, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(i.SourceFileName, asset.OriginalFileName, StringComparison.OrdinalIgnoreCase));
                if (matched != null && !string.IsNullOrEmpty(attempt.GeneratedImagePath))
                {
                    var calRoot = Path.Combine(current, "calibration");
                    await Phase3CalibrationService.PreserveCalibrationAttemptAsync(
                        calRoot,
                        matched.CalibrationId,
                        asset.OriginalFileName,
                        asset.OriginalFilePath,
                        sourceHashBefore,
                        attempt.RestorationPrompt,
                        attempt.GeneratedImagePath,
                        attempt.GeneratedSha256 ?? string.Empty,
                        analysis,
                        localReport,
                        remoteReport,
                        localDecision,
                        combinedDecision,
                        diagnosticsDir,
                        analysisDuration,
                        restorationDuration,
                        localValidationDuration,
                        remoteValidationDuration,
                        totalDuration,
                        _options,
                        cancellationToken);

                    if (localContract != null)
                    {
                        await Phase3CalibrationService.PreserveLocalAnalysisAsync(
                            calRoot,
                            matched.CalibrationId,
                            localContract,
                            comparisonReport,
                            cancellationToken);
                    }

                    _logger.LogInformation("Phase 3 calibration preserved for {CalId}: {FileName}", matched.CalibrationId, asset.OriginalFileName);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to preserve Phase 3 calibration artifacts for {FileName}", asset.OriginalFileName);
        }
    }
}
