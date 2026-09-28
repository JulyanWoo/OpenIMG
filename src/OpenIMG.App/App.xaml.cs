using System.IO;
using System.Windows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenIMG.App.Browser;
using OpenIMG.App.ViewModels;
using OpenIMG.Application.Abstractions.AI;
using OpenIMG.Application.Abstractions.Orchestration;
using OpenIMG.Application.Abstractions.Persistence;
using OpenIMG.Application.Abstractions.Storage;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Calibration;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Orchestration;
using OpenIMG.Application.Validation;
using OpenIMG.Infrastructure.Configuration;
using OpenIMG.Infrastructure.ImageProcessing;
using OpenIMG.Infrastructure.Logging;
using OpenIMG.Infrastructure.Persistence;
using OpenIMG.Infrastructure.Storage;
using Serilog;

using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Analysis;
using OpenIMG.Infrastructure.Analysis;

namespace OpenIMG.App;

public partial class App : System.Windows.Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var options = SettingsService.LoadOrCreateSettings();
        SerilogConfiguration.ConfigureLogging(options.LogsDirectory, options.LogLevel);

        WebView2ProcessHelper.EnsureSingleInstance();
        WebView2ProcessHelper.TerminateLingeringWebViewProcesses(options.WebView2ProfilePath);

        _host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddSerilog(Log.Logger, dispose: true);
            })
            .ConfigureServices((context, services) =>
            {
                // Configuration
                services.AddSingleton(options);

                // SQLite DbContext
                services.AddDbContextFactory<OpenImgDbContext>(dbOptions =>
                {
                    dbOptions.UseSqlite($"Data Source={options.DatabasePath}");
                });

                // Repositories
                services.AddSingleton<IProjectRepository, ProjectRepository>();
                services.AddSingleton<IImageAssetRepository, ImageAssetRepository>();

                // Storage & OpenCV
                services.AddSingleton<IFileSystemService, FileSystemService>();
                services.AddSingleton<ILocalImageValidator, OpenCvImageValidator>();
                services.AddSingleton<IComponentCardinalityValidator, OpenCvComponentCardinalityValidator>();
                services.AddSingleton<ValidationDecisionEngine>();
                services.AddSingleton<IRemoteValidationPolicy, RemoteValidationPolicy>();

                // Local Analysis Engine (Phase 4A)
                services.AddSingleton<ILocalObjectDetector, OnnxObjectDetector>();
                services.AddSingleton<IStructuralRegionDetector, OpenCvStructuralRegionDetector>();
                services.AddSingleton<IColorRegionAnalyzer, OpenCvColorRegionAnalyzer>();
                services.AddSingleton<IHardwareCandidateDetector, OpenCvHardwareCandidateDetector>();
                services.AddSingleton<ILocalContractBuilder, LocalFurnitureContractBuilder>();
                services.AddSingleton<IProtectedAbsenceDetector, OpenCvProtectedAbsenceDetector>();
                services.AddSingleton<IPersistentSceneDetailDetector, OpenCvPersistentSceneDetailDetector>();
                services.AddSingleton<ILocalAnalysisEngine, LocalAnalysisEngine>();
                services.AddSingleton<IAnalysisComparator, AnalysisComparator>();
                services.AddSingleton<ILocalToFurnitureAnalysisAdapter, LocalToFurnitureAnalysisAdapter>();
                services.AddSingleton<ILocalPromptCompactor, LocalPromptCompactor>();
                services.AddSingleton<Phase4C1LiveCalibrationService>();
                services.AddSingleton<Phase4C2LiveCalibrationService>();
                services.AddSingleton<Phase4C2HistoricalRevalidationService>();
                services.AddSingleton<Phase4C3LiveCalibrationService>();
                services.AddSingleton<Phase4D1LiveVerificationService>();
                services.AddSingleton<Phase4EPilotService>();
                services.AddSingleton<Phase4E2LiveRestorationService>();
                services.AddSingleton<Phase4FLimitedArchivePilotService>();
                services.AddSingleton<Phase4GUnseenPilotService>();
                services.AddSingleton<Phase4G1MultiviewService>();
                services.AddSingleton<Phase4G2ScopedReferenceService>();
                services.AddSingleton<Phase4F1PreflightService>();
                services.AddSingleton<Phase4F1TargetedRecoveryService>();
                services.AddSingleton<Phase4F3PreflightService>();
                services.AddSingleton<Phase4F3MicroPilotService>();

                // Browser & AI
                services.AddSingleton<GeminiWebClient>();
                services.AddSingleton<IGeminiWebClient>(sp => sp.GetRequiredService<GeminiWebClient>());
                services.AddSingleton<IImageAiProvider, GeminiWebProvider>();

                // Orchestration & Queue
                services.AddSingleton<IImageProcessingOrchestrator, ImageProcessingOrchestrator>();
                services.AddSingleton<IProcessingQueue, ProcessingQueue>();

                // ViewModels & Views
                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();

        await _host.StartAsync();

        if (e.Args.Contains("--phase4c2-historical-revalidation"))
        {
            try
            {
                var runner = _host.Services.GetRequiredService<Phase4C2HistoricalRevalidationService>();
                await runner.RunAsync(FindRepoRoot());
                Log.Information("Phase 4C.2 historical revalidation completed.");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Phase 4C.2 historical revalidation failed.");
                Environment.ExitCode = 1;
            }
            finally
            {
                await _host.StopAsync();
                Log.CloseAndFlush();
                Shutdown();
            }
            return;
        }

        // Safe database initialization
        try
        {
            var dbFactory = _host.Services.GetRequiredService<IDbContextFactory<OpenImgDbContext>>();
            await using var dbContext = await dbFactory.CreateDbContextAsync();
            await DatabaseInitializer.InitializeAndMigrateAsync(dbContext);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Failed to initialize SQLite database");
        }

        var mainWindow = _host.Services.GetRequiredService<MainWindow>();
        mainWindow.Show();

        // Optional non-interactive verification trigger
        if (e.Args.Contains("--verify-e2e") || e.Args.Contains("--auto-start"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                Log.Information("E2E Verification mode detected via CLI argument. Waiting for Gemini readiness...");

                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60))
                {
                    await Task.Delay(1000);
                }

                if (vm.IsGeminiReady)
                {
                    Log.Information("Gemini readiness confirmed. Triggering StartQueue for single pending asset verification...");
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
                    {
                        await vm.StartQueueAsync();
                    });
                }
                else
                {
                    Log.Warning("Timed out waiting for Gemini readiness. Auto-start aborted.");
                }
            });
        }
        else if (e.Args.Contains("--phase4c1-live"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4C1LiveCalibrationService>();
                Log.Information("Phase 4C.1 Live mode detected via CLI argument. Waiting for Gemini readiness...");

                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60))
                {
                    await Task.Delay(1000);
                }

                if (!vm.IsGeminiReady)
                {
                    Log.Warning("Timed out waiting for Gemini full readiness. Attempting to proceed with current session...");
                }

                try
                {
                    var repoRoot = FindRepoRoot();
                    Log.Information("Executing Phase 4C.1 Live Calibration in repo: {RepoRoot}", repoRoot);
                    await service.ExecuteAsync(repoRoot, msg => Log.Information("[Phase 4C.1] {Status}", msg));
                    Log.Information("Phase 4C.1 Live Calibration finished successfully!");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4C.1 Live Calibration failed with error: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        System.Windows.Application.Current.Shutdown();
                    });
                }
            });
        }
        else if (e.Args.Contains("--phase4c1-repair-cal04"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4C1LiveCalibrationService>();
                Log.Information("Phase 4C.1.1 CAL04 Repair mode detected via CLI argument. Waiting for Gemini readiness...");

                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60))
                {
                    await Task.Delay(1000);
                }

                if (!vm.IsGeminiReady)
                {
                    Log.Warning("Timed out waiting for Gemini full readiness. Attempting to proceed with current session...");
                }

                try
                {
                    var repoRoot = FindRepoRoot();
                    Log.Information("Executing Phase 4C.1.1 CAL04 Repair in repo: {RepoRoot}", repoRoot);
                    await service.ExecuteCal04RepairAsync(repoRoot, msg => Log.Information("[Phase 4C.1 Repair] {Status}", msg));
                    Log.Information("Phase 4C.1.1 CAL04 Repair finished successfully!");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4C.1.1 CAL04 Repair failed with error: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        System.Windows.Application.Current.Shutdown();
                    });
                }
            });
        }
        else if (e.Args.Contains("--phase4c2-live-cal01"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4C2LiveCalibrationService>();
                Log.Information("Phase 4C.2 CAL01 Live Repair mode detected via CLI argument. Waiting for Gemini readiness...");

                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60))
                {
                    await Task.Delay(1000);
                }

                if (!vm.IsGeminiReady)
                {
                    Log.Warning("Timed out waiting for Gemini full readiness. Attempting to proceed with current session...");
                }

                try
                {
                    var repoRoot = FindRepoRoot();
                    Log.Information("Executing Phase 4C.2 CAL01 Live Repair in repo: {RepoRoot}", repoRoot);
                    await service.ExecuteCal01LiveRepairAsync(repoRoot, msg => Log.Information("[Phase 4C.2 Live CAL01] {Status}", msg));
                    Log.Information("Phase 4C.2 CAL01 Live Repair finished successfully!");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4C.2 CAL01 Live Repair failed with error: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        System.Windows.Application.Current.Shutdown();
                    });
                }
            });
        }
        else if (e.Args.Contains("--phase4c3-live-cal01"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4C3LiveCalibrationService>();
                Log.Information("Phase 4C.3 CAL01 Live Repair mode detected via CLI argument. Waiting for Gemini readiness...");

                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60))
                {
                    await Task.Delay(1000);
                }

                if (!vm.IsGeminiReady)
                {
                    Log.Warning("Timed out waiting for Gemini full readiness. Attempting to proceed with current session...");
                }

                try
                {
                    var repoRoot = FindRepoRoot();
                    Log.Information("Executing Phase 4C.3 CAL01 Live Repair in repo: {RepoRoot}", repoRoot);
                    await service.ExecuteCal01LiveRepairAsync(repoRoot, msg => Log.Information("[Phase 4C.3 Live CAL01] {Status}", msg));
                    Log.Information("Phase 4C.3 CAL01 Live Repair finished successfully!");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4C.3 CAL01 Live Repair failed with error: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        System.Windows.Application.Current.Shutdown();
                    });
                }
            });
        }
        else if (e.Args.Contains("--phase4d1-live"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4D1LiveVerificationService>();
                Log.Information("Phase 4D.1 Live Verification mode detected via CLI argument. Waiting for Gemini readiness...");

                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(30))
                {
                    await Task.Delay(1000);
                }

                if (!vm.IsGeminiReady)
                {
                    Log.Warning("Gemini readiness wait completed. Proceeding with verification service...");
                }

                try
                {
                    var repoRoot = FindRepoRoot();
                    Log.Information("Executing Phase 4D.1 Live Verification in repo: {RepoRoot}", repoRoot);
                    await service.ExecuteVerificationAsync(repoRoot, msg => Log.Information("[Phase 4D.1 Live] {Status}", msg));
                    Log.Information("Phase 4D.1 Live Verification finished successfully!");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4D.1 Live Verification failed with error: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        System.Windows.Application.Current.Shutdown();
                    });
                }
            });
        }
        else if (e.Args.Contains("--phase4e2-live-gemini"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4E2LiveRestorationService>();
                Log.Information("Phase 4E.2 real Gemini restoration mode detected. Waiting for Gemini readiness...");

                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60))
                    await Task.Delay(1000);

                try
                {
                    var repoRoot = FindRepoRoot();
                    await service.ExecutePhase4E2RegressionAsync(
                        repoRoot,
                        useGemini: true,
                        statusCallback: msg => Log.Information("[Phase 4E.2 Gemini] {Status}", msg));
                    Log.Information("Phase 4E.2 real Gemini restoration completed.");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4E.2 real Gemini restoration failed: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        System.Windows.Application.Current.Shutdown());
                }
            });
        }
        else if (e.Args.Contains("--phase4f1-targeted-recovery"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4F1TargetedRecoveryService>();
                Log.Information("Phase 4F.1 targeted recovery detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60))
                    await Task.Delay(1000);
                try
                {
                    await service.ExecuteAsync(FindRepoRoot(), msg => Log.Information("[Phase 4F.1] {Status}", msg));
                    Log.Information("Phase 4F.1 targeted recovery completed successfully.");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4F.1 targeted recovery stopped: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        System.Windows.Application.Current.Shutdown());
                }
            });
        }
        else if (e.Args.Contains("--phase4f-limited-archive-pilot"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4FLimitedArchivePilotService>();
                Log.Information("Phase 4F limited real archive pilot detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60))
                    await Task.Delay(1000);
                try
                {
                    await service.ExecuteAsync(FindRepoRoot(), msg => Log.Information("[Phase 4F] {Status}", msg));
                    Log.Information("Phase 4F limited archive pilot completed.");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4F limited archive pilot stopped: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        System.Windows.Application.Current.Shutdown());
                }
            });
        }
        else if (e.Args.Contains("--phase4f3-micro-pilot"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4F3MicroPilotService>();
                Log.Information("Phase 4F.3 micro-pilot detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(120))
                    await Task.Delay(1000);

                if (!vm.IsGeminiReady)
                {
                    Log.Error("Timed out waiting for Gemini readiness after 120s.");
                    throw new TimeoutException("Timed out waiting for Gemini readiness.");
                }

                try
                {
                    await service.ExecuteAsync(
                        FindRepoRoot(),
                        msg => Log.Information(msg));
                    Log.Information("Phase 4F.3 micro-pilot completed successfully.");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4F.3 micro-pilot stopped: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        System.Windows.Application.Current.Shutdown());
                }
            });
        }
        else if (e.Args.Contains("--phase4g-20-unseen-pilot"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4GUnseenPilotService>();
                Log.Information("Phase 4G frozen 20-image pilot detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60))
                    await Task.Delay(1000);

                try
                {
                    await service.ExecuteAsync(
                        FindRepoRoot(),
                        msg => Log.Information("[Phase 4G] {Status}", msg));
                    Log.Information("Phase 4G frozen 20-image pilot completed.");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4G frozen 20-image pilot stopped: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        System.Windows.Application.Current.Shutdown());
                }
            });
        }
        else if (e.Args.Contains("--phase4g1-multiview"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4G1MultiviewService>();
                Log.Information("Phase 4G.1 multi-view experiment detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60))
                    await Task.Delay(1000);
                try
                {
                    await service.ExecuteAsync(FindRepoRoot(), msg => Log.Information("[Phase 4G.1] {Status}", msg));
                    Log.Information("Phase 4G.1 multi-view experiment completed.");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4G.1 multi-view experiment stopped: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => System.Windows.Application.Current.Shutdown());
                }
            });
        }
        else if (e.Args.Contains("--phase4g2-scoped-reference"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4G2ScopedReferenceService>();
                Log.Information("Phase 4G.2 scoped reference experiment detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60)) await Task.Delay(1000);
                try { await service.ExecuteAsync(FindRepoRoot(), msg => Log.Information("[Phase 4G.2] {Status}", msg)); }
                catch (Exception ex) { Log.Error(ex, "Phase 4G.2 stopped: {Msg}", ex.Message); }
                finally { await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => System.Windows.Application.Current.Shutdown()); }
            });
        }
        else if (e.Args.Contains("--phase4g2-scope-hardening-rerun"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4G2ScopedReferenceService>();
                Log.Information("Phase 4G.2 scope-hardening rerun detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60)) await Task.Delay(1000);
                try { await service.ExecuteAsync(FindRepoRoot(), msg => Log.Information("[Phase 4G.2 rerun] {Status}", msg), outputDirectoryName: "phase4g2-scope-hardening-rerun"); }
                catch (Exception ex) { Log.Error(ex, "Phase 4G.2 scope-hardening rerun stopped: {Msg}", ex.Message); }
                finally { await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => System.Windows.Application.Current.Shutdown()); }
            });
        }
        else if (e.Args.Contains("--phase4g2-primary-color-rerun"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4G2ScopedReferenceService>();
                Log.Information("Phase 4G.2 primary-color rerun detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60)) await Task.Delay(1000);
                try { await service.ExecuteAsync(FindRepoRoot(), msg => Log.Information("[Phase 4G.2 color] {Status}", msg), outputDirectoryName: "phase4g2-primary-color-rerun"); }
                catch (Exception ex) { Log.Error(ex, "Phase 4G.2 primary-color rerun stopped: {Msg}", ex.Message); }
                finally { await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => System.Windows.Application.Current.Shutdown()); }
            });
        }
        else if (e.Args.Contains("--phase4g2-identity-crop-rerun"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4G2ScopedReferenceService>();
                Log.Information("Phase 4G.2 identity-crop rerun detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60)) await Task.Delay(1000);
                try { await service.ExecuteAsync(FindRepoRoot(), msg => Log.Information("[Phase 4G.2 crop] {Status}", msg), outputDirectoryName: "phase4g2-identity-crop-rerun"); }
                catch (Exception ex) { Log.Error(ex, "Phase 4G.2 identity-crop rerun stopped: {Msg}", ex.Message); }
                finally { await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => System.Windows.Application.Current.Shutdown()); }
            });
        }
        else if (e.Args.Contains("--phase4g2-strong-crop-rerun"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4G2ScopedReferenceService>();
                Log.Information("Phase 4G.2 strong identity-crop rerun detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60)) await Task.Delay(1000);
                try { await service.ExecuteAsync(FindRepoRoot(), msg => Log.Information("[Phase 4G.2 strong crop] {Status}", msg), outputDirectoryName: "phase4g2-strong-crop-rerun"); }
                catch (Exception ex) { Log.Error(ex, "Phase 4G.2 strong identity-crop rerun stopped: {Msg}", ex.Message); }
                finally { await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => System.Windows.Application.Current.Shutdown()); }
            });
        }
        else if (e.Args.Contains("--phase4g2-material-swatch-rerun"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4G2ScopedReferenceService>();
                Log.Information("Phase 4G.2 material-swatch rerun detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60)) await Task.Delay(1000);
                try { await service.ExecuteAsync(FindRepoRoot(), msg => Log.Information("[Phase 4G.2 material swatch] {Status}", msg), outputDirectoryName: "phase4g2-material-swatch-rerun"); }
                catch (Exception ex) { Log.Error(ex, "Phase 4G.2 material-swatch rerun stopped: {Msg}", ex.Message); }
                finally { await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => System.Windows.Application.Current.Shutdown()); }
            });
        }
        else if (e.Args.Contains("--phase4g2-material-swatch-rerun2"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4G2ScopedReferenceService>();
                Log.Information("Phase 4G.2 material-swatch rerun2 detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60)) await Task.Delay(1000);
                try { await service.ExecuteAsync(FindRepoRoot(), msg => Log.Information("[Phase 4G.2 material swatch 2] {Status}", msg), outputDirectoryName: "phase4g2-material-swatch-rerun2"); }
                catch (Exception ex) { Log.Error(ex, "Phase 4G.2 material-swatch rerun2 stopped: {Msg}", ex.Message); }
                finally { await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => System.Windows.Application.Current.Shutdown()); }
            });
        }
        else if (e.Args.Contains("--phase4g2-final-rerun"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4G2ScopedReferenceService>();
                Log.Information("Phase 4G.2 final transport rerun detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60)) await Task.Delay(1000);
                try { await service.ExecuteAsync(FindRepoRoot(), msg => Log.Information("[Phase 4G.2 final] {Status}", msg), outputDirectoryName: "phase4g2-final-rerun2"); }
                catch (Exception ex) { Log.Error(ex, "Phase 4G.2 final rerun stopped: {Msg}", ex.Message); }
                finally { await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => System.Windows.Application.Current.Shutdown()); }
            });
        }
        else if (e.Args.Contains("--phase4f2-general-authority-pilot"))
        {
            _ = Task.Run(async () =>
            {
                var vm = _host.Services.GetRequiredService<MainViewModel>();
                var service = _host.Services.GetRequiredService<Phase4FLimitedArchivePilotService>();
                Log.Information("Phase 4F.2 general-authority pilot detected. Waiting for Gemini readiness...");
                var startWait = DateTime.UtcNow;
                while (!vm.IsGeminiReady && DateTime.UtcNow - startWait < TimeSpan.FromSeconds(60))
                    await Task.Delay(1000);

                try
                {
                    await service.ExecuteAsync(
                        FindRepoRoot(),
                        msg => Log.Information("[Phase 4F.2] {Status}", msg),
                        outputDirectoryName: "phase4f2-general-authority-pilot");
                    Log.Information("Phase 4F.2 general-authority pilot completed.");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4F.2 general-authority pilot stopped: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                        System.Windows.Application.Current.Shutdown());
                }
            });
        }
        else if (e.Args.Contains("--phase4e-pilot"))
        {
            _ = Task.Run(async () =>
            {
                var service = _host.Services.GetRequiredService<Phase4EPilotService>();
                Log.Information("Phase 4E Conditional Production Pilot mode detected via CLI argument.");

                try
                {
                    var repoRoot = FindRepoRoot();
                    Log.Information("Executing Phase 4E Conditional Production Pilot in repo: {RepoRoot}", repoRoot);
                    await service.ExecutePilotAsync(repoRoot, msg => Log.Information("[Phase 4E Pilot] {Status}", msg));
                    Log.Information("Phase 4E Conditional Production Pilot finished successfully!");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Phase 4E Conditional Production Pilot failed with error: {Msg}", ex.Message);
                }
                finally
                {
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        System.Windows.Application.Current.Shutdown();
                    });
                }
            });
        }
    }

    private static string FindRepoRoot()
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "OpenIMG.slnx")))
                return current;
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }

        current = Directory.GetCurrentDirectory();
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "OpenIMG.slnx")))
                return current;
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }

        return Directory.GetCurrentDirectory();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host != null)
        {
            try
            {
                // 1. Stop processing queue
                var queue = _host.Services.GetService<IProcessingQueue>();
                if (queue != null)
                {
                    await queue.StopAsync();
                }

                // 2. Cancel outstanding browser operations & detach
                var webClient = _host.Services.GetService<GeminiWebClient>();
                webClient?.DetachAndCancel();

                // 5. Stop Generic Host & release application resources
                await _host.StopAsync();
                _host.Dispose();
                _host = null;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error during graceful application shutdown");
            }
        }

        // Forced process termination is a last-resort recovery mechanism, only for proven OpenIMG processes
        try
        {
            var appOptions = SettingsService.LoadOrCreateSettings();
            WebView2ProcessHelper.TerminateLingeringWebViewProcesses(appOptions.WebView2ProfilePath);
        }
        catch { }

        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
