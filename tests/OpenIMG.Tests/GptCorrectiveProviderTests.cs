using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIMG.App.Browser;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Persistence;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Policies;
using OpenIMG.Core.Models;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Unit)]
public sealed class GptCorrectiveProviderTests
{
    [Fact]
    public void SelectedCorrectiveCasesAreNormalizedAndKeptInRequestedOrder()
    {
        var cases = GptCorrectiveVerificationService.ValidateCaseSelection([" cal08 ", "CAL02", "cal06"]);

        Assert.Equal(new[] { "CAL08", "CAL02", "CAL06" }, cases);
    }

    [Theory]
    [InlineData("../../CAL01")]
    [InlineData("CAL11")]
    public void SelectedCorrectiveCasesRejectUnknownOrPathLikeIdentifiers(string caseId)
    {
        Assert.Throws<ArgumentException>(() => GptCorrectiveVerificationService.ValidateCaseSelection([caseId]));
    }

    [Fact]
    public void SelectedCorrectiveCasesRejectDuplicates()
    {
        Assert.Throws<ArgumentException>(() => GptCorrectiveVerificationService.ValidateCaseSelection(["CAL02", "cal02"]));
    }

    [Fact]
    public void NewConversationRouteWithClearedComposerAcknowledgesSubmission()
    {
        var before = new GptSubmissionStateResult { ConversationPath = "/", ComposerEmpty = false, ComposerAttachmentCount = 2 };
        var after = new GptSubmissionStateResult
        {
            ConversationPath = "/c/6abee522-ce14-83e9-bd9e-cdbba572ae26",
            ComposerEmpty = true,
            ComposerAttachmentCount = 0,
            UserMessageCount = 0
        };

        Assert.True(after.IndicatesNewConversationSubmissionFrom(before));
    }

    [Theory]
    [InlineData("/", true, 0)]
    [InlineData("/c/new", false, 0)]
    [InlineData("/c/new", true, 1)]
    public void NewConversationAckRejectsIncompleteEvidence(string afterPath, bool composerEmpty, int attachmentCount)
    {
        var before = new GptSubmissionStateResult { ConversationPath = "/" };
        var after = new GptSubmissionStateResult
        {
            ConversationPath = afterPath,
            ComposerEmpty = composerEmpty,
            ComposerAttachmentCount = attachmentCount
        };

        Assert.False(after.IndicatesNewConversationSubmissionFrom(before));
    }

    [Fact]
    public async Task CorrectiveProviderRequiresExactlyTwoAttachmentsAndRecordsOwnership()
    {
        var original = Path.GetTempFileName();
        var draft = Path.GetTempFileName();
        var output = Path.Combine(Path.GetTempPath(), "openimg-gpt-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        var generated = Path.Combine(output, "gpt-final.png");
        await File.WriteAllBytesAsync(generated, [1, 2, 3]);
        var fake = new FakeGptWebClient(generated);
        var usage = new FakeProviderUsageRepository();
        var provider = new GptWebProvider(fake, usage, new OpenImgOptions { ResponseTimeoutSeconds = 1, DownloadTimeoutSeconds = 1 }, NullLogger<GptWebProvider>.Instance);
        var context = new GenerationOwnershipContext { GenerationOperationId = "gpt-test" };
        var reportedStages = new List<string?>();
        context.PersistOperationStateAsync = (_, _) => { reportedStages.Add(context.ProviderFailureStage); return Task.CompletedTask; };

        var result = await provider.GenerateCorrectedAsync(original, draft, "correct", output, context);

        Assert.Equal(generated, result);
        Assert.Equal(2, context.ExpectedAttachmentCount);
        Assert.Equal(original, context.ExpectedSourcePath);
        Assert.Equal(draft, context.ExpectedSecondarySourcePath);
        Assert.Equal(2, fake.UploadedCount);
        Assert.Equal(1, fake.SubmissionCallCount);
        Assert.Equal(1, fake.ImageWaitCallCount);
        Assert.Equal(1, usage.ReservationCount);
        Assert.False(usage.LastOptions?.Enabled);
        Assert.True(context.SubmissionAcknowledgedAt.HasValue);
        Assert.True(context.DownloadOwnedByCurrentOperation);
        Assert.Equal("GPT", context.ProviderName);
        Assert.Contains("AttachmentUpload", reportedStages);
        Assert.Contains("PromptSubmission", reportedStages);
        Assert.True(reportedStages.IndexOf("Generation") < reportedStages.IndexOf("Download"));
        Assert.Contains("Download", reportedStages);
    }

    [Fact]
    public async Task CorrectiveProviderDoesNotSubmitOrWaitForGenerationWhenSendControlIsUnavailable()
    {
        var original = Path.GetTempFileName();
        var draft = Path.GetTempFileName();
        var output = Path.Combine(Path.GetTempPath(), "openimg-gpt-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        var generated = Path.Combine(output, "gpt-final.png");
        await File.WriteAllBytesAsync(generated, [1, 2, 3]);
        var fake = new FakeGptWebClient(generated, submission: new GptPromptSubmissionResult
        {
            PromptContentVerified = true,
            CanonicalContentMatches = true,
            InputEventObserved = true,
            SendButtonDetected = true,
            SendButtonEnabled = false,
            FailureStage = "SendControlUnavailable",
            FailureReason = "The normal send control remained disabled."
        });
        var provider = new GptWebProvider(fake, new FakeProviderUsageRepository(), new OpenImgOptions(), NullLogger<GptWebProvider>.Instance);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GenerateCorrectedAsync(original, draft, "correct", output, new GenerationOwnershipContext { GenerationOperationId = "gpt-disabled-send" }));

        Assert.Contains("SendControlUnavailable", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, fake.SubmissionCallCount);
        Assert.Equal(0, fake.ImageWaitCallCount);
    }

    [Fact]
    public async Task AcknowledgedSubmissionContinuesToGenerationWithoutWaitingForAssistantInSubmitStage()
    {
        var original = Path.GetTempFileName();
        var draft = Path.GetTempFileName();
        var output = Path.Combine(Path.GetTempPath(), "openimg-gpt-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        var generated = Path.Combine(output, "gpt-final.png");
        await File.WriteAllBytesAsync(generated, [1, 2, 3]);
        var submission = new GptPromptSubmissionResult
        {
            Submitted = true,
            SendClickedExactlyOnce = true,
            SubmissionAcknowledged = true,
            SubmittedAt = DateTimeOffset.UtcNow,
            SubmissionAcknowledgedAt = DateTimeOffset.UtcNow,
            SubmissionAcknowledgementSignal = "UserMessageAppearedAndMatchedPrompt",
            ResponseStateChanged = false,
            FailureStage = "Completed"
        };
        var fake = new FakeGptWebClient(generated, submission: submission);
        var provider = new GptWebProvider(fake, new FakeProviderUsageRepository(), new OpenImgOptions(), NullLogger<GptWebProvider>.Instance);
        var context = new GenerationOwnershipContext { GenerationOperationId = "gpt-delayed-response", GenerationTimeoutOverrideSeconds = 240 };

        await provider.GenerateCorrectedAsync(original, draft, "correct", output, context);

        Assert.Equal(1, fake.SubmissionCallCount);
        Assert.Equal(1, fake.ImageWaitCallCount);
        Assert.Equal(TimeSpan.FromSeconds(240), fake.LastImageWaitTimeout);
        Assert.True(context.NewResponseDetected);
        Assert.Equal("UserMessageAppearedAndMatchedPrompt", context.SubmissionAcknowledgementSignal);
    }

    [Fact]
    public async Task SubmittedClickWithoutAcknowledgementStopsBeforeGeneration()
    {
        var original = Path.GetTempFileName();
        var draft = Path.GetTempFileName();
        var output = Path.Combine(Path.GetTempPath(), "openimg-gpt-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        var generated = Path.Combine(output, "gpt-final.png");
        await File.WriteAllBytesAsync(generated, [1, 2, 3]);
        var submission = new GptPromptSubmissionResult
        {
            Submitted = true,
            SendClickedExactlyOnce = true,
            SubmissionAcknowledged = false,
            SubmittedAt = DateTimeOffset.UtcNow,
            FailureStage = "PromptSubmission",
            FailureReason = "No accepted user message was observed."
        };
        var fake = new FakeGptWebClient(generated, submission: submission);
        var provider = new GptWebProvider(fake, new FakeProviderUsageRepository(), new OpenImgOptions(), NullLogger<GptWebProvider>.Instance);
        var context = new GenerationOwnershipContext { GenerationOperationId = "gpt-no-ack" };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GenerateCorrectedAsync(original, draft, "correct", output, context));

        Assert.Contains("not acknowledged", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, fake.SubmissionCallCount);
        Assert.Equal(0, fake.ImageWaitCallCount);
        Assert.True(context.SendClickedExactlyOnce);
        Assert.Null(context.SubmissionAcknowledgedAt);
    }

    [Fact]
    public async Task ConfirmedNoSendReleasesLocalUsageReservation()
    {
        var original = Path.GetTempFileName();
        var draft = Path.GetTempFileName();
        var output = Path.Combine(Path.GetTempPath(), "openimg-gpt-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        var generated = Path.Combine(output, "gpt-final.png");
        await File.WriteAllBytesAsync(generated, [1, 2, 3]);
        var submission = new GptPromptSubmissionResult
        {
            SendClickedExactlyOnce = false,
            Submitted = false,
            SubmissionAcknowledged = false,
            FailureStage = "PromptSubmission",
            FailureReason = "Send was not clicked."
        };
        var fakeClient = new FakeGptWebClient(generated, submission: submission);
        var usage = new FakeProviderUsageRepository();
        var provider = new GptWebProvider(fakeClient, usage, new OpenImgOptions(), NullLogger<GptWebProvider>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GenerateCorrectedAsync(original, draft, "correct", output, new GenerationOwnershipContext { GenerationOperationId = "gpt-no-send" }));

        Assert.Equal(1, usage.ReservationCount);
        Assert.Equal(1, usage.ReleaseCount);
        Assert.Equal(0, fakeClient.ImageWaitCallCount);
    }

    [Theory]
    [InlineData("AuthenticationRequired")]
    [InlineData("DomUnavailable")]
    public void ReadinessResultKeepsAuthenticationDistinctFromDomFailure(string stage)
    {
        var result = new GptWebReadinessResult
        {
            PanelActivated = true,
            IsVisible = true,
            WebViewLoaded = true,
            CoreWebView2Initialized = true,
            NavigationSucceeded = true,
            ScriptExecutionHealthy = true,
            AuthenticationState = stage == "AuthenticationRequired" ? stage : "Authenticated",
            ComposerDetected = stage != "DomUnavailable",
            FailureStage = stage
        };

        Assert.False(result.IsReady);
        Assert.Equal(stage, result.FailureStage);
    }

    [Fact]
    public async Task CorrectiveProviderStopsBeforeUploadWhenReadinessFails()
    {
        var original = Path.GetTempFileName();
        var draft = Path.GetTempFileName();
        var output = Path.Combine(Path.GetTempPath(), "openimg-gpt-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        var generated = Path.Combine(output, "gpt-final.png");
        await File.WriteAllBytesAsync(generated, [1, 2, 3]);
        var fake = new FakeGptWebClient(generated, new GptWebReadinessResult
        {
            AuthenticationState = "AuthenticationRequired",
            FailureStage = "AuthenticationRequired",
            FailureReason = "Visible login control"
        });
        var provider = new GptWebProvider(fake, new FakeProviderUsageRepository(), new OpenImgOptions(), NullLogger<GptWebProvider>.Instance);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GenerateCorrectedAsync(original, draft, "correct", output, new GenerationOwnershipContext { GenerationOperationId = "gpt-readiness-failure" }));

        Assert.Contains("AuthenticationRequired", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, fake.UploadedCount);
    }

    [Fact]
    public async Task SingleViewProductGenerationUploadsOnlyTheOriginalAndReservesGptUsage()
    {
        var original = Path.GetTempFileName();
        var output = Path.Combine(Path.GetTempPath(), "openimg-gpt-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        var generated = Path.Combine(output, "gpt-final.png");
        await File.WriteAllBytesAsync(generated, [1, 2, 3]);
        var fake = new FakeGptWebClient(generated);
        var usage = new FakeProviderUsageRepository();
        var provider = new GptWebProvider(fake, usage, new OpenImgOptions(), NullLogger<GptWebProvider>.Instance);
        var context = new GenerationOwnershipContext { GenerationOperationId = "gpt-single-source" };

        await provider.GenerateRestorationScopedAsync(original, "restore", output, context);

        Assert.Equal(1, fake.SingleUploadCallCount);
        Assert.Equal(1, fake.UploadedCount);
        Assert.Equal(1, usage.ReservationCount);
        Assert.Equal(1, fake.SubmissionCallCount);
        Assert.Equal(1, fake.ImageWaitCallCount);
        Assert.Equal(1, context.ExpectedAttachmentCount);
        Assert.Equal("GPT", context.ProviderName);
    }

    [Fact]
    public async Task ExplicitUsageBlockStopsBeforeSubmissionAndGeneration()
    {
        var original = Path.GetTempFileName();
        var draft = Path.GetTempFileName();
        var output = Path.Combine(Path.GetTempPath(), "openimg-gpt-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        var generated = Path.Combine(output, "gpt-final.png");
        await File.WriteAllBytesAsync(generated, [1, 2, 3]);
        var fake = new FakeGptWebClient(generated);
        var usage = new FakeProviderUsageRepository(new ProviderUsageBudgetDecision(false, "ProviderBudgetExceeded", 35, 35, DateTimeOffset.UtcNow.AddMinutes(30)));
        var provider = new GptWebProvider(fake, usage, new OpenImgOptions(), NullLogger<GptWebProvider>.Instance);

        await Assert.ThrowsAsync<ProviderUsageLimitException>(() =>
            provider.GenerateCorrectedAsync(original, draft, "correct", output, new GenerationOwnershipContext { GenerationOperationId = "gpt-at-cap" }));

        Assert.Equal(1, usage.ReservationCount);
        Assert.Equal(0, fake.SubmissionCallCount);
        Assert.Equal(0, fake.ImageWaitCallCount);
    }

    [Fact]
    public async Task VisibleProviderWarningAfterSubmissionStopsBeforeDownload()
    {
        var original = Path.GetTempFileName();
        var draft = Path.GetTempFileName();
        var output = Path.Combine(Path.GetTempPath(), "openimg-gpt-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        var generated = Path.Combine(output, "gpt-final.png");
        await File.WriteAllBytesAsync(generated, [1, 2, 3]);
        var fake = new FakeGptWebClient(generated, currentImage: new GptCurrentResponseImageResult
        {
            GenerationStarted = true,
            FailureStage = "ProviderWarning",
            FailureReason = "ChatGPT displayed a visible provider warning."
        });
        var provider = new GptWebProvider(fake, new FakeProviderUsageRepository(), new OpenImgOptions(), NullLogger<GptWebProvider>.Instance);
        var context = new GenerationOwnershipContext { GenerationOperationId = "gpt-warning-stop" };

        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            provider.GenerateCorrectedAsync(original, draft, "correct", output, context));

        Assert.Contains("visible provider warning", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("ProviderWarning", context.ProviderFailureStage);
        Assert.Equal(1, fake.SubmissionCallCount);
        Assert.Equal(1, fake.ImageWaitCallCount);
        Assert.Equal(0, fake.DownloadCallCount);
    }

    [Fact]
    public async Task DownloadFailureIsReportedAtDownloadStageAfterOwnedGenerationCompletes()
    {
        var original = Path.GetTempFileName();
        var draft = Path.GetTempFileName();
        var output = Path.Combine(Path.GetTempPath(), "openimg-gpt-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        var fake = new FakeGptWebClient(generatedPath: null);
        var context = new GenerationOwnershipContext { GenerationOperationId = "gpt-download-failure" };
        var provider = new GptWebProvider(fake, new FakeProviderUsageRepository(), new OpenImgOptions(), NullLogger<GptWebProvider>.Instance);

        var exception = await Assert.ThrowsAsync<FileNotFoundException>(() =>
            provider.GenerateCorrectedAsync(original, draft, "correct", output, context));

        Assert.Contains("scoped path", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Download", context.ProviderFailureStage);
        Assert.Equal(1, fake.SubmissionCallCount);
        Assert.Equal(1, fake.ImageWaitCallCount);
        Assert.Equal(1, fake.DownloadCallCount);
        Assert.False(context.DownloadOwnedByCurrentOperation);
    }

    [Fact]
    public async Task RecoveringSubmittedOperationDownloadsWithoutReadinessUploadBudgetOrAnotherSend()
    {
        var original = Path.GetTempFileName();
        var output = TestArtifactWorkspace.Create("gpt-owned-recovery");
        try
        {
            var generated = Path.Combine(output, "existing.png");
            await File.WriteAllBytesAsync(generated, [1, 2, 3]);
            var fake = new FakeGptWebClient(generated, readiness: new GptWebReadinessResult { FailureStage = "ComposerUnavailable" });
            var usage = new FakeProviderUsageRepository();
            var provider = new GptWebProvider(fake, usage, new OpenImgOptions(), NullLogger<GptWebProvider>.Instance);
            var context = new GenerationOwnershipContext
            {
                GenerationOperationId = "gpt-recover-existing", OperationState = OpenIMG.Core.Enums.ProviderOperationState.NeedsRecovery,
                ConversationPathAfterSubmit = "/c/owned-conversation", BaselineAssistantResponseCount = 0
            };

            var result = await provider.GenerateRestorationScopedAsync(original, "restore", output, context);

            Assert.Equal(generated, result);
            Assert.Equal(1, fake.RecoveryCallCount);
            Assert.Equal(0, fake.SubmissionCallCount);
            Assert.Equal(0, fake.SingleUploadCallCount);
            Assert.Equal(0, fake.ImageWaitCallCount);
            Assert.Equal(0, usage.ReservationCount);
            Assert.Equal(OpenIMG.Core.Enums.ProviderOperationState.CandidateDownloaded, context.OperationState);
        }
        finally { File.Delete(original); Directory.Delete(output, recursive: true); }
    }

    private sealed class FakeGptWebClient(
        string? generatedPath,
        GptWebReadinessResult? readiness = null,
        GptPromptSubmissionResult? submission = null,
        GptCurrentResponseImageResult? currentImage = null) : IGptWebClient
    {
        private readonly GptWebReadinessResult _readiness = readiness ?? new GptWebReadinessResult
        {
            PanelActivated = true,
            IsVisible = true,
            WebViewLoaded = true,
            CoreWebView2Initialized = true,
            NavigationSucceeded = true,
            ScriptExecutionHealthy = true,
            AuthenticationState = "Authenticated",
            ComposerDetected = true,
            FailureStage = "Completed"
        };
        public int UploadedCount { get; private set; }
        public int SingleUploadCallCount { get; private set; }
        public int SubmissionCallCount { get; private set; }
        public int ImageWaitCallCount { get; private set; }
        public int DownloadCallCount { get; private set; }
        public int RecoveryCallCount { get; private set; }
        public TimeSpan? LastImageWaitTimeout { get; private set; }
        public Task<IDisposable> AcquireBrowserLockAsync(CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(new Noop());
        public Task<GptWebReadinessResult> AssessReadinessAsync(CancellationToken cancellationToken = default) => Task.FromResult(_readiness);
        public Task<GptAttachmentUploadSpikeResult> RunSingleImageAttachmentUploadSpikeAsync(string imagePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GptAttachmentUploadSpikeResult { TestFilePath = imagePath, FailureStage = "NotRun" });
        public Task<GptAttachmentUploadSpikeResult> UploadSingleImageAsync(string imagePath, CancellationToken cancellationToken = default)
        {
            SingleUploadCallCount++;
            UploadedCount = 1;
            return Task.FromResult(new GptAttachmentUploadSpikeResult
            {
                ReadinessPassed = true,
                InitialAttachmentCount = 0,
                TestFilePath = imagePath,
                TestFileExists = true,
                TestFileReadable = true,
                SetFileInputFilesInvoked = true,
                ObservedAttachmentCount = 1,
                AttachmentPreviewDetected = true,
                AttachmentReady = true,
                FailureStage = "Completed"
            });
        }
        public Task<GptTwoAttachmentUploadSpikeResult> RunTwoImageAttachmentUploadSpikeAsync(string originalPath, string geminiDraftPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GptTwoAttachmentUploadSpikeResult { FailureStage = "NotRun" });
        public Task<GptTwoAttachmentUploadSpikeResult> UploadImagesSequentiallyAsync(string originalPath, string geminiDraftPath, CancellationToken cancellationToken = default)
        {
            UploadedCount = 2;
            return Task.FromResult(new GptTwoAttachmentUploadSpikeResult
            {
                ReadinessPassed = true,
                InitialAttachmentCount = 0,
                Attachment1 = new GptAttachmentUploadSpikeResult { TestFilePath = originalPath, TestFileReadable = true, SetFileInputFilesInvoked = true, ObservedAttachmentCount = 1, AttachmentReady = true },
                Attachment2 = new GptAttachmentUploadSpikeResult { TestFilePath = geminiDraftPath, TestFileReadable = true, SetFileInputFilesInvoked = true, ObservedAttachmentCount = 2, AttachmentReady = true },
                ObservedAttachmentCount = 2,
                AttachmentOwnershipVerified = true,
                FailureStage = "Completed"
            });
        }
        public Task<bool> EnsureReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(_readiness.IsReady);
        public Task<bool> StartNewChatAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<int> GetAttachmentCountAsync(CancellationToken cancellationToken = default) => Task.FromResult(UploadedCount);
        public Task<IReadOnlyList<string>> GetAttachmentDiagnosticsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<bool> UploadImagesAsync(IReadOnlyList<string> imagePaths, CancellationToken cancellationToken = default) { UploadedCount = imagePaths.Count; return Task.FromResult(true); }
        public Task<int> GetAssistantResponseCountAsync(CancellationToken cancellationToken = default) => Task.FromResult(1);
        public Task<int> GetUserMessageCountAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<GptSubmissionStateResult> GetSubmissionStateAsync(string expectedPrompt, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GptSubmissionStateResult());
        public Task<int> GetGeneratedImageCountAsync(CancellationToken cancellationToken = default) => Task.FromResult(1);
        public Task<bool> SendPromptAsync(string prompt, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<GptPromptSubmissionResult> SubmitPromptOnceAsync(string prompt, int baselineUserMessageCount, int baselineAssistantResponseCount, TimeSpan acknowledgementTimeout, CancellationToken cancellationToken = default)
        {
            SubmissionCallCount++;
            return Task.FromResult(submission ?? new GptPromptSubmissionResult
            {
                Submitted = true, SendClickedExactlyOnce = true, SubmissionAcknowledged = true,
                SubmittedAt = DateTimeOffset.UtcNow, SubmissionAcknowledgedAt = DateTimeOffset.UtcNow,
                SubmissionAcknowledgementSignal = "UserMessageAppearedAndMatchedPrompt", ResponseStateChanged = false,
                BaselineUserMessageCount = baselineUserMessageCount, BaselineAssistantResponseCount = baselineAssistantResponseCount,
                UserMessageCountAfterSubmit = baselineUserMessageCount + 1, FailureStage = "Completed"
            });
        }
        public Task<GptPromptInsertionVerificationResult> InsertAndVerifyPromptAsync(string compiledPrompt, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GptPromptInsertionVerificationResult { PromptInserted = true, PromptContentVerified = true, CanonicalContentMatches = true, InputEventObserved = true, SendButtonDetected = true, SendButtonEnabled = true, FailureStage = "Completed" });
        public Task<GptCurrentResponseImageResult> WaitForCurrentResponseImageAsync(int baselineResponseCount, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ImageWaitCallCount++;
            LastImageWaitTimeout = timeout;
            if (currentImage != null)
                return Task.FromResult(currentImage);
            var started = DateTimeOffset.UtcNow;
            return Task.FromResult(new GptCurrentResponseImageResult { GenerationStarted = true, GenerationCompleted = true, GeneratedImageDetected = true, CurrentAssistantResponseOwned = true, GenerationStartedAt = started, GenerationCompletedAt = started.AddSeconds(2), AssistantResponseCount = baselineResponseCount + 1, FailureStage = "Completed" });
        }
        public Task<bool> WaitForGeneratedImageAsync(int baselineResponseCount, int baselineImageCount, TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<string?> DownloadLatestGeneratedImageAsync(string operationId, string destinationPath, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            DownloadCallCount++;
            return Task.FromResult<string?>(generatedPath);
        }
        public Task<string?> RecoverGeneratedImageAsync(string conversationPath, int baselineResponseCount, string prompt,
            string operationId, string destinationPath, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            RecoveryCallCount++;
            return Task.FromResult(generatedPath);
        }
        public Task<string> GetOperationDiagnosticsJsonAsync(CancellationToken cancellationToken = default) => Task.FromResult("{}");

        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class FakeProviderUsageRepository(ProviderUsageBudgetDecision? configuredDecision = null) : IProviderUsageRepository
    {
        public int ReservationCount { get; private set; }
        public int ReleaseCount { get; private set; }
        public ProviderUsageBudgetOptions? LastOptions { get; private set; }

        public Task<ProviderUsageBudgetDecision> TryReserveAsync(
            string provider,
            string operationId,
            ProviderUsageBudgetOptions options,
            DateTimeOffset startedAt,
            CancellationToken cancellationToken = default)
        {
            ReservationCount++;
            LastOptions = options;
            return Task.FromResult(configuredDecision ?? new ProviderUsageBudgetDecision(true, "BudgetAvailable", 0, options.EffectiveAutomaticBudget, null));
        }

        public Task ReleaseUnsubmittedReservationAsync(string provider, string operationId, CancellationToken cancellationToken = default)
        {
            ReleaseCount++;
            return Task.CompletedTask;
        }
    }
}
