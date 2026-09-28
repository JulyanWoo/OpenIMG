using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Web.WebView2.Core;
using OpenIMG.App.Browser;
using OpenIMG.App.ViewModels;
using OpenIMG.App.Views;
using OpenIMG.Application.Abstractions.Persistence;
using OpenIMG.Application.Abstractions.Storage;
using OpenIMG.Application.Configuration;

namespace OpenIMG.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly GeminiWebClient _webClient;
    private readonly IServiceProvider _serviceProvider;
    private readonly OpenImgOptions _options;

    public MainWindow(
        MainViewModel viewModel,
        GeminiWebClient webClient,
        IServiceProvider serviceProvider,
        OpenImgOptions options)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _webClient = webClient;
        _serviceProvider = serviceProvider;
        _options = options;

        DataContext = _viewModel;
        Loaded += OnMainWindowLoaded;
        Closing += OnMainWindowClosing;
        Closed += OnMainWindowClosed;
    }

    private async void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        try
        {
            if (_viewModel.IsQueueRunning)
            {
                await _viewModel.StopQueueAsync();
            }

            _webClient.DetachAndCancel();
            GeminiWebView?.Dispose();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Error during MainWindow closing cleanup");
        }
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        try
        {
            WebView2ProcessHelper.TerminateLingeringWebViewProcesses(_options.WebView2ProfilePath);
        }
        catch { }
    }

    private async void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.InitializeAsync();
            await InitializeWebViewAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Unhandled exception during MainWindow load");
            MessageBox.Show($"Initialization error: {ex.Message}", "OpenIMG Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task InitializeWebViewAsync()
    {
        var profilePath = _options.WebView2ProfilePath;
        Directory.CreateDirectory(profilePath);

        // Pre-emptively terminate any orphaned msedgewebview2 processes locking our profile
        WebView2ProcessHelper.TerminateLingeringWebViewProcesses(profilePath);

        try
        {
            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: profilePath);

            _webClient.AttachWebView(GeminiWebView);

            await GeminiWebView.EnsureCoreWebView2Async(env);

            GeminiWebView.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            GeminiWebView.CoreWebView2.Settings.IsGeneralAutofillEnabled = false;

            GeminiWebView.Source = new Uri("https://gemini.google.com/");
        }
        catch (Exception ex)
        {
            // If resource busy error 0x800700AA occurs, force clean and retry once
            if (ex.HResult == unchecked((int)0x800700AA) || ex.Message.Contains("0x800700AA"))
            {
                Serilog.Log.Warning("WebView2 folder locked (0x800700AA). Cleaning lingering processes and retrying...");
                WebView2ProcessHelper.TerminateAllOurWebViewProcesses(profilePath);
                await Task.Delay(1000);

                try
                {
                    var env = await CoreWebView2Environment.CreateAsync(null, profilePath);
                    _webClient.AttachWebView(GeminiWebView);
                    await GeminiWebView.EnsureCoreWebView2Async(env);
                    GeminiWebView.Source = new Uri("https://gemini.google.com/");
                    return;
                }
                catch (Exception retryEx)
                {
                    Serilog.Log.Error(retryEx, "Retry failed initializing WebView2");
                }
            }

            Serilog.Log.Error(ex, "Error initializing WebView2 browser");
            MessageBox.Show($"Error initializing WebView2 browser: {ex.Message}", "WebView2 Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnOpenReviewClicked(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedAsset == null)
        {
            MessageBox.Show("Please select an image first to inspect its review details.", "OpenIMG", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var assetRepo = _serviceProvider.GetRequiredService<IImageAssetRepository>();
        var fileService = _serviceProvider.GetRequiredService<IFileSystemService>();

        var reviewVm = new ReviewViewModel(_viewModel.SelectedAsset.Asset, assetRepo, fileService);
        var reviewDialog = new ReviewDialog(reviewVm)
        {
            Owner = this
        };
        reviewDialog.ShowDialog();
        _viewModel.SelectedAsset.RefreshState();
    }

    private void OnOpenSettingsClicked(object sender, RoutedEventArgs e)
    {
        var settingsVm = new SettingsViewModel(_options);
        var settingsDialog = new SettingsDialog(settingsVm)
        {
            Owner = this
        };
        settingsDialog.ShowDialog();
    }
}