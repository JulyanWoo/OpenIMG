using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using OpenIMG.App.Browser;
using OpenIMG.Application.Configuration;
using OpenIMG.Core.Models;

namespace OpenIMG.App;

/// <summary>
/// Engineering window for one GPT two-attachment operation. The normal
/// product window hosts GPT directly; this command window remains only as a
/// deterministic one-operation verification path.
/// </summary>
public partial class GptSpikeWindow : Window
{
    private readonly GptWebClient _client;
    private readonly GptWebProvider _provider;
    private readonly OpenImgOptions _options;
    private bool _initialized;

    public GptSpikeWindow(GptWebClient client, GptWebProvider provider, OpenImgOptions options)
    {
        InitializeComponent();
        _client = client;
        _provider = provider;
        _options = options;
        Loaded += OnLoadedAsync;
        Closed += (_, _) => _client.DetachAndCancel();
    }

    public async Task RunAsync(string originalPath, string draftPath, string outputDirectory, CancellationToken cancellationToken = default)
    {
        if (!_initialized)
            throw new InvalidOperationException("GPT spike WebView2 is not initialized.");
        if (!File.Exists(originalPath)) throw new FileNotFoundException("Original image does not exist.", originalPath);
        if (!File.Exists(draftPath)) throw new FileNotFoundException("Gemini draft does not exist.", draftPath);

        Directory.CreateDirectory(outputDirectory);
        var operationId = $"gpt_spike_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}";
        var context = new GenerationOwnershipContext
        {
            GenerationOperationId = operationId,
            ExpectedSourcePath = originalPath,
            ExpectedSecondarySourcePath = draftPath,
            ProviderName = "GPT"
        };
        var prompt = "IMAGE 1 is physical truth. IMAGE 2 is only a photographic draft. Produce one final image: keep every physical component, geometry, material, color, opening and permanent scene detail from IMAGE 1; keep only legitimate sharpness, clarity, exposure and noise improvements from IMAGE 2; never invent or redesign anything.";
        var started = DateTimeOffset.UtcNow;
        Exception? failure = null;
        string? finalPath = null;
        try
        {
            finalPath = await _provider.GenerateCorrectedAsync(originalPath, draftPath, prompt, outputDirectory, context, cancellationToken);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        var diagnostics = await _client.GetOperationDiagnosticsJsonAsync(cancellationToken);
        var telemetry = new
        {
            OperationId = operationId,
            Provider = "GPT",
            OriginalPath = originalPath,
            DraftPath = draftPath,
            ExpectedAttachmentCount = 2,
            ObservedAttachmentCount = context.AttachmentCountAfterUpload,
            UploadCompleted = context.AttachmentCountAfterUpload == 2,
            PromptSubmitted = context.PromptSentAt.HasValue,
            GenerationCompleted = finalPath != null,
            DownloadObserved = context.DownloadOwnedByCurrentOperation,
            DownloadedFile = finalPath,
            GeneratedSha256 = context.DownloadedCandidateSha256,
            StartedAt = started,
            CompletedAt = DateTimeOffset.UtcNow,
            DurationSeconds = (DateTimeOffset.UtcNow - started).TotalSeconds,
            Failure = failure?.ToString(),
            DomDiagnostics = diagnostics
        };
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "gpt_web_spike_telemetry.json"), JsonSerializer.Serialize(telemetry, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
        if (failure != null) throw failure;
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            // The CLI spike uses the same dedicated GPT profile as the normal
            // product window. It must be run with the normal window closed
            // because it creates its own WebView2 environment.
            var profilePath = _options.GptWebView2ProfilePath;
            Directory.CreateDirectory(profilePath);
            var environment = await CoreWebView2Environment.CreateAsync(null, profilePath);
            _client.AttachWebView(GptWebView);
            await GptWebView.EnsureCoreWebView2Async(environment);
            GptWebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            GptWebView.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            GptWebView.CoreWebView2.Settings.IsGeneralAutofillEnabled = false;
            GptWebView.Source = new Uri("https://chatgpt.com/");
            _initialized = true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "GPT WebView2 spike initialization failed.");
            MessageBox.Show(this, ex.Message, "GPT WebView2 Spike", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
