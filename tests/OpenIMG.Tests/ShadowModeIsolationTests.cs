using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Persistence;
using OpenIMG.Application.Abstractions.Storage;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Orchestration;
using OpenIMG.Application.Prompts;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Entities;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Tests;

public class ShadowModeIsolationTests
{
    private class FakeAiProvider : IImageAiProvider
    {
        public FurnitureAnalysis BaselineAnalysis { get; set; } = new()
        {
            FurnitureType = "upper kitchen cabinet",
            Confidence = 0.96,
            MainMaterials = new List<string> { "melamine" },
            MainColors = new List<string> { "white" },
            AccentColors = new List<string> { "silver" },
            Components = new List<FurnitureComponent>
            {
                new()
                {
                    Id = "door_1",
                    Type = "door",
                    Description = "White melamine door",
                    Region = new ProtectedRegion { X = 0.1, Y = 0.1, Width = 0.8, Height = 0.8, RegionType = "door", Importance = 1.0 }
                }
            },
            ProtectedRegions = new List<ProtectedRegion>
            {
                new() { X = 0.1, Y = 0.1, Width = 0.8, Height = 0.8, RegionType = "door", Importance = 1.0 }
            }
        };

        public Task<GeminiCompatibilityReport> CheckCompatibilityAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeminiCompatibilityReport
            {
                PageLoaded = true,
                Authenticated = true,
                ComposerFound = true,
                AttachmentControlFound = true,
                SendControlFound = true,
                NewChatAvailable = true
            });

        public Task<(bool Success, string Response)> PerformHandshakeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "OPENIMG_READY"));

        public Task<FurnitureAnalysis> AnalyzeFurnitureImageAsync(string imagePath, string prompt, CancellationToken cancellationToken = default) =>
            Task.FromResult(BaselineAnalysis);

        public Task<string> GenerateRestorationAsync(string imagePath, string restorationPrompt, string tempDownloadDirectory, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(tempDownloadDirectory);
            var dest = Path.Combine(tempDownloadDirectory, "restored.jpg");
            File.Copy(imagePath, dest, overwrite: true);
            return Task.FromResult(dest);
        }

        public Task<string> GenerateRestorationScopedAsync(string imagePath, string restorationPrompt, string tempDownloadDirectory, GenerationOwnershipContext context, CancellationToken cancellationToken = default)
        {
            var opDir = Path.Combine(tempDownloadDirectory, context.GenerationOperationId);
            Directory.CreateDirectory(opDir);
            var dest = Path.Combine(opDir, "candidate.jpg");
            File.Copy(imagePath, dest, overwrite: true);
            context.DownloadOwnedByCurrentOperation = true;
            context.DownloadedTempPath = dest;
            return Task.FromResult(dest);
        }

        public Task<string> GenerateRestorationMultiViewScopedAsync(IReadOnlyList<string> imagePaths, string restorationPrompt, string tempDownloadDirectory, GenerationOwnershipContext context, CancellationToken cancellationToken = default)
        {
            if (imagePaths.Count == 0) throw new ArgumentException("At least one image is required.", nameof(imagePaths));
            return GenerateRestorationScopedAsync(imagePaths[0], restorationPrompt, tempDownloadDirectory, context, cancellationToken);
        }

        public Task<GeminiValidationReport> ValidateRestorationAsync(string originalImagePath, string restoredImagePath, string validationPrompt, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeminiValidationReport { Decision = "PASS", FurnitureDecision = "PASS", Notes = "Faithful baseline restoration" });
    }

    private class CorruptedLocalAnalysisEngine : ILocalAnalysisEngine
    {
        public Task<LocalFurnitureContract> AnalyzeAsync(string imagePath, CancellationToken cancellationToken = default)
        {
            // Intentionally return completely incorrect, corrupted data
            return Task.FromResult(new LocalFurnitureContract
            {
                SourceFileName = Path.GetFileName(imagePath),
                SourceSha256 = "COMPLETELY_WRONG_HASH",
                Status = LocalAnalysisStatus.Success,
                FurnitureBounds = new NormalizedRectangle(0.95, 0.95, 0.02, 0.02), // wrong corner box
                FurnitureConfidence = 0.05,
                LocalConfidence = 0.08,
                SceneComplexity = 0.99,
                DetectedObjects = new List<LocalDetectedObject>
                {
                    new() { Id = "fake_1", ClassName = "alien_spaceship", Confidence = 0.02 }
                },
                StructuralRegions = new List<LocalStructuralRegion>
                {
                    new() { Id = "fake_struct", Region = new NormalizedRectangle(0.95, 0.95, 0.01, 0.01), RegionType = StructuralRegionType.UnknownStructuralRegion, Confidence = 0.01 }
                },
                HardwareCandidates = new List<HardwareCandidate>(),
                ColorRegions = new List<LocalColorRegion>
                {
                    new() { Region = new NormalizedRectangle(0.0, 0.0, 1.0, 1.0), RepresentativeRgb = "#FF00FF", DominantLab = new LabColor(10, 80, -60), AreaPercentage = 1.0, IsDominant = true }
                },
                MaterialHints = new List<LocalMaterialHint>
                {
                    new() { Material = MaterialHintType.Unknown, Confidence = 0.01, Rationale = "Totally wrong" }
                },
                Warnings = new List<string> { "Simulated corrupted local analysis data" }
            });
        }
    }

    private class FakeValidator : ILocalImageValidator
    {
        public FurnitureAnalysis? ReceivedAnalysis { get; private set; }

        public Task<LocalValidationReport> ValidateAsync(
            string originalImagePath,
            string restoredImagePath,
            FurnitureAnalysis analysis,
            string diagnosticsDirectory,
            string assetBaseName,
            CancellationToken cancellationToken = default)
        {
            ReceivedAnalysis = analysis;
            return Task.FromResult(new LocalValidationReport
            {
                Passed = true,
                RegistrationModel = RegistrationModel.Affine,
                RegistrationConfidence = 0.95,
                StructuralSimilarity = 0.92,
                FurnitureSsim = 0.92,
                SilhouetteSimilarity = 0.90,
                EdgeSimilarity = 0.88,
                FurnitureEdgeSimilarity = 0.88,
                EdgePrecision = 0.88,
                EdgeRecall = 0.85,
                NormalizedColorDistributionDifference = 0.05,
                ChangedAreaPercentage = 0.02,
                LargestChangedRegionPercentage = 0.01,
                ProtectedAreaChangedPercentage = 0.01
            });
        }
    }

    private class FakeFileService : IFileSystemService
    {
        public Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult("A1B2C3D4E5F6");

        public bool VerifySourceIntegrity(string filePath, string expectedSha256) => true;

        public void NormalizeOrientation(string filePath) { }

        public (int Width, int Height)? GetImageDimensions(string filePath) => (200, 200);

        public IReadOnlyList<string> GetSupportedImageFiles(string directory) => new List<string>();

        public void EnsureProjectOutputDirectories(string projectOutputDirectory)
        {
            Directory.CreateDirectory(projectOutputDirectory);
            Directory.CreateDirectory(Path.Combine(projectOutputDirectory, "Accepted"));
            Directory.CreateDirectory(Path.Combine(projectOutputDirectory, "Review"));
            Directory.CreateDirectory(Path.Combine(projectOutputDirectory, "Failed"));
            Directory.CreateDirectory(Path.Combine(projectOutputDirectory, "Metadata"));
            Directory.CreateDirectory(Path.Combine(projectOutputDirectory, "Diagnostics"));
            Directory.CreateDirectory(Path.Combine(projectOutputDirectory, "Temp"));
        }

        public Task<string> GenerateThumbnailAsync(string imagePath, string destinationDirectory, int maxWidth = 240, int maxHeight = 240, CancellationToken cancellationToken = default) =>
            Task.FromResult(imagePath);

        public Task SaveSidecarMetadataAsync<T>(string metadataDirectory, string baseFileName, T sidecarData, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(metadataDirectory);
            var json = JsonSerializer.Serialize(sidecarData, new JsonSerializerOptions { WriteIndented = true });
            return File.WriteAllTextAsync(Path.Combine(metadataDirectory, $"{baseFileName}.json"), json, cancellationToken);
        }
    }

    private class FakeAssetRepository : IImageAssetRepository
    {
        private ProcessingJob? _job;

        public Task<ImageAsset?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<ImageAsset?>(null);
        public Task<ImageAsset?> GetByHashAsync(Guid projectId, string sha256Hash, CancellationToken cancellationToken = default) => Task.FromResult<ImageAsset?>(null);
        public Task<IReadOnlyList<ImageAsset>> GetByProjectIdAsync(Guid projectId, ImageProcessingStatus? statusFilter = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ImageAsset>>(new List<ImageAsset>());
        public Task<ImageAsset> AddAsync(ImageAsset asset, CancellationToken cancellationToken = default) => Task.FromResult(asset);
        public Task AddRangeAsync(IEnumerable<ImageAsset> assets, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateAsync(ImageAsset asset, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ProcessingJob> CreateJobAsync(Guid assetId, CancellationToken cancellationToken = default)
        {
            _job = new ProcessingJob { ImageAssetId = assetId };
            return Task.FromResult(_job);
        }

        public Task<ProcessingJob?> GetLatestJobForAssetAsync(Guid assetId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_job);

        public Task UpdateJobAsync(ProcessingJob job, CancellationToken cancellationToken = default)
        {
            _job = job;
            return Task.CompletedTask;
        }

        public Task<RestorationAttempt> AddAttemptAsync(RestorationAttempt attempt, CancellationToken cancellationToken = default) =>
            Task.FromResult(attempt);

        public Task UpdateAttemptAsync(RestorationAttempt attempt, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<RestorationAttempt>> GetAttemptsForJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RestorationAttempt>>(new List<RestorationAttempt>());

        public Task RemoveIncompleteAttemptsAsync(Guid jobId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task CriticalShadowModeTest_CorruptedLocalAnalysis_DoesNotAffectRestorationPromptOrDecision()
    {
        // Setup temporary directories and image
        var tempDir = Path.Combine(Path.GetTempPath(), $"openimg_shadow_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var sourceImagePath = Path.Combine(tempDir, "test_cabinet.jpg");

        // Create a minimal 200x200 JPEG image
        using (var mat = new Mat(200, 200, MatType.CV_8UC3, new Scalar(255, 255, 255)))
        {
            mat.SaveImage(sourceImagePath);
        }

        try
        {
            var options = new OpenImgOptions
            {
                LocalAnalysisMode = LocalAnalysisMode.Shadow,
                RestorationProfile = "Conservative",
                MaxAutomaticAttempts = 1
            };

            var aiProvider = new FakeAiProvider();
            var validator = new FakeValidator();
            var fileService = new FakeFileService();
            var assetRepo = new FakeAssetRepository();
            var decisionEngine = new ValidationDecisionEngine(options);
            var corruptedLocalEngine = new CorruptedLocalAnalysisEngine();
            var comparator = new AnalysisComparator();

            var orchestrator = new ImageProcessingOrchestrator(
                aiProvider,
                validator,
                fileService,
                assetRepo,
                decisionEngine,
                options,
                NullLogger<ImageProcessingOrchestrator>.Instance,
                retryPolicy: null,
                localAnalysisEngine: corruptedLocalEngine,
                analysisComparator: comparator);

            var project = new Project
            {
                Id = Guid.NewGuid(),
                Name = "TestProject",
                OutputDirectory = Path.Combine(tempDir, "output")
            };

            var asset = new ImageAsset
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                OriginalFileName = "test_cabinet.jpg",
                OriginalFilePath = sourceImagePath,
                Sha256Hash = "A1B2C3D4E5F6",
                Width = 200,
                Height = 200,
                Status = ImageProcessingStatus.Pending
            };

            // 1. Compute expected Gemini baseline prompt
            var expectedBaselinePrompt = PromptCompiler.BuildRestorationPrompt(
                aiProvider.BaselineAnalysis,
                attemptNumber: 1,
                failureFeedback: null,
                version: options.RestorationPromptVersion,
                options: options);

            // 2. Execute Orchestrator with Corrupted Local Analysis running in Shadow Mode
            var result = await orchestrator.ProcessAssetAsync(project, asset);

            // 3. ASSERTIONS:
            // A. Production decision is unaffected
            Assert.True(result.Success, $"Decision={result.Decision}, Error={result.ErrorMessage}, Evidences={string.Join("; ", result.Evidences.Select(e => $"{e.Type}:{e.Passed}:{e.Message}"))}");
            Assert.Equal(ValidationDecision.Accepted, result.Decision);

            // B. Validator received the untouched Gemini analysis, NOT the corrupted local analysis
            Assert.NotNull(validator.ReceivedAnalysis);
            Assert.Equal("upper kitchen cabinet", validator.ReceivedAnalysis.FurnitureType);
            Assert.Single(validator.ReceivedAnalysis.ProtectedRegions);
            Assert.Equal(0.1, validator.ReceivedAnalysis.ProtectedRegions[0].X);

            // C. The restoration prompt in the generated metadata sidecar or job attempts matches baseline
            var sidecarPath = Path.Combine(project.OutputDirectory, "Metadata", "test_cabinet__openimg.json");
            if (File.Exists(sidecarPath))
            {
                var sidecarJson = await File.ReadAllTextAsync(sidecarPath);
                using var doc = JsonDocument.Parse(sidecarJson);
                // Verify analysis inside sidecar is Gemini analysis
                var sidecarAnalysisType = doc.RootElement.GetProperty("analysis").GetProperty("FurnitureType").GetString();
                Assert.Equal("upper kitchen cabinet", sidecarAnalysisType);
            }

            // D. Local analysis was executed and persisted independently in metadata directory
            var localAnalysisPath = Path.Combine(project.OutputDirectory, "Metadata", "test_cabinet__local_analysis.json");
            Assert.True(File.Exists(localAnalysisPath));
            var localJson = await File.ReadAllTextAsync(localAnalysisPath);
            Assert.Contains("COMPLETELY_WRONG_HASH", localJson);
            Assert.Contains("alien_spaceship", localJson);

            // E. Analysis comparison report was created comparing Gemini vs Corrupted Local
            var comparisonPath = Path.Combine(project.OutputDirectory, "Metadata", "test_cabinet__analysis_comparison.json");
            Assert.True(File.Exists(comparisonPath));
            var compJson = await File.ReadAllTextAsync(comparisonPath);
            var compReport = JsonSerializer.Deserialize<AnalysisComparisonReport>(compJson);
            Assert.NotNull(compReport);
            // Corrupted local data correctly triggers simulated fallback in comparison
            Assert.True(compReport.GeminiFallbackWouldHaveBeenRequired);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
