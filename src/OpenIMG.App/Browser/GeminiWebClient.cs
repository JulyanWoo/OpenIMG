using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using OpenCvSharp;
using OpenIMG.Application.Abstractions.AI;

namespace OpenIMG.App.Browser;

public class GeminiWebClient : IGeminiWebClient
{
    private static readonly SemaphoreSlim _browserSemaphore = new(1, 1);

    private WebView2? _webView;
    private readonly ILogger<GeminiWebClient> _logger;
    private string? _activeGenerationOperationId;
    private string? _pendingDownloadPath;
    private TaskCompletionSource<string?>? _downloadTcs;
    private volatile bool _downloadIntercepted;

    public GeminiWebClient(ILogger<GeminiWebClient> logger)
    {
        _logger = logger;
    }

    public async Task<IDisposable> AcquireBrowserLockAsync(CancellationToken cancellationToken = default)
    {
        await _browserSemaphore.WaitAsync(cancellationToken);
        return new BrowserLockReleaser(_browserSemaphore);
    }

    private sealed class BrowserLockReleaser : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private int _disposed;

        public BrowserLockReleaser(SemaphoreSlim semaphore) => _semaphore = semaphore;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _semaphore.Release();
            }
        }
    }

    public void AttachWebView(WebView2 webView)
    {
        _webView = webView;
        _webView.CoreWebView2InitializationCompleted += OnCoreWebView2Initialized;
    }

    public void DetachAndCancel()
    {
        try
        {
            _downloadTcs?.TrySetCanceled();
            _pendingDownloadPath = null;
            _activeGenerationOperationId = null;

            var webView = _webView;
            if (webView != null)
            {
                var app = System.Windows.Application.Current;
                if (app?.Dispatcher != null && !app.Dispatcher.HasShutdownStarted)
                {
                    app.Dispatcher.Invoke(() =>
                    {
                        try
                        {
                            if (webView.CoreWebView2 != null)
                            {
                                webView.CoreWebView2.DownloadStarting -= OnDownloadStarting;
                            }
                            webView.CoreWebView2InitializationCompleted -= OnCoreWebView2Initialized;
                        }
                        catch { }
                    });
                }
            }

            _webView = null;
            _logger.LogInformation("GeminiWebClient detached and all pending operations cancelled cleanly.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error detaching GeminiWebClient");
        }
    }

    private void OnCoreWebView2Initialized(object? sender, CoreWebView2InitializationCompletedEventArgs e)
    {
        if (e.IsSuccess && _webView?.CoreWebView2 != null)
        {
            try
            {
                var browserPid = (int)_webView.CoreWebView2.BrowserProcessId;
                WebView2ProcessHelper.TrackProcessId(browserPid);
                _logger.LogInformation("WebView2 Core initialized. Tracked BrowserProcessId: {Pid}", browserPid);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not query CoreWebView2.BrowserProcessId");
            }

            _webView.CoreWebView2.DownloadStarting += OnDownloadStarting;
            _webView.CoreWebView2.NavigationCompleted += async (s, args) =>
            {
                if (args.IsSuccess)
                {
                    await InjectHelperScriptAsync();
                }
            };
        }
        else
        {
            _logger.LogError(e.InitializationException, "WebView2 Core initialization failed.");
        }
    }

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        if (!string.IsNullOrEmpty(_pendingDownloadPath))
        {
            e.ResultFilePath = _pendingDownloadPath;
            e.Handled = true;
            _downloadIntercepted = true;

            var currentTcs = _downloadTcs;
            var currentPath = _pendingDownloadPath;
            var currentOpId = _activeGenerationOperationId ?? "unscoped";

            _logger.LogInformation("CoreWebView2.DownloadStarting intercepted for Op {OpId}. Target: {Target}", currentOpId, currentPath);

            e.DownloadOperation.StateChanged += (s, args) =>
            {
                _logger.LogInformation("CoreWebView2 DownloadOperation StateChanged for Op {OpId}: {State}", currentOpId, e.DownloadOperation.State);
                if (e.DownloadOperation.State == CoreWebView2DownloadState.Completed)
                {
                    _logger.LogInformation("CoreWebView2 download completed successfully for Op {OpId}.", currentOpId);
                    currentTcs?.TrySetResult(currentPath);
                }
                else if (e.DownloadOperation.State == CoreWebView2DownloadState.Interrupted)
                {
                    _logger.LogWarning("CoreWebView2 download interrupted for Op {OpId}. Reason: {Reason}", currentOpId, e.DownloadOperation.InterruptReason);
                    currentTcs?.TrySetResult(null);
                }
            };
        }
        else
        {
            _logger.LogWarning("CoreWebView2.DownloadStarting fired without active pending download path! Cancelling stray download.");
            e.Cancel = true;
            e.Handled = true;
        }
    }

    private async Task InjectHelperScriptAsync()
    {
        if (_webView == null) return;
        try
        {
            await ExecuteScriptAsync(GeminiDomAdapter.HelperScript);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to inject helper script into Gemini DOM");
        }
    }

    private async Task<string> ExecuteScriptAsync(string script)
    {
        if (_webView == null)
            throw new InvalidOperationException("WebView2 is not attached.");

        return await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
        {
            if (_webView.CoreWebView2 == null)
                throw new InvalidOperationException("CoreWebView2 is not initialized.");

            return await _webView.CoreWebView2.ExecuteScriptAsync(script);
        }).Task.Unwrap();
    }

    private async Task<T> LogOperationAsync<T>(string opName, string domCapability, Func<Task<T>> action)
    {
        var startTime = DateTimeOffset.UtcNow;
        _logger.LogInformation("Operation '{OpName}' started at {StartTime} using DOM capability '{DomCapability}'",
            opName, startTime.ToString("o"), domCapability);

        try
        {
            var result = await action();
            var completionTime = DateTimeOffset.UtcNow;
            _logger.LogInformation("Operation '{OpName}' completed successfully at {CompletionTime} (Duration: {Duration:F0}ms)",
                opName, completionTime.ToString("o"), (completionTime - startTime).TotalMilliseconds);
            return result;
        }
        catch (Exception ex)
        {
            var completionTime = DateTimeOffset.UtcNow;
            _logger.LogWarning(ex, "Operation '{OpName}' failed at {CompletionTime} (Duration: {Duration:F0}ms). Reason: {Reason}",
                opName, completionTime.ToString("o"), (completionTime - startTime).TotalMilliseconds, ex.Message);
            throw;
        }
    }

    public async Task<bool> EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        return await LogOperationAsync("EnsureReady", "CoreWebView2 != null check", async () =>
        {
            if (_webView == null) return false;

            var start = DateTime.UtcNow;
            while (DateTime.UtcNow - start < TimeSpan.FromSeconds(30))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var ready = await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => _webView.CoreWebView2 != null);
                if (ready)
                {
                    await InjectHelperScriptAsync();
                    return true;
                }

                await Task.Delay(500, cancellationToken);
            }

            return false;
        });
    }

    public async Task<bool> StartNewChatAsync(CancellationToken cancellationToken = default)
    {
        return await LogOperationAsync("StartNewChat", "findNewChatButton().click()", async () =>
        {
            await InjectHelperScriptAsync();
            var result = await ExecuteScriptAsync(@"
                (function() {
                    var btn = window.__openimg.findNewChatButton();
                    if (btn) {
                        btn.click();
                        return true;
                    }
                    return false;
                })();
            ");

            if (result.Trim() != "true")
            {
                // The Gemini home screen can already be a clean conversation
                // and may not expose a "New chat" control at all. Accept only
                // that explicit empty state; never bypass a conversation with
                // existing assistant responses.
                await InjectHelperScriptAsync();
                var compatibility = await ExecuteScriptAsync("JSON.stringify(window.__openimg.checkCompatibility())");
                _logger.LogWarning("Gemini new-chat control was not found. Current DOM compatibility: {Compatibility}", compatibility);
                var cleanHome = await ExecuteScriptAsync(@"
                    (function() {
                        return !!window.__openimg.findComposer() &&
                               window.__openimg.getAssistantResponseCount() === 0;
                    })();
                ");
                return cleanHome.Trim() == "true";
            }

            // A new chat click is not equivalent to a ready composer. Uploading
            // during the transition can report success while the attachment is
            // discarded by Gemini's still-replacing composer.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Gemini may replace the composer through a SPA navigation
                // after the new-chat click. Re-inject the helper before each
                // probe so the readiness check observes the current DOM.
                await InjectHelperScriptAsync();
                var composerReady = await ExecuteScriptAsync("!!window.__openimg.findComposer()");
                if (composerReady.Trim() == "true")
                    return true;
                await Task.Delay(250, cancellationToken);
            }

            _logger.LogWarning("New Gemini chat did not expose a ready composer within the expected interval.");
            return false;
        });
    }

    public Task<bool> UploadImageAsync(string imagePath, CancellationToken cancellationToken = default)
    {
        return UploadImagesAsync(new[] { imagePath }, cancellationToken);
    }

    public async Task<bool> UploadImagesAsync(IEnumerable<string> imagePaths, CancellationToken cancellationToken = default)
    {
        return await LogOperationAsync<bool>("UploadImages", "Multi-strategy (CDP Intercept / DOM.setFileInputFiles / Upload Menu / Clipboard)", async () =>
        {
            var validPaths = imagePaths.Where(File.Exists).Select(Path.GetFullPath).ToArray();
            if (validPaths.Length == 0)
            {
                _logger.LogWarning("Upload target file(s) do not exist: {Paths}", string.Join(", ", imagePaths));
                return false;
            }

            await InjectHelperScriptAsync();

            var injected = await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                if (_webView?.CoreWebView2 == null) return false;

                // 1. Diagnostic DOM Snapshot
                try
                {
                    var debugInfo = await _webView.CoreWebView2.ExecuteScriptAsync("window.__openimg.getUploadDebugInfo()");
                    _logger.LogInformation("Gemini Upload DOM debug info: {DebugInfo}", debugInfo);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to get upload debug info.");
                }

                var fileChooserTcs = new TaskCompletionSource<bool>();
                EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs>? handler = null;

                try
                {
                    // 2. Enable CDP Page domain and intercept file chooser
                    await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
                    await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", "{\"enabled\": true}");

                    handler = (s, e) =>
                    {
                        _logger.LogInformation("CDP Page.fileChooserOpened event intercepted: {Args}", e.ParameterObjectAsJson);
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
                                {
                                    if (_webView?.CoreWebView2 != null)
                                    {
                                        await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.handleFileChooser",
                                            JsonSerializer.Serialize(new
                                             {
                                                action = "accept",
                                                files = validPaths
                                            }));
                                        _logger.LogInformation("CDP Page.handleFileChooser completed successfully for: {Count} files", validPaths.Length);
                                        fileChooserTcs.TrySetResult(true);
                                    }
                                });
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Failed to respond to Page.handleFileChooser");
                                fileChooserTcs.TrySetException(ex);
                            }
                        });
                    };

                    var receiver = _webView.CoreWebView2.GetDevToolsProtocolEventReceiver("Page.fileChooserOpened");
                    receiver.DevToolsProtocolEventReceived += handler;

                    // 3. Strategy A: Check if input[type='file'] is present in DOM or shadow DOM
                    try
                    {
                        var evalJson = await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                            JsonSerializer.Serialize(new { expression = "window.__openimg.findFileInput()" }));

                        using var evalDoc = JsonDocument.Parse(evalJson);
                        if (evalDoc.RootElement.GetProperty("result").TryGetProperty("objectId", out var objIdProp))
                        {
                            var objId = objIdProp.GetString();
                            if (!string.IsNullOrEmpty(objId))
                            {
                                _logger.LogInformation("Found file input via JS evaluate, requesting CDP nodeId...");
                                var nodeJson = await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("DOM.requestNode",
                                    JsonSerializer.Serialize(new { objectId = objId }));
                                using var nodeDoc = JsonDocument.Parse(nodeJson);
                                var inputNodeId = nodeDoc.RootElement.GetProperty("nodeId").GetInt32();
                                if (inputNodeId > 0)
                                {
                                    _logger.LogInformation("Setting file input files directly on nodeId: {NodeId} ({Count} files)", inputNodeId, validPaths.Length);
                                    await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles",
                                        JsonSerializer.Serialize(new
                                        {
                                            files = validPaths,
                                            nodeId = inputNodeId
                                        }));

                                    await _webView.CoreWebView2.ExecuteScriptAsync(@"
                                        (function() {
                                            var el = window.__openimg.findFileInput();
                                            if (el) {
                                                el.dispatchEvent(new Event('input', { bubbles: true }));
                                                el.dispatchEvent(new Event('change', { bubbles: true }));
                                            }
                                        })();
                                    ");
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Direct file input CDP set failed or not found.");
                    }

                    // 4. Check if attachment is already present
                    await Task.Delay(500, cancellationToken);
                    var rawAttached = await _webView.CoreWebView2.ExecuteScriptAsync("window.__openimg.hasAttachmentPresent()");
                    if (rawAttached.Trim() == "true")
                    {
                        _logger.LogInformation("Attachment confirmed after direct file input injection.");
                        return true;
                    }

                    // 5. Strategy B is intentionally disabled for this one-image operation.
                    // Gemini can complete the native menu upload after the DOM has reported no
                    // attachment. Combining that delayed upload with the clipboard fallback
                    // attaches the same source twice. Direct file-input upload remains first;
                    // clipboard is the deterministic fallback when no input is exposed.
                    var enableNativeMenuUpload = false;
                    if (enableNativeMenuUpload)
                    {
                    _logger.LogInformation("Triggering upload button and checking for menu...");
                    await _webView.CoreWebView2.ExecuteScriptAsync(@"
                        (function() {
                            var btn = window.__openimg.findUploadButton();
                            if (btn) btn.click();
                        })();
                    ");

                    await Task.Delay(400, cancellationToken);

                    // If a menu appeared, click the upload option
                    await _webView.CoreWebView2.ExecuteScriptAsync(@"
                        (function() {
                            window.__openimg.clickUploadMenuItem();
                        })();
                    ");

                    // Wait for CDP file chooser handler to complete (if triggered)
                    var chooserCompleted = await Task.WhenAny(fileChooserTcs.Task, Task.Delay(2500, cancellationToken));
                    if (chooserCompleted == fileChooserTcs.Task && await fileChooserTcs.Task)
                    {
                        _logger.LogInformation("File chooser was intercepted and handled via CDP.");
                    }

                    // 6. The menu/file-chooser path completes asynchronously in Gemini's UI.
                    // Wait for its upload to settle before considering the clipboard fallback.
                    // Falling through after a single short probe can paste the same image while
                    // the chooser upload is still being processed, yielding two attachments.
                    var menuUploadDeadline = DateTime.UtcNow.AddSeconds(5);
                    while (DateTime.UtcNow < menuUploadDeadline)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        rawAttached = await _webView.CoreWebView2.ExecuteScriptAsync("window.__openimg.hasAttachmentPresent()");
                        if (rawAttached.Trim() == "true")
                        {
                            _logger.LogInformation("Attachment confirmed after menu interaction.");
                            return true;
                        }

                        await Task.Delay(500, cancellationToken);
                    }
                    }

                    // 7. Strategy C: Clipboard Paste fallback
                    try
                    {
                        _logger.LogInformation("Attempting clipboard paste fallback for {Count} images", validPaths.Length);
                        var fileDropList = new System.Collections.Specialized.StringCollection();
                        fileDropList.AddRange(validPaths);
                        System.Windows.Clipboard.SetFileDropList(fileDropList);

                        await _webView.CoreWebView2.ExecuteScriptAsync(@"
                            (function() {
                                var composer = window.__openimg.findComposer();
                                if (composer) composer.focus();
                            })();
                        ");

                        await Task.Delay(200, cancellationToken);

                        // Send Ctrl+V key event via CDP
                        await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                            JsonSerializer.Serialize(new { type = "rawKeyDown", windowsVirtualKeyCode = 17, unmodifiedText = "\u0016", text = "\u0016", key = "Control", code = "ControlLeft" }));
                        await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                            JsonSerializer.Serialize(new { type = "keyDown", modifiers = 2, windowsVirtualKeyCode = 86, unmodifiedText = "v", text = "v", key = "v", code = "KeyV" }));
                        await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                            JsonSerializer.Serialize(new { type = "keyUp", modifiers = 2, windowsVirtualKeyCode = 86, unmodifiedText = "v", text = "v", key = "v", code = "KeyV" }));
                        await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                            JsonSerializer.Serialize(new { type = "keyUp", windowsVirtualKeyCode = 17, key = "Control", code = "ControlLeft" }));

                        await Task.Delay(1500, cancellationToken);
                    }
                    catch (Exception clipEx)
                    {
                        _logger.LogWarning(clipEx, "Clipboard paste fallback error.");
                    }

                    // 8. Poll up to 8 seconds for attachment presence
                    var pollStart = DateTime.UtcNow;
                    while (DateTime.UtcNow - pollStart < TimeSpan.FromSeconds(8))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        rawAttached = await _webView.CoreWebView2.ExecuteScriptAsync("window.__openimg.hasAttachmentPresent()");
                        if (rawAttached.Trim() == "true")
                        {
                            _logger.LogInformation("Attachment presence confirmed in Gemini DOM.");
                            return true;
                        }
                        await Task.Delay(500, cancellationToken);
                    }
                }
                finally
                {
                    try
                    {
                        if (handler != null)
                        {
                            var receiver = _webView.CoreWebView2.GetDevToolsProtocolEventReceiver("Page.fileChooserOpened");
                            receiver.DevToolsProtocolEventReceived -= handler;
                        }
                        await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", "{\"enabled\": false}");
                    }
                    catch { }
                }

                return false;
            }).Task.Unwrap();

            return injected;
        });
    }

    public async Task<bool> HasAttachmentAsync(CancellationToken cancellationToken = default)
    {
        await InjectHelperScriptAsync();
        var raw = await ExecuteScriptAsync("window.__openimg.hasAttachmentPresent()");
        return raw.Trim() == "true";
    }

    public async Task<int> GetAttachmentCountAsync(CancellationToken cancellationToken = default)
    {
        await InjectHelperScriptAsync();
        var raw = await ExecuteScriptAsync("window.__openimg.getAttachmentCount()");
        return int.TryParse(raw.Trim(), out var c) ? c : 0;
    }

    public async Task<List<string>> GetAttachmentChipsAsync(CancellationToken cancellationToken = default)
    {
        await InjectHelperScriptAsync();
        var raw = await ExecuteScriptAsync("JSON.stringify(window.__openimg.getAttachmentChips())");
        try
        {
            var unescaped = JsonSerializer.Deserialize<string>(raw) ?? raw;
            return JsonSerializer.Deserialize<List<string>>(unescaped) ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    public async Task<int> ClearAttachmentsAsync(CancellationToken cancellationToken = default)
    {
        await InjectHelperScriptAsync();
        var raw = await ExecuteScriptAsync("window.__openimg.clearAttachments()");
        return int.TryParse(raw.Trim(), out var c) ? c : 0;
    }

    public async Task<int> GetAssistantResponseCountAsync(CancellationToken cancellationToken = default)
    {
        await InjectHelperScriptAsync();
        var raw = await ExecuteScriptAsync("window.__openimg.getAssistantResponseCount()");
        return int.TryParse(raw.Trim(), out var c) ? c : 0;
    }

    public async Task<int> GetGeneratedImageCountAsync(CancellationToken cancellationToken = default)
    {
        await InjectHelperScriptAsync();
        var raw = await ExecuteScriptAsync("window.__openimg.getGeneratedImageCount()");
        return int.TryParse(raw.Trim(), out var c) ? c : 0;
    }

    public async Task<bool> SendPromptAsync(string prompt, CancellationToken cancellationToken = default)
    {
        return await LogOperationAsync("SendPrompt", "setComposerText + clickSend", async () =>
        {
            await InjectHelperScriptAsync();
            var escaped = JsonSerializer.Serialize(prompt);
            var setTextScript = $"window.__openimg.setComposerText({escaped});";
            var textSet = await ExecuteScriptAsync(setTextScript);

            await Task.Delay(500, cancellationToken);
            var sendResult = await ExecuteScriptAsync("window.__openimg.clickSend()");
            return sendResult.Trim() == "true";
        });
    }

    public async Task<bool> WaitForResponseAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return await LogOperationAsync("WaitForResponse", "ReadLatestTextResponse polling", async () =>
        {
            var start = DateTime.UtcNow;
            string lastText = string.Empty;
            int stableCount = 0;

            while (DateTime.UtcNow - start < timeout)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentText = await ReadLatestTextResponseAsync(cancellationToken);

                if (!string.IsNullOrWhiteSpace(currentText))
                {
                    if (currentText.Length == lastText.Length && currentText == lastText)
                    {
                        stableCount++;
                        if (stableCount >= 2) return true;
                    }
                    else
                    {
                        lastText = currentText;
                        stableCount = 0;
                    }
                }

                await Task.Delay(1500, cancellationToken);
            }

            return false;
        });
    }

    public async Task<string> ReadLatestTextResponseAsync(CancellationToken cancellationToken = default)
    {
        await InjectHelperScriptAsync();
        var raw = await ExecuteScriptAsync("window.__openimg.getLatestTextResponse()");
        if (string.IsNullOrWhiteSpace(raw) || raw == "null") return string.Empty;

        try
        {
            return JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
        }
        catch
        {
            return raw;
        }
    }

    public async Task<bool> WaitForGeneratedImageAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return await WaitForScopedGeneratedImageAsync(0, 0, timeout, cancellationToken);
    }

    public async Task<bool> WaitForScopedGeneratedImageAsync(
        int baselineResponseCount,
        int baselineImageCount,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        return await LogOperationAsync("WaitForScopedGeneratedImage",
            $"getScopedGeneratedImageSrc({baselineResponseCount}, {baselineImageCount}) polling", async () =>
        {
            var start = DateTime.UtcNow;
            int pollCount = 0;
            string? lastCandidate = null;
            int stableCandidateCount = 0;

            while (DateTime.UtcNow - start < timeout)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var imgSrc = await ExecuteScriptAsync($"window.__openimg.getScopedGeneratedImageSrc({baselineResponseCount}, {baselineImageCount})");
                if (!string.IsNullOrWhiteSpace(imgSrc) && imgSrc != "null" && imgSrc != "\"\"")
                {
                    if (string.Equals(imgSrc, lastCandidate, StringComparison.Ordinal))
                    {
                        stableCandidateCount++;
                        if (stableCandidateCount >= 2)
                            return true;
                    }
                    else
                    {
                        lastCandidate = imgSrc;
                        stableCandidateCount = 1;
                    }
                }
                else
                {
                    lastCandidate = null;
                    stableCandidateCount = 0;
                }

                pollCount++;
                await Task.Delay(2000, cancellationToken);
            }

            return false;
        });
    }

    public async Task<string?> DownloadLatestGeneratedImageAsync(
        string destinationTempPath,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        return await DownloadScopedGeneratedImageAsync("latest", destinationTempPath, 0, 0, timeout, cancellationToken);
    }

    public async Task<string?> DownloadScopedGeneratedImageAsync(
        string generationOperationId,
        string destinationTempPath,
        int baselineResponseCount,
        int baselineImageCount,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        return await LogOperationAsync($"DownloadScopedGeneratedImage [{generationOperationId}]",
            $"triggerScopedImageDownload({baselineResponseCount}, {baselineImageCount})", async () =>
        {
            var isAttached = await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => _webView?.CoreWebView2 != null);
            if (!isAttached)
            {
                _logger.LogWarning("CoreWebView2 is not initialized for scoped download.");
                return null;
            }

            var dir = Path.GetDirectoryName(destinationTempPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            _activeGenerationOperationId = generationOperationId;
            _pendingDownloadPath = destinationTempPath;
            _downloadIntercepted = false;
            _downloadTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var deadline = DateTime.UtcNow + timeout;
            var browserFetchAttempted = false;
            var triggerAttempt = 0;

            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (TryVerifyImage(destinationTempPath, out var w, out var h))
                    {
                        _logger.LogInformation("[{OpId}] Image verified on disk at destination path. Dimensions: {W}x{H}", generationOperationId, w, h);
                        return destinationTempPath;
                    }

                    if (_downloadTcs.Task.IsCompleted)
                    {
                        var res = await _downloadTcs.Task;
                        if (TryVerifyImage(res, out var nw, out var nh))
                        {
                            _logger.LogInformation("[{OpId}] Image download verified via native DownloadStarting. Dimensions: {W}x{H}", generationOperationId, nw, nh);
                            return res;
                        }
                    }

                    if (!_downloadIntercepted)
                    {
                        triggerAttempt++;
                        _logger.LogInformation("[{OpId}] Attempting Gemini scoped download trigger (attempt {Attempt})...", generationOperationId, triggerAttempt);
                        await ExecuteScriptAsync($"window.__openimg.triggerScopedImageDownload({baselineResponseCount}, {baselineImageCount})");
                    }

                    var remaining = deadline - DateTime.UtcNow;
                    var waitDuration = remaining < TimeSpan.FromSeconds(15) ? remaining : TimeSpan.FromSeconds(15);
                    if (waitDuration > TimeSpan.Zero)
                    {
                        var waitTask = Task.Delay(waitDuration, cancellationToken);
                        var completedTask = await Task.WhenAny(_downloadTcs.Task, waitTask);
                        if (completedTask == _downloadTcs.Task)
                        {
                            var nativeDownloaded = await _downloadTcs.Task;
                            if (TryVerifyImage(nativeDownloaded, out var nativeWidth, out var nativeHeight))
                            {
                                return nativeDownloaded;
                            }
                        }
                    }

                    if (TryVerifyImage(destinationTempPath, out var wAfter, out var hAfter))
                    {
                        return destinationTempPath;
                    }

                    if (!browserFetchAttempted && triggerAttempt >= 2)
                    {
                        browserFetchAttempted = true;
                        _logger.LogInformation("[{OpId}] Trying in-browser fetchScopedImageAsDataUrl fallback...", generationOperationId);
                        var fetchedPath = await TryFetchScopedGeneratedImageInBrowserAsync(destinationTempPath, baselineResponseCount, baselineImageCount, cancellationToken);
                        if (TryVerifyImage(fetchedPath, out var fetchedWidth, out var fetchedHeight))
                        {
                            return fetchedPath;
                        }
                    }

                    await Task.Delay(1000, cancellationToken);
                }

                _logger.LogWarning("[{OpId}] Scoped download failed after {Attempt} attempts.", generationOperationId, triggerAttempt);
                return null;
            }
            finally
            {
                _activeGenerationOperationId = null;
                _pendingDownloadPath = null;
                _downloadTcs = null;
                _downloadIntercepted = false;
            }
        });
    }

    private static bool TryVerifyImage(string? path, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        using var mat = Cv2.ImRead(path);
        if (mat.Empty() || mat.Width <= 0 || mat.Height <= 0)
            return false;

        width = mat.Width;
        height = mat.Height;
        return true;
    }

    private async Task<string?> TryFetchScopedGeneratedImageInBrowserAsync(
        string destinationTempPath,
        int baselineResponseCount,
        int baselineImageCount,
        CancellationToken cancellationToken)
    {
        try
        {
            var evalJson = await System.Windows.Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                if (_webView?.CoreWebView2 == null) return null;
                return await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "Runtime.evaluate",
                    JsonSerializer.Serialize(new
                    {
                        expression = $"window.__openimg.fetchScopedImageAsDataUrl({baselineResponseCount}, {baselineImageCount})",
                        awaitPromise = true,
                        returnByValue = true
                    }));
            }).Task.Unwrap();

            if (string.IsNullOrEmpty(evalJson))
                return null;

            using var evalDoc = JsonDocument.Parse(evalJson);
            if (!evalDoc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("value", out var value))
            {
                return null;
            }

            var dataUrl = value.GetString();
            if (string.IsNullOrWhiteSpace(dataUrl))
                return null;

            var commaIndex = dataUrl.IndexOf(',');
            if (commaIndex <= 0)
                return null;

            var bytes = Convert.FromBase64String(dataUrl[(commaIndex + 1)..]);
            await File.WriteAllBytesAsync(destinationTempPath, bytes, cancellationToken);
            return destinationTempPath;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to download image via in-browser context fetch.");
            return null;
        }
    }

    public async Task<string> GetBrowserStateSnapshotJsonAsync(CancellationToken cancellationToken = default)
    {
        await InjectHelperScriptAsync();
        return await ExecuteScriptAsync("window.__openimg.getBrowserStateSnapshot()");
    }

    public async Task<bool> DetectAuthenticationRequiredAsync(CancellationToken cancellationToken = default)
    {
        await InjectHelperScriptAsync();
        var compat = await CheckCompatibilityAsync(cancellationToken);
        return !compat.Authenticated;
    }

    public async Task<bool> DetectUsageLimitAsync(CancellationToken cancellationToken = default)
    {
        await InjectHelperScriptAsync();
        var raw = await ExecuteScriptAsync("window.__openimg.detectBlockingOrCaptcha()");
        return raw.Trim() == "true";
    }

    public async Task<bool> DetectBlockingStateAsync(CancellationToken cancellationToken = default)
    {
        return await DetectUsageLimitAsync(cancellationToken);
    }

    public async Task<GeminiCompatibilityReport> CheckCompatibilityAsync(CancellationToken cancellationToken = default)
    {
        return await LogOperationAsync("CheckCompatibility", "window.__openimg.checkCompatibility()", async () =>
        {
            await InjectHelperScriptAsync();
            var jsonRaw = await ExecuteScriptAsync("JSON.stringify(window.__openimg.checkCompatibility())");

            if (string.IsNullOrWhiteSpace(jsonRaw) || jsonRaw == "null")
            {
                return new GeminiCompatibilityReport
                {
                    PageLoaded = false,
                    DiagnosticDetails = "WebView2 was unable to execute compatibility script."
                };
            }

            try
            {
                var unescaped = JsonSerializer.Deserialize<string>(jsonRaw) ?? jsonRaw;
                var report = JsonSerializer.Deserialize<GeminiCompatibilityReport>(unescaped, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                }) ?? new GeminiCompatibilityReport();

                return report;
            }
            catch (Exception ex)
            {
                return new GeminiCompatibilityReport
                {
                    PageLoaded = true,
                    DiagnosticDetails = $"Error parsing compatibility report: {ex.Message}"
                };
            }
        });
    }

    public async Task<(bool Success, string Response)> PerformHandshakeAsync(CancellationToken cancellationToken = default)
    {
        return await LogOperationAsync("PerformHandshake", "new chat + prompt OPENIMG_READY + response check", async () =>
        {
            await StartNewChatAsync(cancellationToken);
            await Task.Delay(1000, cancellationToken);

            var handshakePrompt = "Reply with exactly:\nOPENIMG_READY";
            var sent = await SendPromptAsync(handshakePrompt, cancellationToken);
            if (!sent)
            {
                _logger.LogWarning("Failed to send handshake prompt via composer.");
                return (false, "Failed to send prompt");
            }

            var responded = await WaitForResponseAsync(TimeSpan.FromSeconds(30), cancellationToken);
            if (!responded)
            {
                _logger.LogWarning("Timed out waiting for handshake response.");
                return (false, "Timeout waiting for response");
            }

            var response = await ReadLatestTextResponseAsync(cancellationToken);
            _logger.LogInformation("Handshake response text: '{Response}'", response);

            var isSuccess = response.Contains("OPENIMG_READY", StringComparison.OrdinalIgnoreCase);
            if (isSuccess)
            {
                _logger.LogInformation("Gemini live text-only handshake confirmed successfully: OPENIMG_READY received.");
            }
            else
            {
                _logger.LogWarning("Gemini live text-only handshake mismatch. Expected 'OPENIMG_READY', got: '{Response}'", response);
            }

            return (isSuccess, response);
        });
    }
}
