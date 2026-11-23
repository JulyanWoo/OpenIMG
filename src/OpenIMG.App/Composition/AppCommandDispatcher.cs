#if OPENIMG_ENGINEERING
using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenIMG.App.ViewModels;
using OpenIMG.App;
using OpenIMG.Application.Calibration;
using Serilog;

namespace OpenIMG.App.Composition;

/// <summary>
/// Internal command adapter for calibration and verification modes.
/// It owns argument dispatch and host lifecycle coordination only; phase
/// services remain responsible for their own workflows and policies.
/// </summary>
internal sealed class AppCommandDispatcher
{
    private readonly IHost _host;
    private readonly string _repoRoot;
    private readonly Func<Task> _shutdownAsync;

    public AppCommandDispatcher(IHost host, string repoRoot, Func<Task> shutdownAsync)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _repoRoot = repoRoot ?? throw new ArgumentNullException(nameof(repoRoot));
        _shutdownAsync = shutdownAsync ?? throw new ArgumentNullException(nameof(shutdownAsync));
    }

    public async Task<bool> TryRunHeadlessAsync(IReadOnlyCollection<string> args)
    {
        if (!Has(args, "--phase4c2-historical-revalidation"))
            return false;

        try
        {
            var runner = _host.Services.GetRequiredService<Phase4C2HistoricalRevalidationService>();
            await runner.RunAsync(_repoRoot);
            Log.Information("Phase 4C.2 historical revalidation completed.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Phase 4C.2 historical revalidation failed.");
            Environment.ExitCode = 1;
        }

        return true;
    }

    public bool TryScheduleInteractive(IReadOnlyCollection<string> args)
    {
        if (Has(args, "--gpt-direct-restoration-pilot"))
        {
            Schedule(() => RunGptDirectRestorationPilotAsync());
            return true;
        }

        if (Has(args, "--gpt-web-activation-spike"))
        {
            Schedule(() => RunGptActivationSpikeAsync());
            return true;
        }

        if (Has(args, "--gpt-two-image-corrective-spike"))
        {
            Schedule(() => RunGptTwoImageCorrectiveSpikeAsync());
            return true;
        }

        if (Has(args, "--gpt-inspect-existing-chat"))
        {
            Schedule(() => InspectExistingGptConversationAsync(args));
            return true;
        }
        if (Has(args, "--gpt-recover-existing-image"))
        {
            Schedule(() => RecoverExistingGptImageAsync(args));
            return true;
        }

        if (Has(args, "--gpt-preupload-check"))
        {
            Schedule(() => RunGptPreUploadCheckAsync());
            return true;
        }

        if (Has(args, "--gpt-attachment-upload-contract-spike"))
        {
            Schedule(() => RunGptAttachmentUploadContractSpikeAsync());
            return true;
        }

        if (Has(args, "--gpt-two-attachment-upload-spike"))
        {
            Schedule(() => RunGptTwoAttachmentUploadSpikeAsync());
            return true;
        }

        if (Has(args, "--gpt-prompt-verification-spike"))
        {
            Schedule(() => RunGptPromptVerificationSpikeAsync());
            return true;
        }

        if (Has(args, "--gpt-corrective-verification"))
        {
            Schedule(() => RunGptCorrectiveVerificationAsync(args));
            return true;
        }

        if (Has(args, "--gpt-web-spike"))
        {
            Schedule(() => RunGptSpikeAsync(args));
            return true;
        }

        if (Has(args, "--verify-e2e") || Has(args, "--auto-start"))
        {
            Schedule(() => RunVerificationAsync());
            return true;
        }

        if (Has(args, "--phase4c1-live"))
        {
            Schedule(() => RunWithReadinessAsync("Phase 4.1 Live", TimeSpan.FromSeconds(60), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4C1LiveCalibrationService>();
                await service.ExecuteAsync(_repoRoot, msg => Log.Information("[Phase 4C.1] {Status}", msg));
            }));
            return true;
        }

        if (Has(args, "--phase4c1-repair-cal04"))
        {
            Schedule(() => RunWithReadinessAsync("Phase 4.1.1 CAL04 Repair", TimeSpan.FromSeconds(60), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4C1LiveCalibrationService>();
                await service.ExecuteCal04RepairAsync(_repoRoot, msg => Log.Information("[Phase 4C.1 Repair] {Status}", msg));
            }));
            return true;
        }

        if (Has(args, "--phase4c2-live-cal01"))
        {
            Schedule(() => RunWithReadinessAsync("Phase 4.2 CAL01 Live Repair", TimeSpan.FromSeconds(60), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4C2LiveCalibrationService>();
                await service.ExecuteCal01LiveRepairAsync(_repoRoot, msg => Log.Information("[Phase 4.2 Live CAL01] {Status}", msg));
            }));
            return true;
        }

        if (Has(args, "--phase4c3-live-cal01"))
        {
            Schedule(() => RunWithReadinessAsync("Phase 4.3 CAL01 Live Repair", TimeSpan.FromSeconds(60), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4C3LiveCalibrationService>();
                await service.ExecuteCal01LiveRepairAsync(_repoRoot, msg => Log.Information("[Phase 4.3 Live CAL01] {Status}", msg));
            }));
            return true;
        }

        if (Has(args, "--phase4d1-live"))
        {
            Schedule(() => RunWithReadinessAsync("Phase 4D.1 Live Verification", TimeSpan.FromSeconds(30), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4D1LiveVerificationService>();
                await service.ExecuteVerificationAsync(_repoRoot, msg => Log.Information("[Phase 4D.1 Live] {Status}", msg));
            }));
            return true;
        }

        if (Has(args, "--phase4e2-live-gemini"))
        {
            Schedule(() => RunWithReadinessAsync("Phase 4E.2 Gemini", TimeSpan.FromSeconds(60), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4E2LiveRestorationService>();
                await service.ExecutePhase4E2RegressionAsync(_repoRoot, useGemini: true, msg => Log.Information("[Phase 4E.2 Gemini] {Status}", msg));
            }));
            return true;
        }

        if (Has(args, "--phase4f1-targeted-recovery"))
        {
            Schedule(() => RunWithReadinessAsync("Phase 4F.1 Targeted Recovery", TimeSpan.FromSeconds(60), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4F1TargetedRecoveryService>();
                await service.ExecuteAsync(_repoRoot, msg => Log.Information("[Phase 4F.1] {Status}", msg));
            }));
            return true;
        }

        if (Has(args, "--phase4f-limited-archive-pilot") || Has(args, "--phase4f2-general-authority-pilot"))
        {
            var label = Has(args, "--phase4f2-general-authority-pilot") ? "Phase 4F.2 General Authority" : "Phase 4F Limited Archive";
            var outputDirectory = Has(args, "--phase4f2-general-authority-pilot")
                ? GetOption(args, "--output-dir") ?? "phase4f2-general-authority-pilot"
                : null;
            Schedule(() => RunWithReadinessAsync(label, TimeSpan.FromSeconds(60), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4FLimitedArchivePilotService>();
                await service.ExecuteAsync(_repoRoot, msg => Log.Information("[{Label}] {Status}", label, msg), outputDirectoryName: outputDirectory ?? "phase4f-pilot");
            }, requireReady: true));
            return true;
        }

        if (Has(args, "--phase4f3-micro-pilot"))
        {
            Schedule(() => RunWithReadinessAsync("Phase 4F.3 Micro Pilot", TimeSpan.FromSeconds(120), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4F3MicroPilotService>();
                await service.ExecuteAsync(_repoRoot, msg => Log.Information("[Phase 4F.3] {Status}", msg));
            }, requireReady: true));
            return true;
        }

        if (Has(args, "--phase4g-20-unseen-pilot"))
        {
            Schedule(() => RunWithReadinessAsync("Phase 4G Frozen 20-image Pilot", TimeSpan.FromSeconds(60), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4GUnseenPilotService>();
                await service.ExecuteAsync(_repoRoot, msg => Log.Information("[Phase 4G] {Status}", msg));
            }));
            return true;
        }

        if (Has(args, "--phase4g1-multiview"))
        {
            Schedule(() => RunWithReadinessAsync("Phase 4G.1 Multi-view", TimeSpan.FromSeconds(60), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4G1MultiviewService>();
                await service.ExecuteAsync(_repoRoot, msg => Log.Information("[Phase 4G.1] {Status}", msg));
            }));
            return true;
        }

        var scopedReferenceCommands = new Dictionary<string, (string Label, string? OutputDirectory)>(StringComparer.OrdinalIgnoreCase)
        {
            ["--phase4g2-scoped-reference"] = ("Phase 4G.2 Scoped Reference", null),
            ["--phase4g2-scope-hardening-rerun"] = ("Phase 4G.2 Scope Hardening", "phase4g2-scope-hardening-rerun"),
            ["--phase4g2-primary-color-rerun"] = ("Phase 4G.2 Primary Color", "phase4g2-primary-color-rerun"),
            ["--phase4g2-identity-crop-rerun"] = ("Phase 4G.2 Identity Crop", "phase4g2-identity-crop-rerun"),
            ["--phase4g2-strong-crop-rerun"] = ("Phase 4G.2 Strong Crop", "phase4g2-strong-crop-rerun"),
            ["--phase4g2-material-swatch-rerun"] = ("Phase 4G.2 Material Swatch", "phase4g2-material-swatch-rerun"),
            ["--phase4g2-material-swatch-rerun2"] = ("Phase 4G.2 Material Swatch 2", "phase4g2-material-swatch-rerun2"),
            ["--phase4g2-final-rerun"] = ("Phase 4G.2 Final", "phase4g2-final-rerun2")
        };

        var scopedCommand = scopedReferenceCommands.FirstOrDefault(pair => Has(args, pair.Key));
        if (!string.IsNullOrWhiteSpace(scopedCommand.Key))
        {
            Schedule(() => RunWithReadinessAsync(scopedCommand.Value.Label, TimeSpan.FromSeconds(60), async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4G2ScopedReferenceService>();
                await service.ExecuteAsync(_repoRoot, msg => Log.Information("[{Label}] {Status}", scopedCommand.Value.Label, msg), outputDirectoryName: scopedCommand.Value.OutputDirectory ?? "phase4g2");
            }));
            return true;
        }

        if (Has(args, "--phase4e-pilot"))
        {
            Schedule(async () =>
            {
                try
                {
                    var service = _host.Services.GetRequiredService<Phase4EPilotService>();
                    await service.ExecutePilotAsync(_repoRoot, msg => Log.Information("[Phase 4E Pilot] {Status}", msg));
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4E Conditional Production Pilot failed.");
                }
                finally
                {
                    await _shutdownAsync();
                }
            });
            return true;
        }

        return false;
    }

    private async Task RunVerificationAsync()
    {
        var vm = _host.Services.GetRequiredService<MainViewModel>();
        await WaitForReadinessAsync(vm, TimeSpan.FromSeconds(60));
        if (!vm.IsGptReady)
        {
            Log.Warning("Timed out waiting for GPT Web readiness. Auto-start aborted.");
            return;
        }

        await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () => await vm.StartQueueAsync());
    }

    private async Task RunGptSpikeAsync(IReadOnlyCollection<string> args)
    {
        try
        {
            var original = GetOption(args, "--original");
            var draft = GetOption(args, "--draft");
            var output = GetOption(args, "--output");
            if (string.IsNullOrWhiteSpace(original) || string.IsNullOrWhiteSpace(draft) || string.IsNullOrWhiteSpace(output))
                throw new ArgumentException("GPT spike requires --original, --draft and --output paths.");

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                var window = _host.Services.GetRequiredService<GptSpikeWindow>();
                window.Show();
                await WaitForSpikeReadyAsync(window, TimeSpan.FromSeconds(30));
                await window.RunAsync(original, draft, output);
                window.Close();
            }).Task.Unwrap();
            Log.Information("GPT WebView2 spike completed.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GPT WebView2 spike failed.");
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private async Task RunGptCorrectiveVerificationAsync(IReadOnlyCollection<string> args)
    {
        try
        {
            IReadOnlyCollection<string>? selectedCaseIds = null;
            var caseArgument = GetOption(args, "--cases");
            if (!string.IsNullOrWhiteSpace(caseArgument))
                selectedCaseIds = caseArgument.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var outputDirectoryName = GetOption(args, "--output-dir");

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                // Reuse the normal product window and its already initialized
                // GPT panel. This keeps the operation in the app the user
                // launched while preserving the provider-specific account
                // profile configured by MainWindow.
                var window = _host.Services.GetRequiredService<MainWindow>();
                if (!window.IsVisible)
                    window.Show();
                var summary = await window.RunGptCorrectiveVerificationAsync(
                    _repoRoot,
                    Has(args, "--retry-failed"),
                    selectedCaseIds,
                    outputDirectoryName: outputDirectoryName);
                Log.Information(
                    "GPT corrective verification completed: {Completed}/{Requested}; B3 A/R/Rj={Accepted}/{NeedsReview}/{Rejected}; report={Report}",
                    summary.CasesCompleted,
                    summary.CasesRequested,
                    summary.Barrier3Accepted,
                    summary.Barrier3NeedsReview,
                    summary.Barrier3Rejected,
                    summary.ReportPath);
            }).Task.Unwrap();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GPT corrective verification failed.");
            Environment.ExitCode = 1;
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private async Task RunGptDirectRestorationPilotAsync()
    {
        try
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                var window = _host.Services.GetRequiredService<MainWindow>();
                if (!window.IsVisible)
                    window.Show();
                var summary = await window.RunGptDirectRestorationPilotAsync(_repoRoot);
                Log.Information(
                    "GPT-direct restoration pilot finished: {Completed}/{Requested}; B3 Accepted/Review/Rejected={Accepted}/{Review}/{Rejected}; GPT={GptOperations}; Gemini={GeminiOperations}; report={Report}",
                    summary.CasesCompleted, summary.CasesRequested, summary.Barrier3Accepted,
                    summary.Barrier3NeedsReview, summary.Barrier3Rejected, summary.GptOperationsTotal,
                    summary.GeminiOperationsTotal, summary.ReportPath);
                if (summary.CasesIncomplete > 0)
                    Environment.ExitCode = 1;
            }).Task.Unwrap();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GPT-direct restoration pilot failed.");
            Environment.ExitCode = 1;
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private async Task RecoverExistingGptImageAsync(IReadOnlyCollection<string> args)
    {
        try
        {
            var conversationPath = GetOption(args, "--conversation-path")
                ?? throw new ArgumentException("Missing --conversation-path.");
            var operationId = GetOption(args, "--operation-id")
                ?? throw new ArgumentException("Missing --operation-id.");
            var outputPath = GetOption(args, "--output")
                ?? throw new ArgumentException("Missing --output.");
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                var window = _host.Services.GetRequiredService<MainWindow>();
                await window.RecoverExistingGptImageAsync(conversationPath, operationId, outputPath);
            }).Task.Unwrap();
            Log.Information("Owned GPT image recovered at {OutputPath}.", outputPath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Owned GPT image recovery failed.");
            Environment.ExitCode = 1;
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private async Task InspectExistingGptConversationAsync(IReadOnlyCollection<string> args)
    {
        try
        {
            var conversationPath = GetOption(args, "--conversation-path")
                ?? throw new ArgumentException("Missing --conversation-path.");
            var outputPath = GetOption(args, "--output")
                ?? throw new ArgumentException("Missing --output.");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            var screenshotPath = Path.ChangeExtension(outputPath, ".png");
            var snapshot = await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                var window = _host.Services.GetRequiredService<MainWindow>();
                return await window.InspectExistingGptConversationAsync(conversationPath, screenshotPath, Has(args, "--open-image-viewer"));
            }).Task.Unwrap();
            await File.WriteAllTextAsync(outputPath, snapshot);
            Log.Information("Read-only GPT conversation inspection saved at {OutputPath}.", outputPath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Read-only GPT conversation inspection failed.");
            Environment.ExitCode = 1;
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private async Task RunGptActivationSpikeAsync()
    {
        try
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                var window = _host.Services.GetRequiredService<MainWindow>();
                await window.RunSharedGptReadinessSpikeAsync(_repoRoot);
                Log.Information("GPT WebView2 activation spike completed.");
            }).Task.Unwrap();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GPT WebView2 activation spike failed.");
            Environment.ExitCode = 1;
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private async Task RunGptTwoImageCorrectiveSpikeAsync()
    {
        try
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                var window = _host.Services.GetRequiredService<MainWindow>();
                var result = await window.RunGptTwoImageCorrectiveSpikeAsync(_repoRoot);
                Log.Information("GPT two-image corrective spike completed: {Status}; output={OutputRoot}; failure={Failure}", result.Status, result.OutputRoot, result.Failure);
                if (!string.Equals(result.Status, "PASS", StringComparison.OrdinalIgnoreCase))
                    Environment.ExitCode = 1;
            }).Task.Unwrap();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GPT two-image corrective spike failed.");
            Environment.ExitCode = 1;
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private async Task RunGptPreUploadCheckAsync()
    {
        try
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                var window = _host.Services.GetRequiredService<MainWindow>();
                var result = await window.RunGptPreUploadCheckAsync(_repoRoot);
                Log.Information("GPT pre-upload check completed: {Status}; attachments={AttachmentCount}; failure={Failure}", result.Status, result.InitialAttachmentCount, result.Failure);
                if (!string.Equals(result.Status, "PASS", StringComparison.OrdinalIgnoreCase))
                    Environment.ExitCode = 1;
            }).Task.Unwrap();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GPT pre-upload check failed.");
            Environment.ExitCode = 1;
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private async Task RunGptAttachmentUploadContractSpikeAsync()
    {
        try
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                var window = _host.Services.GetRequiredService<MainWindow>();
                var result = await window.RunGptAttachmentUploadContractSpikeAsync(_repoRoot);
                Log.Information(
                    "GPT attachment upload contract spike completed: ready={Ready}; observed={Observed}; stage={Stage}",
                    result.AttachmentReady,
                    result.ObservedAttachmentCount,
                    result.FailureStage);
                if (!result.AttachmentReady) Environment.ExitCode = 1;
            }).Task.Unwrap();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GPT attachment upload contract spike failed.");
            Environment.ExitCode = 1;
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private async Task RunGptTwoAttachmentUploadSpikeAsync()
    {
        try
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                var window = _host.Services.GetRequiredService<MainWindow>();
                var result = await window.RunGptTwoAttachmentUploadSpikeAsync(_repoRoot);
                var passed = result.ReadinessPassed && result.InitialAttachmentCount == 0 &&
                    result.Attachment1?.AttachmentReady == true && result.Attachment1.ObservedAttachmentCount == 1 &&
                    result.Attachment2?.AttachmentReady == true && result.Attachment2.ObservedAttachmentCount == 2 &&
                    result.ObservedAttachmentCount == 2;
                Log.Information("GPT two-attachment upload spike completed: pass={Pass}; count={Count}; stage={Stage}",
                    passed, result.ObservedAttachmentCount, result.FailureStage);
                if (!passed) Environment.ExitCode = 1;
            }).Task.Unwrap();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GPT two-attachment upload spike failed.");
            Environment.ExitCode = 1;
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private async Task RunGptPromptVerificationSpikeAsync()
    {
        try
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                var window = _host.Services.GetRequiredService<MainWindow>();
                var result = await window.RunGptPromptVerificationSpikeAsync(_repoRoot);
                Log.Information("GPT prompt verification spike completed: pass={Pass}; attachments={Attachments}; verified={Verified}; sendEnabled={SendEnabled}; stage={Stage}; output={Output}",
                    result.Passed, result.ObservedAttachmentCount, result.Verification?.PromptContentVerified,
                    result.Verification?.SendButtonEnabled, result.FailureStage, result.OperationRoot);
                if (!result.Passed) Environment.ExitCode = 1;
            }).Task.Unwrap();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "GPT prompt verification spike failed.");
            Environment.ExitCode = 1;
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private static async Task WaitForSpikeReadyAsync(GptSpikeWindow window, TimeSpan timeout)
    {
        var start = DateTimeOffset.UtcNow;
        while (DateTimeOffset.UtcNow - start < timeout)
        {
            if (window.IsLoaded) return;
            await Task.Delay(250);
        }
        throw new TimeoutException("GPT WebView2 spike window did not load in time.");
    }

    private static string? GetOption(IReadOnlyCollection<string> args, string name)
    {
        var values = args.ToArray();
        var index = Array.FindIndex(values, value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < values.Length ? values[index + 1] : null;
    }

    private async Task RunWithReadinessAsync(string label, TimeSpan timeout, Func<Task> action, bool requireReady = false)
    {
        try
        {
            var vm = _host.Services.GetRequiredService<MainViewModel>();
            await WaitForReadinessAsync(vm, timeout);
            if (!vm.IsGptReady && requireReady)
                throw new TimeoutException($"Timed out waiting for GPT Web readiness for {label}.");
            if (!vm.IsGptReady)
                Log.Warning("GPT Web readiness wait completed for {Label}; proceeding with current session.", label);

            await action();
            Log.Information("{Label} completed.", label);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "{Label} failed.", label);
        }
        finally
        {
            await _shutdownAsync();
        }
    }

    private static async Task WaitForReadinessAsync(MainViewModel vm, TimeSpan timeout)
    {
        var start = DateTime.UtcNow;
        while (!vm.IsGptReady && DateTime.UtcNow - start < timeout)
            await Task.Delay(1000);
    }

    private void Schedule(Func<Task> command) => _ = Task.Run(command);

    private static bool Has(IReadOnlyCollection<string> args, string value) =>
        args.Contains(value, StringComparer.OrdinalIgnoreCase);
}
#endif
