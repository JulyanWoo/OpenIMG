using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;
using OpenIMG.App.Browser;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Unit)]
public sealed class GptDirectRestorationPilotTests
{
    [Fact]
    public void CaseSelectionAllowsOnlyTheFrozenCalibrationCases()
    {
        Assert.Equal(
            Enumerable.Range(1, 10).Select(index => $"CAL{index:00}"),
            GptDirectRestorationPilotService.ValidateCaseSelection(null));
        Assert.Equal(
            new[] { "CAL08", "CAL02" },
            GptDirectRestorationPilotService.ValidateCaseSelection(["cal08", "CAL02"]));
    }

    [Theory]
    [InlineData("../../CAL01")]
    [InlineData("CAL11")]
    public void CaseSelectionRejectsUnknownOrPathLikeIds(string caseId)
    {
        Assert.Throws<ArgumentException>(() =>
            GptDirectRestorationPilotService.ValidateCaseSelection([caseId]));
    }

    [Fact]
    public async Task DirectPilotUsesTheFrozenOriginalAndExactGeminiPromptWithOneAttachment()
    {
        using var fixture = new PilotFixture();
        var prompt = "Restore this source with strong photographic improvement.\r\nPreserve the furniture exactly.";
        fixture.WriteCase("CAL01", prompt, expectedSourceHash: null);
        var generatedPath = fixture.WriteGeneratedImage();
        var gpt = new FakeGptWebClient(generatedPath);
        var service = fixture.CreateService(gpt);

        var result = await service.RunAsync(fixture.RepoRoot, ["CAL01"]);

        Assert.Equal(1, result.CasesCompleted);
        Assert.Equal(0, result.GeminiOperationsTotal);
        Assert.Single(gpt.UploadedImages);
        Assert.Equal(fixture.SourcePath("CAL01"), gpt.UploadedImages[0]);
        Assert.Equal(new[] { prompt }, gpt.SubmittedPrompts);
        Assert.Equal(1, gpt.SingleImageUploadCalls);
        Assert.Equal(1, gpt.SubmissionCallCount);
        Assert.Equal(1, gpt.ImageWaitCallCount);
        Assert.True(File.Exists(Path.Combine(result.OutputRoot, "CAL01", "gpt_direct.png")));

        var operation = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(result.OutputRoot, "CAL01", "gpt_operation_telemetry.json")));
        Assert.Equal(1, operation.RootElement.GetProperty("ExpectedAttachmentCount").GetInt32());
        Assert.True(operation.RootElement.GetProperty("PromptSubmitted").GetBoolean());
        Assert.Equal("Completed", operation.RootElement.GetProperty("Status").GetString());
    }

    [Fact]
    public async Task SourceHashMismatchStopsBeforeAnyGptReadinessOrUploadCall()
    {
        using var fixture = new PilotFixture();
        fixture.WriteCase("CAL01", "frozen prompt", expectedSourceHash: new string('0', 64));
        var gpt = new FakeGptWebClient(fixture.WriteGeneratedImage());
        var service = fixture.CreateService(gpt);

        var result = await service.RunAsync(fixture.RepoRoot, ["CAL01"]);

        Assert.Equal(0, result.CasesCompleted);
        Assert.Equal(0, gpt.ReadinessCallCount);
        Assert.Equal(0, gpt.SingleImageUploadCalls);
        Assert.Equal(0, gpt.SubmissionCallCount);
        Assert.Equal("InputOwnershipFailed", result.CaseResults.Single().Status);
    }

    [Fact]
    public async Task FailedReadinessCheckpointDoesNotTriggerAnAutomaticRetry()
    {
        using var fixture = new PilotFixture();
        fixture.WriteCase("CAL01", "frozen prompt", expectedSourceHash: null);
        var gpt = new FakeGptWebClient(fixture.WriteGeneratedImage(), new GptWebReadinessResult
        {
            AuthenticationState = "Authenticated",
            FailureStage = "DomUnavailable",
            FailureReason = "Composer not detected."
        });
        var service = fixture.CreateService(gpt);

        var first = await service.RunAsync(fixture.RepoRoot, ["CAL01"]);
        var resumed = await service.RunAsync(fixture.RepoRoot, ["CAL01"]);

        Assert.Equal("ReadinessFailed", first.CaseResults.Single().Status);
        Assert.Equal("ReadinessFailed", resumed.CaseResults.Single().Status);
        Assert.Equal(1, gpt.ReadinessCallCount);
        Assert.Equal(0, gpt.SingleImageUploadCalls);
        Assert.Equal(0, gpt.SubmissionCallCount);
    }

    private sealed class PilotFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "openimg-gpt-direct-tests", Guid.NewGuid().ToString("N"));

        public string RepoRoot => _root;
        public string SourcePath(string caseId) => Path.Combine(_root, "sources", caseId + ".png");

        public PilotFixture()
        {
            Directory.CreateDirectory(_root);
        }

        public void WriteCase(string caseId, string prompt, string? expectedSourceHash)
        {
            var caseDirectory = Path.Combine(_root, "calibration", "phase4f2-general-authority-pilot-rerun6-20261001", caseId);
            Directory.CreateDirectory(caseDirectory);
            var sourcePath = SourcePath(caseId);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            using (var image = new Mat(24, 32, MatType.CV_8UC3, new Scalar(110, 140, 170)))
                Assert.True(Cv2.ImWrite(sourcePath, image));
            var actualHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sourcePath)));
            var manifestEntry = new[] { new { CalibrationId = caseId, SourcePath = sourcePath, SourceSha256 = actualHash } };
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(caseDirectory)!, "manifest_snapshot.json"), JsonSerializer.Serialize(manifestEntry));
            File.WriteAllText(Path.Combine(caseDirectory, "source_reference.json"), JsonSerializer.Serialize(new
            {
                SourcePath = sourcePath,
                SourceSha256 = expectedSourceHash ?? actualHash
            }));
            File.WriteAllText(Path.Combine(caseDirectory, "restoration_prompt.txt"), prompt);
            File.WriteAllText(Path.Combine(caseDirectory, "local_contract.json"), JsonSerializer.Serialize(new LocalFurnitureContract
            {
                SourceFileName = Path.GetFileName(sourcePath),
                SourceSha256 = actualHash
            }));
        }

        public string WriteGeneratedImage()
        {
            var path = Path.Combine(_root, "generated", "gpt-generated.png");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var image = new Mat(24, 32, MatType.CV_8UC3, new Scalar(120, 150, 180));
            Assert.True(Cv2.ImWrite(path, image));
            return path;
        }

        public GptDirectRestorationPilotService CreateService(IGptWebClient client) => new(
            client,
            new FurnitureAnalysisContractAdapter(new LocalToFurnitureAnalysisAdapter()),
            new FakeValidator(),
            new ValidationDecisionEngine(new OpenImgOptions()),
            new OpenIMG.Application.Policies.ProviderUsageBudget(),
            new OpenImgOptions { ResponseTimeoutSeconds = 3, DownloadTimeoutSeconds = 3 });

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FakeValidator : ILocalImageValidator
    {
        public Task<LocalValidationReport> ValidateAsync(string originalImagePath, string restoredImagePath,
            FurnitureAnalysis analysis, string diagnosticsDirectory, string assetBaseName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalValidationReport());
    }

    private sealed class FakeGptWebClient(string generatedPath, GptWebReadinessResult? configuredReadiness = null) : IGptWebClient
    {
        public int ReadinessCallCount { get; private set; }
        public int SingleImageUploadCalls { get; private set; }
        public int SubmissionCallCount { get; private set; }
        public int ImageWaitCallCount { get; private set; }
        public List<string> UploadedImages { get; } = [];
        public List<string> SubmittedPrompts { get; } = [];
        private int _attachmentCount;

        public Task<IDisposable> AcquireBrowserLockAsync(CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(new Noop());
        public Task<GptWebReadinessResult> AssessReadinessAsync(CancellationToken cancellationToken = default)
        {
            ReadinessCallCount++;
            return Task.FromResult(configuredReadiness ?? new GptWebReadinessResult
            {
                PanelActivated = true, IsVisible = true, WebViewLoaded = true, CoreWebView2Initialized = true,
                NavigationSucceeded = true, ScriptExecutionHealthy = true, AuthenticationState = "Authenticated",
                ComposerDetected = true, FailureStage = "Completed"
            });
        }
        public Task<GptAttachmentUploadSpikeResult> RunSingleImageAttachmentUploadSpikeAsync(string imagePath, CancellationToken cancellationToken = default)
        {
            SingleImageUploadCalls++;
            UploadedImages.Add(imagePath);
            _attachmentCount = 1;
            return Task.FromResult(new GptAttachmentUploadSpikeResult
            {
                ReadinessPassed = true, InitialAttachmentCount = 0, TestFilePath = imagePath, TestFileExists = true,
                TestFileReadable = true, SetFileInputFilesInvoked = true, ObservedAttachmentCount = 1,
                AttachmentPreviewDetected = true, AttachmentReady = true, FailureStage = "Completed"
            });
        }
        public Task<GptAttachmentUploadSpikeResult> UploadSingleImageAsync(string imagePath, CancellationToken cancellationToken = default) =>
            RunSingleImageAttachmentUploadSpikeAsync(imagePath, cancellationToken);
        public Task<GptTwoAttachmentUploadSpikeResult> RunTwoImageAttachmentUploadSpikeAsync(string originalPath, string geminiDraftPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GptTwoAttachmentUploadSpikeResult> UploadImagesSequentiallyAsync(string originalPath, string geminiDraftPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> EnsureReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> StartNewChatAsync(CancellationToken cancellationToken = default) { _attachmentCount = 0; return Task.FromResult(true); }
        public Task<int> GetAttachmentCountAsync(CancellationToken cancellationToken = default) => Task.FromResult(_attachmentCount);
        public Task<IReadOnlyList<string>> GetAttachmentDiagnosticsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<bool> UploadImagesAsync(IReadOnlyList<string> imagePaths, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> GetUserMessageCountAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<GptSubmissionStateResult> GetSubmissionStateAsync(string expectedPrompt, CancellationToken cancellationToken = default) => Task.FromResult(new GptSubmissionStateResult());
        public Task<GptPromptSubmissionResult> SubmitPromptOnceAsync(string prompt, int baselineUserMessageCount, int baselineAssistantResponseCount, TimeSpan acknowledgementTimeout, CancellationToken cancellationToken = default)
        {
            SubmissionCallCount++;
            SubmittedPrompts.Add(prompt);
            return Task.FromResult(new GptPromptSubmissionResult
            {
                PromptContentVerified = true, CanonicalContentMatches = true, InputEventObserved = true,
                SendButtonDetected = true, SendButtonEnabled = true, Submitted = true,
                SendClickedExactlyOnce = true, SubmissionAcknowledged = true, SubmittedAt = DateTimeOffset.UtcNow,
                SubmissionAcknowledgedAt = DateTimeOffset.UtcNow, UserMessageCountAfterSubmit = 1,
                SubmissionAcknowledgementSignal = "NewUserMessage", FailureStage = "Completed"
            });
        }
        public Task<GptPromptInsertionVerificationResult> InsertAndVerifyPromptAsync(string compiledPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GptCurrentResponseImageResult> WaitForCurrentResponseImageAsync(int baselineResponseCount, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ImageWaitCallCount++;
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new GptCurrentResponseImageResult
            {
                GenerationStarted = true, GenerationCompleted = true, GeneratedImageDetected = true,
                CurrentAssistantResponseOwned = true, GenerationStartedAt = now, GenerationCompletedAt = now.AddSeconds(1),
                AssistantResponseCount = baselineResponseCount + 1, FailureStage = "Completed"
            });
        }
        public Task<int> GetAssistantResponseCountAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int> GetGeneratedImageCountAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<bool> SendPromptAsync(string prompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> WaitForGeneratedImageAsync(int baselineResponseCount, int baselineImageCount, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> DownloadLatestGeneratedImageAsync(string operationId, string destinationPath, TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult<string?>(generatedPath);
        public Task<string> GetOperationDiagnosticsJsonAsync(CancellationToken cancellationToken = default) => Task.FromResult("{}");
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }
}
