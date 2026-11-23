using System.IO;
using System.Text;
using System.Text.Json;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIMG.App.Browser;
using OpenIMG.Application.Restoration;

namespace OpenIMG.Tests;

[Trait("Category", "WebView2")]
public sealed class GptGeneratedImageDomTests
{
    private const string Prompt = "Restore this photograph.";

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(2, true, false)]
    [InlineData(2, true, true)]
    public async Task DownloadsFirstOwnedOptionWithoutNavigatingOrSelectingInputOrPreviousResponse(int count, bool separateGalleries, bool previousResponse)
    {
        await using var host = await DomHost.StartAsync(Markup(count, separateGalleries, previousResponse));
        await host.RunAsync(async core =>
        {
            var navigations = 0;
            core.NavigationStarting += (_, _) => navigations++;
            var session = new GptGeneratedImageDownloadSession("/c/operation", previousResponse ? 1 : 0, Prompt);
            var control = await session.PrepareAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.Equal(count, session.CandidateCount);
            Assert.Equal("Download", control.AriaLabel);
            Assert.Equal("\"option-0\"", await core.ExecuteScriptAsync("window.openedOption"));
            Assert.Equal(0, navigations);
        });
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("/c/operation", 1)]
    [InlineData("/c/operation", 2)]
    public async Task DownloadsStablePostSubmissionImageFromImageOnlyViewerWithoutNavigatingAway(string? savedPath, int options)
    {
        await using var host = await DomHost.StartAsync("<p>GPT image workspace</p>");
        await host.RunAsync(async core =>
        {
            var navigations = 0;
            core.NavigationStarting += (_, _) => navigations++;
            var session = new GptGeneratedImageDownloadSession(savedPath, 0, Prompt);
            await session.Viewer.CaptureBaselineAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), CancellationToken.None);
            var gallery = string.Concat(Enumerable.Range(0, options).Select(index => "<div data-testid='generated-image-gallery'><button aria-label='Generated image' onclick='openImage(this.querySelector(\"img\"))'>" + Image("new-result-" + index, index == 0 ? "red" : "blue") + "</button></div>"));
            await core.ExecuteScriptAsync("document.querySelector('main').innerHTML=" + JsonSerializer.Serialize(gallery));
            var imageDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (await core.ExecuteScriptAsync("Array.from(document.images).every(i=>i.complete&&i.naturalWidth>120)") != "true" && DateTimeOffset.UtcNow < imageDeadline)
                await Task.Delay(50);

            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, session);
            try
            {
                var result = await client.WaitForCurrentResponseImageAsync(0, TimeSpan.FromSeconds(5));
                Assert.True(result.GenerationCompleted, result.FailureReason);
                var destination = Path.Combine(host.Root, "live-image-viewer", "result.png");
                await client.DownloadLatestGeneratedImageAsync("live-image-viewer", destination, TimeSpan.FromSeconds(5));
                Assert.True(File.Exists(destination));
                Assert.True(session.DownloadOwnershipVerified);
                Assert.True(session.ViewerBoundDownloadCandidate);
                Assert.Equal("1", await core.ExecuteScriptAsync("window.downloadClicks"));
                Assert.Equal(0, navigations);
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Theory]
    [InlineData("source")]
    [InlineData("route")]
    [InlineData("prompt")]
    [InlineData("warning")]
    [InlineData("detached")]
    [InlineData("ambiguousControl")]
    public async Task LiveViewerRechecksOwnershipAndProviderStateAtTheActualClick(string mutation)
    {
        await using var host = await DomHost.StartAsync("<p>Before submission</p>");
        await host.RunAsync(async core =>
        {
            await core.ExecuteScriptAsync(GptDomAdapter.HelperScript);
            var session = new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt);
            await session.Viewer.CaptureBaselineAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), CancellationToken.None);
            var gallery = "<div data-testid='generated-image-gallery'><button onclick='openImage(this.querySelector(\"img\"))'>" + Image("new", "red") + "</button></div>";
            await core.ExecuteScriptAsync("document.querySelector('main').innerHTML=" + JsonSerializer.Serialize(gallery));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (await core.ExecuteScriptAsync("Array.from(document.images).every(i=>i.complete&&i.naturalWidth>120)") != "true" && DateTimeOffset.UtcNow < deadline)
                await Task.Delay(50);
            for (var index = 0; index < 3; index++)
                await session.ObserveViewerAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), CancellationToken.None);
            var control = await session.PrepareAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), TimeSpan.FromSeconds(2), CancellationToken.None);
            await core.ExecuteScriptAsync(mutation switch
            {
                "source" => "document.querySelector('[data-testid=generated-image-gallery] img').src='data:image/png;base64,AA=='",
                "route" => "history.replaceState(null,'','/c/different')",
                "prompt" => "var u=document.createElement('div');u.setAttribute('data-message-author-role','user');u.textContent='Different prompt';document.body.append(u)",
                "warning" => "var a=document.createElement('div');a.setAttribute('role','alert');a.textContent='Rate limit reached';document.body.append(a)",
                "ambiguousControl" => "var b=document.querySelector('#viewer button').cloneNode(true);b.style.right='120px';document.querySelector('#viewer').append(b)",
                _ => "document.querySelector('[data-testid=generated-image-gallery]').remove()"
            });
            Assert.Equal("false", await core.ExecuteScriptAsync(session.GetOwnedClickScript(control.ElementToken!)));
            Assert.Equal("0", await core.ExecuteScriptAsync("window.downloadClicks||0"));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveViewerCannotAuthorizeAnOldGalleryOrAnotherConversation(bool oldGallery)
    {
        var gallery = "<div data-testid='generated-image-gallery'><button onclick='openImage(this.querySelector(\"img\"))'>" + Image("candidate", "red") + "</button></div>";
        await using var host = await DomHost.StartAsync(oldGallery ? gallery : "<p>Before submission</p>");
        await host.RunAsync(async core =>
        {
            await core.ExecuteScriptAsync(GptDomAdapter.HelperScript);
            var session = new GptGeneratedImageDownloadSession(oldGallery ? "/c/operation" : "/c/different", 0, Prompt);
            await session.Viewer.CaptureBaselineAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), CancellationToken.None);
            if (!oldGallery)
                await core.ExecuteScriptAsync("document.querySelector('main').innerHTML=" + JsonSerializer.Serialize(gallery));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (await core.ExecuteScriptAsync("Array.from(document.images).every(i=>i.complete&&i.naturalWidth>120)") != "true" && DateTimeOffset.UtcNow < deadline)
                await Task.Delay(50);
            for (var index = 0; index < 3; index++)
                await session.ObserveViewerAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), CancellationToken.None);
            Assert.Null(await session.FindLiveViewerDownloadControlAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), CancellationToken.None));
            Assert.False(session.DownloadOwnershipVerified);
            Assert.Equal("0", await core.ExecuteScriptAsync("window.downloadClicks||0"));
        });
    }

    [Fact]
    public async Task RecoveryRedirectToNewChatStopsWithoutWaitingForTheGenerationDeadline()
    {
        var markup = "<div role='dialog'><div data-testid='generated-image-gallery'><button onclick='openImage(this.querySelector(\"img\"))'>" + Image("existing", "red") + "</button></div></div>";
        await using var host = await DomHost.StartAsync(markup);
        await host.RunAsync(async core =>
        {
            core.WebResourceRequested += (_, args) =>
            {
                if (args.Request.Uri.StartsWith("https://chatgpt.com/", StringComparison.Ordinal))
                    args.Response = core.Environment.CreateWebResourceResponse(
                        new MemoryStream(Encoding.UTF8.GetBytes("<script>history.replaceState(null,'','/')</script><p>New chat</p>")), 200, "OK", "Content-Type: text/html");
            };
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt));
            try
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var result = await client.WaitForCurrentResponseImageAsync(0, TimeSpan.FromSeconds(8));
                Assert.Equal("RecoveryRequired", result.FailureStage);
                Assert.Contains("SavedConversationUnavailable", result.FailureReason);
                Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5));
                Assert.Equal("0", await core.ExecuteScriptAsync("window.downloadClicks||0"));
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Fact]
    public async Task ConversationErrorThenUserRetryContinuesWatchingWithoutAnotherSubmission()
    {
        await using var host = await DomHost.StartAsync("<p>No se ha podido cargar esta conversación de ChatGPT</p><button id='retry'>Reintentar</button>");
        await host.RunAsync(async core =>
        {
            var markup = JsonSerializer.Serialize(Markup(2, true, false));
            await core.ExecuteScriptAsync($"document.querySelector('#retry').onclick=function(){{document.querySelector('#content').innerHTML={markup};window.retryCount=1;}};setTimeout(()=>document.querySelector('#retry').click(),350);");
            var session = new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt);

            var control = await session.PrepareAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.NotNull(control);
            Assert.Equal("1", await core.ExecuteScriptAsync("window.retryCount"));
            Assert.Equal("1", await core.ExecuteScriptAsync("document.querySelectorAll('[data-message-author-role=user]').length"));
        });
    }

    [Fact]
    public async Task WrongConversationIsRejectedBeforeAnyImageIsOpened()
    {
        await using var host = await DomHost.StartAsync(Markup(2, true, false));
        await host.RunAsync(async core =>
        {
            var session = new GptGeneratedImageDownloadSession("/c/another-operation", 0, Prompt);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.PrepareAsync(
                (script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), TimeSpan.FromSeconds(2), CancellationToken.None));
            Assert.Equal("null", await core.ExecuteScriptAsync("window.openedOption||null"));
        });
    }

    [Fact]
    public async Task UnavailableConversationHasBoundedTimeout()
    {
        await using var host = await DomHost.StartAsync("<p>Conversation unavailable</p>");
        await host.RunAsync(async core =>
        {
            var session = new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt);
            var exception = await Assert.ThrowsAsync<TimeoutException>(() => session.PrepareAsync(
                (script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), TimeSpan.FromMilliseconds(400), CancellationToken.None));
            Assert.Contains("ConversationUnavailable", exception.Message);
        });
    }

    [Fact]
    public async Task VisibleProviderWarningStopsBeforeOpeningAnImage()
    {
        await using var host = await DomHost.StartAsync(Markup(2, true, false) + "<div role='alert'>Rate limit reached</div>");
        await host.RunAsync(async core =>
        {
            var session = new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => session.PrepareAsync(
                (script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), TimeSpan.FromSeconds(2), CancellationToken.None));
            Assert.Contains("provider warning", exception.Message);
            Assert.Equal("null", await core.ExecuteScriptAsync("window.openedOption||null"));
        });
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task ClientSavesNativeDownloadAndOnlyNavigatesForExplicitRecovery(int optionCount, bool recovery)
    {
        await using var host = await DomHost.StartAsync(Markup(optionCount, true, false));
        await host.RunAsync(async core =>
        {
            var navigations = 0;
            core.NavigationStarting += (_, _) => navigations++;
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            if (recovery)
                await core.ExecuteScriptAsync("history.replaceState(null,'','/c/different-conversation')");
            else
                typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(client, new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt));
            var destination = Path.Combine(host.Root, "owned-operation", "gpt-final.png");
            try
            {
                var downloaded = recovery
                    ? await client.RecoverGeneratedImageAsync("/c/operation", 0, Prompt, "test-owned-operation", destination, TimeSpan.FromSeconds(10))
                    : await client.DownloadLatestGeneratedImageAsync("test-owned-operation", destination, TimeSpan.FromSeconds(10));
                Assert.Equal(destination, downloaded);
                Assert.True(File.Exists(destination));
                Assert.True(new FileInfo(destination).Length > 8);
                Assert.Equal(recovery ? 1 : 0, navigations);
                Assert.Equal("\"option-0\"", await core.ExecuteScriptAsync("window.openedOption"));
            }
            catch (Exception error)
            {
                var diagnostic = await core.ExecuteScriptAsync("JSON.stringify({path:location.pathname,opened:window.openedOption,clicks:window.downloadClicks||0,buttons:Array.from(document.querySelectorAll('#viewer button')).map(b=>({label:b.getAttribute('aria-label'),x:b.getBoundingClientRect().x,y:b.getBoundingClientRect().y}))})");
                throw new Xunit.Sdk.XunitException(error.Message + " Fixture diagnostic: " + diagnostic);
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Fact]
    public async Task SafeDiagnosticsReadTheActualSessionWithoutOpeningImagesOrLeakingPageText()
    {
        await using var host = await DomHost.StartAsync(Markup(1, true, false) + "<p>PRIVATE_ACCOUNT_TEXT</p>");
        await host.RunAsync(async core =>
        {
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt));
            try
            {
                var report = await client.GetOperationDiagnosticsJsonAsync();
                using var diagnostic = JsonDocument.Parse(report);
                Assert.Equal(JsonValueKind.Null, diagnostic.RootElement.GetProperty("probeFailure").ValueKind);
                Assert.True(diagnostic.RootElement.GetProperty("ownership").GetProperty("lastUserPromptMatches").GetBoolean());
                Assert.True(diagnostic.RootElement.GetProperty("ownership").GetProperty("conversationMatches").GetBoolean());
                Assert.DoesNotContain(Prompt, report);
                Assert.DoesNotContain("PRIVATE_ACCOUNT_TEXT", report);
                Assert.DoesNotContain("data:image", report);
                Assert.Equal("null", await core.ExecuteScriptAsync("window.openedOption||null"));
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Fact]
    public async Task CompletedGalleryWithoutAssistantTextNodePassesGenerationWaitAndDownloadsOwnedFile()
    {
        var markup = Markup(1, true, false).Replace("<div data-message-author-role='assistant'>Generated result</div>", "");
        await using var host = await DomHost.StartAsync(markup);
        await host.RunAsync(async core =>
        {
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt));
            try
            {
                var generation = await client.WaitForCurrentResponseImageAsync(0, TimeSpan.FromSeconds(5));
                Assert.True(generation.GenerationCompleted);
                Assert.True(generation.CurrentAssistantResponseOwned);
                var destination = Path.Combine(host.Root, "owned-gallery", "final.png");
                Assert.Equal(destination, await client.DownloadLatestGeneratedImageAsync("gallery-only-operation", destination, TimeSpan.FromSeconds(10)));
                Assert.True(File.Exists(destination));
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Theory]
    [InlineData(false, 1, false)]
    [InlineData(true, 1, false)]
    [InlineData(true, 2, false)]
    [InlineData(false, 2, true)]
    public async Task ImageOnlyDialogRestoresSavedConversationThenDownloadsWithoutResubmitting(bool changedRoute, int options, bool downloadOnly)
    {
        await using var host = await DomHost.StartAsync(Markup(options, true, false));
        await host.RunAsync(async core =>
        {
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt));
            await core.ExecuteScriptAsync("var gallery=document.querySelector('[data-testid=generated-image-gallery]').cloneNode(true);document.querySelector('#content').replaceChildren();var dialog=document.createElement('div');dialog.setAttribute('role','dialog');dialog.append(gallery);document.querySelector('#content').append(dialog);");
            if (changedRoute) await core.ExecuteScriptAsync("history.replaceState(null,'','/c/image-view')");
            var navigations = 0;
            core.NavigationStarting += (_, _) => navigations++;
            try
            {
                using (var diagnostic = JsonDocument.Parse(await client.GetOperationDiagnosticsJsonAsync()))
                {
                    var dom = diagnostic.RootElement.GetProperty("dom");
                    Assert.Equal(0, dom.GetProperty("userMessageCount").GetInt32());
                    Assert.Equal(0, dom.GetProperty("assistantMessageCount").GetInt32());
                    Assert.Equal(1, dom.GetProperty("generatedGalleryCount").GetInt32());
                    Assert.Equal(1, dom.GetProperty("dialogCount").GetInt32());
                }
                if (!downloadOnly)
                {
                    var generation = await client.WaitForCurrentResponseImageAsync(0, TimeSpan.FromSeconds(5));
                    Assert.True(generation.GenerationCompleted, generation.FailureReason);
                    Assert.True(generation.CurrentAssistantResponseOwned);
                }
                var destination = Path.Combine(host.Root, "dialog-recovery", "final.png");
                var downloaded = downloadOnly
                    ? await client.RecoverGeneratedImageAsync("/c/operation", 0, Prompt, "dialog-recovery", destination, TimeSpan.FromSeconds(10))
                    : await client.DownloadLatestGeneratedImageAsync("dialog-recovery", destination, TimeSpan.FromSeconds(10));
                Assert.Equal(destination, downloaded);
                Assert.True(File.Exists(destination));
                Assert.Equal(1, navigations);
                Assert.Equal("\"option-0\"", await core.ExecuteScriptAsync("window.openedOption"));
                Assert.Equal("1", await core.ExecuteScriptAsync("window.downloadClicks"));
                Assert.Equal("1", await core.ExecuteScriptAsync("document.querySelectorAll('[data-message-author-role=user]').length"));
                using var recoveredDiagnostic = JsonDocument.Parse(await client.GetOperationDiagnosticsJsonAsync());
                Assert.True(recoveredDiagnostic.RootElement.GetProperty("conversationViewRestoreAttempted").GetBoolean());
                Assert.True(recoveredDiagnostic.RootElement.GetProperty("ownership").GetProperty("conversationMatches").GetBoolean());
                Assert.True(recoveredDiagnostic.RootElement.GetProperty("ownership").GetProperty("lastUserPromptMatches").GetBoolean());
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Fact]
    public async Task RestoredConversationWithDifferentPromptCannotBeClaimedOrDownloaded()
    {
        await using var host = await DomHost.StartAsync(Markup(1, true, false).Replace(Prompt, "A different operation."));
        await host.RunAsync(async core =>
        {
            await core.ExecuteScriptAsync("document.querySelector('[data-message-author-role=user]').remove();document.querySelector('[data-message-author-role=assistant]').remove();document.querySelector('article').setAttribute('role','dialog');history.replaceState(null,'','/c/image-view');");
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt));
            try
            {
                var result = await client.WaitForCurrentResponseImageAsync(0, TimeSpan.FromSeconds(5));
                Assert.Equal("RecoveryRequired", result.FailureStage);
                Assert.False(result.CurrentAssistantResponseOwned);
                Assert.Equal("null", await core.ExecuteScriptAsync("window.openedOption||null"));
                Assert.Equal("0", await core.ExecuteScriptAsync("window.downloadClicks||0"));
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageOnlyViewDoesNotNavigateWithoutOwnershipOrWhenProviderWarns(bool warning)
    {
        var markup = "<div role='dialog'><div data-testid='generated-image-gallery'>" + Image("unowned", "red") + "</div></div>";
        if (warning) markup += "<div role='alert'>Rate limit reached</div>";
        await using var host = await DomHost.StartAsync(markup);
        await host.RunAsync(async core =>
        {
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new GptGeneratedImageDownloadSession(warning ? "/c/operation" : null, 0, Prompt));
            var navigations = 0;
            core.NavigationStarting += (_, _) => navigations++;
            try
            {
                if (warning)
                {
                    var result = await client.WaitForCurrentResponseImageAsync(0, TimeSpan.FromSeconds(5));
                    Assert.Equal("RateLimited", result.FailureStage);
                }
                else
                {
                    var result = await client.WaitForCurrentResponseImageAsync(0, TimeSpan.FromSeconds(5));
                    Assert.Equal("RecoveryRequired", result.FailureStage);
                    Assert.False(result.CurrentAssistantResponseOwned);
                }
                Assert.Equal(0, navigations);
                Assert.Equal("null", await core.ExecuteScriptAsync("window.openedOption||null"));
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Fact]
    public async Task PersistentlyImageOnlyConversationStopsAfterOneNavigation()
    {
        await using var host = await DomHost.StartAsync("<div role='dialog'><div data-testid='generated-image-gallery'><button onclick='openImage(this.querySelector(\"img\"))'>" + Image("unverifiable", "red") + "</button></div></div>");
        await host.RunAsync(async core =>
        {
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt));
            var navigations = 0;
            core.NavigationStarting += (_, _) => navigations++;
            try
            {
                var result = await client.WaitForCurrentResponseImageAsync(0, TimeSpan.FromSeconds(8));
                Assert.Equal("RecoveryRequired", result.FailureStage);
                Assert.Contains("still exposes only an image view", result.FailureReason);
                Assert.Equal(1, navigations);
                Assert.Equal("0", await core.ExecuteScriptAsync("window.downloadClicks||0"));
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Theory]
    [InlineData("/c/", "MissingIdentifier")]
    [InlineData("/c/private-id/", "TrailingSlash")]
    [InlineData("/c/private-id/view", "AdditionalPathSegments")]
    [InlineData("/c/private%2Fid", "UnsupportedIdentifierCharacters")]
    public async Task SafeReportExplainsPresentButInvalidSavedRouteWithoutNavigating(string savedPath, string reason)
    {
        await using var host = await DomHost.StartAsync(Markup(1, true, false));
        await host.RunAsync(async core =>
        {
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new GptGeneratedImageDownloadSession(savedPath, 0, Prompt));
            var navigations = 0;
            core.NavigationStarting += (_, _) => navigations++;
            try
            {
                var report = await client.GetOperationDiagnosticsJsonAsync();
                using var document = JsonDocument.Parse(report);
                Assert.True(document.RootElement.GetProperty("ownership").GetProperty("expectedConversationKnown").GetBoolean());
                var route = document.RootElement.GetProperty("savedConversationRoute");
                Assert.False(route.GetProperty("validForRecovery").GetBoolean());
                Assert.Equal(reason, route.GetProperty("validationReason").GetString());
                Assert.DoesNotContain("private-id", report);
                Assert.DoesNotContain("private_id", report);
                Assert.DoesNotContain(Prompt, report);
                Assert.Equal(0, navigations);
                Assert.Equal("null", await core.ExecuteScriptAsync("window.openedOption||null"));
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveLikeGalleryOpensViewerBeforeRecoveryButCannotDownloadBeforeOwnership(bool downloadAlreadyVisible)
    {
        await using var host = await DomHost.StartAsync(Markup(1, true, false));
        await host.RunAsync(async core =>
        {
            var events = new List<string>();
            core.WebMessageReceived += (_, args) => { if (args.TryGetWebMessageAsString() == "fixture-viewer-opened") events.Add("viewer"); };
            core.NavigationStarting += (_, _) => events.Add("recovery");
            core.DownloadStarting += (_, _) => events.Add("download");
            await core.ExecuteScriptAsync("var oldOpen=openImage;openImage=function(img){oldOpen(img);chrome.webview.postMessage('fixture-viewer-opened');};document.querySelector('[data-message-author-role=user]').remove();document.querySelector('[data-message-author-role=assistant]').remove();document.querySelector('article').setAttribute('role','dialog');");
            await core.ExecuteScriptAsync("var generated=document.querySelector('[data-testid=generated-image-gallery] img');generated.src=URL.createObjectURL(new Blob(['<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"1086\" height=\"1448\"><rect width=\"1086\" height=\"1448\" fill=\"red\"/></svg>'],{type:'image/svg+xml'}));generated.style.width='333px';generated.style.height='444px';var preview=document.createElement('img');preview.src=URL.createObjectURL(new Blob(['<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"864\" height=\"1152\"><rect width=\"864\" height=\"1152\" fill=\"green\"/></svg>'],{type:'image/svg+xml'}));preview.style.width='78.4px';preview.style.height='78.4px';document.querySelector('article').prepend(preview);");
            if (downloadAlreadyVisible)
                await core.ExecuteScriptAsync("var d=document.createElement('button');d.setAttribute('aria-label','Download');d.textContent='Download';d.onclick=function(){window.unownedDownloadClicks=(window.unownedDownloadClicks||0)+1;};document.querySelector('article').append(d);");
            var loadDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (await core.ExecuteScriptAsync("Array.from(document.images).every(img=>img.complete&&img.naturalWidth>0)") != "true" && DateTimeOffset.UtcNow < loadDeadline)
                await Task.Delay(50);
            Assert.Equal("true", await core.ExecuteScriptAsync("Array.from(document.images).every(img=>img.complete&&img.naturalWidth>0)"));
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new GptGeneratedImageDownloadSession("/c/operation", 0, Prompt));
            try
            {
                var result = await client.WaitForCurrentResponseImageAsync(0, TimeSpan.FromSeconds(8));
                Assert.True(result.GenerationCompleted, result.FailureReason);
                Assert.Equal("viewer", events.FirstOrDefault());
                Assert.Contains("recovery", events);
                Assert.DoesNotContain("download", events);
                using (var diagnostic = JsonDocument.Parse(await client.GetOperationDiagnosticsJsonAsync()))
                {
                    Assert.True(diagnostic.RootElement.GetProperty("viewerOpened").GetBoolean());
                    Assert.False(diagnostic.RootElement.GetProperty("downloadOwnershipVerified").GetBoolean());
                }
                var destination = Path.Combine(host.Root, "viewer-gate", "final.png");
                await client.DownloadLatestGeneratedImageAsync("viewer-gate", destination, TimeSpan.FromSeconds(10));
                Assert.True(File.Exists(destination));
                Assert.Single(events, item => item == "download");
                Assert.Equal("0", await core.ExecuteScriptAsync("window.unownedDownloadClicks||0"));
                Assert.Equal("1", await core.ExecuteScriptAsync("document.querySelectorAll('[data-message-author-role=user]').length"));
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Fact]
    public async Task PostBaselineViewerOpensWithInvalidSavedRouteButRemainsUnownedAndVisible()
    {
        await using var host = await DomHost.StartAsync("<p>Submitted operation baseline</p>");
        await host.RunAsync(async core =>
        {
            var session = new GptGeneratedImageDownloadSession("/c/", 0, Prompt);
            await session.Viewer.CaptureBaselineAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), CancellationToken.None);
            var generated = Markup(1, true, false)
                .Replace("<div data-message-author-role='user'>" + Prompt + Image("input", "green") + "</div>", "")
                .Replace("<div data-message-author-role='assistant'>Generated result</div>", "");
            await core.ExecuteScriptAsync("document.querySelector('#content').innerHTML=" + JsonSerializer.Serialize(generated) + ";document.querySelector('article').setAttribute('role','dialog');history.replaceState(null,'','/c/image-view');var stop=document.createElement('button');stop.setAttribute('data-testid','send-button');stop.onclick=function(){window.sendClicks=(window.sendClicks||0)+1;};document.body.append(stop);");
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, session);
            var downloads = 0;
            core.DownloadStarting += (_, _) => downloads++;
            try
            {
                var result = await client.WaitForCurrentResponseImageAsync(0, TimeSpan.FromSeconds(8));
                Assert.Equal("RecoveryRequired", result.FailureStage);
                Assert.True(result.GeneratedImageDetected);
                Assert.False(result.CurrentAssistantResponseOwned);
                Assert.True(session.Viewer.Opened);
                Assert.True(session.Viewer.OpenAttempted);
                Assert.False(session.ConversationViewRestoreAttempted);
                Assert.False(session.DownloadOwnershipVerified);
                Assert.Equal("\"option-0\"", await core.ExecuteScriptAsync("window.openedOption"));
                Assert.Equal("1", await core.ExecuteScriptAsync("document.querySelectorAll('#viewer').length"));
                var destination = Path.Combine(host.Root, "must-not-save", "unowned.png");
                await Assert.ThrowsAsync<InvalidOperationException>(() => client.DownloadLatestGeneratedImageAsync("unowned-operation", destination, TimeSpan.FromSeconds(2)));
                Assert.False(File.Exists(destination));
                Assert.Equal(0, downloads);
                Assert.Equal("0", await core.ExecuteScriptAsync("window.sendClicks||0"));
                using var diagnostic = JsonDocument.Parse(await client.GetOperationDiagnosticsJsonAsync());
                Assert.True(diagnostic.RootElement.GetProperty("viewerOpened").GetBoolean());
                Assert.True(diagnostic.RootElement.GetProperty("conversationRecoveryRequired").GetBoolean());
                Assert.False(diagnostic.RootElement.GetProperty("downloadOwnershipVerified").GetBoolean());
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Fact]
    public async Task GalleryAlreadyPresentAtSubmissionBaselineIsNotAViewerCandidate()
    {
        await using var host = await DomHost.StartAsync(Markup(1, true, false));
        await host.RunAsync(async core =>
        {
            await core.ExecuteScriptAsync(GptDomAdapter.HelperScript);
            var viewer = new GptGeneratedImageViewerGate();
            await viewer.CaptureBaselineAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), CancellationToken.None);
            for (var index = 0; index < 3; index++)
                await viewer.ObserveAndOpenAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), "/c/operation", 0, Prompt, CancellationToken.None);
            Assert.False(viewer.CandidateDetected);
            Assert.False(viewer.OpenAttempted);
            Assert.Equal("null", await core.ExecuteScriptAsync("window.openedOption||null"));
            Assert.Equal("0", await core.ExecuteScriptAsync("window.downloadClicks||0"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedConversationOrWarningCannotOpenOrDownloadCandidate(bool warning)
    {
        var markup = Markup(1, true, false);
        if (warning) markup += "<div role='alert'>Rate limit reached</div>";
        await using var host = await DomHost.StartAsync(markup);
        await host.RunAsync(async core =>
        {
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            typeof(GptWebClient).GetField("_generatedImageDownloadSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(client, new GptGeneratedImageDownloadSession("/c/unrelated", 0, Prompt));
            var downloads = 0;
            core.DownloadStarting += (_, _) => downloads++;
            try
            {
                var result = await client.WaitForCurrentResponseImageAsync(0, TimeSpan.FromSeconds(2));
                Assert.Equal(warning ? "RateLimited" : "RecoveryRequired", result.FailureStage);
                Assert.False(result.CurrentAssistantResponseOwned);
                Assert.Equal(0, downloads);
                Assert.Equal("null", await core.ExecuteScriptAsync("window.openedOption||null"));
                Assert.Equal("0", await core.ExecuteScriptAsync("window.sendClicks||0"));
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Fact]
    public async Task BrowserCanonicalPathsMatchApplicationRulesAndRejectUnsafeEncodedEscapes()
    {
        var paths = new[] { "/c/operation", "/c/%6Fperation", "/c/operation%2D1", "/c/operation%2d1", "/c/private%5Fid", "/c/%7Eprivate.name", "/c/local%3Aprivate-id", "/c/other", "/c/", "/c/id%2Fother", "/c/id%5Cother", "/c/%2E%2E", "/c/%2E", "/c/..", "/c/id%3Ftoken", "/c/id%23fragment", "/c/id%00", "/c/id%20", "/c/id%252Dother", "/c/%", "/c/%GG", "/c/%C3%A9", "/c/%5BconversationId%5D", "//other-host/c/id" };
        await using var host = await DomHost.StartAsync("<p>Canonical path contract</p>");
        await host.RunAsync(async core =>
        {
            await core.ExecuteScriptAsync(GptDomAdapter.HelperScript);
            var raw = await core.ExecuteScriptAsync("JSON.stringify(" + JsonSerializer.Serialize(paths) + ".map(window.__openimg_gpt.canonicalConversationPath))");
            using var encoded = JsonDocument.Parse(raw);
            var actual = JsonSerializer.Deserialize<string?[]>(encoded.RootElement.GetString()!)!;
            for (var index = 0; index < paths.Length; index++)
                Assert.Equal(GenerationRecoveryCheckpoint.NormalizeConversationPath(paths[index]), actual[index]);
        });
    }

    [Theory]
    [InlineData("/c/%6Fperation", "/c/operation", 0)]
    [InlineData("/c/operation", "/c/%6Fperation", 0)]
    [InlineData("/c/%6Fperation", "/c/different", 1)]
    [InlineData("/c/private%5Fid", "/c/private_id", 0)]
    [InlineData("/c/local%3Aprivate-id", "/c/local:private-id", 0)]
    public async Task SavedEncodedOperationRecoversOneNativeDownloadWithoutSending(string savedPath, string currentPath, int expectedNavigations)
    {
        await using var host = await DomHost.StartAsync(Markup(1, true, false));
        await host.RunAsync(async core =>
        {
            await core.ExecuteScriptAsync("history.replaceState(null,''," + JsonSerializer.Serialize(currentPath) + ")");
            var navigations = 0;
            var downloads = 0;
            core.NavigationStarting += (_, _) => navigations++;
            core.DownloadStarting += (_, _) => downloads++;
            var client = new GptWebClient(NullLogger<GptWebClient>.Instance);
            client.AttachWebView(host.View);
            var destination = Path.Combine(host.Root, "encoded-recovery", "final.png");
            try
            {
                Assert.Equal(destination, await client.RecoverGeneratedImageAsync(savedPath, 0, Prompt, "encoded-recovery", destination, TimeSpan.FromSeconds(10)));
                Assert.True(File.Exists(destination));
                Assert.True(new FileInfo(destination).Length > 8);
                Assert.Equal(expectedNavigations, navigations);
                Assert.Equal(1, downloads);
                Assert.Equal("0", await core.ExecuteScriptAsync("window.sendClicks||0"));
                using var report = JsonDocument.Parse(await client.GetOperationDiagnosticsJsonAsync());
                Assert.True(report.RootElement.GetProperty("ownership").GetProperty("conversationMatches").GetBoolean());
                Assert.True(report.RootElement.GetProperty("downloadOwnershipVerified").GetBoolean());
            }
            finally { client.DetachAndCancel(); }
        });
    }

    [Theory]
    [InlineData("/c/%6Fther-operation")]
    [InlineData("/c/operation%2Fother")]
    [InlineData("/c/%4Fperation")]
    public async Task EncodedRouteDoesNotAuthorizeAnotherConversationOrEncodedSeparator(string currentPath)
    {
        await using var host = await DomHost.StartAsync(Markup(1, true, false));
        await host.RunAsync(async core =>
        {
            await core.ExecuteScriptAsync("history.replaceState(null,''," + JsonSerializer.Serialize(currentPath) + ")");
            var session = new GptGeneratedImageDownloadSession("/c/%6Fperation", 0, Prompt);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.PrepareAsync((script, ct) => core.ExecuteScriptAsync(script).WaitAsync(ct), TimeSpan.FromSeconds(2), CancellationToken.None));
            Assert.Equal("null", await core.ExecuteScriptAsync("window.openedOption||null"));
            Assert.Equal("0", await core.ExecuteScriptAsync("window.downloadClicks||0"));
        });
    }

    private static string Image(string id, string color) =>
        $"<img data-option='{id}' src='data:image/svg+xml;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"200\" height=\"200\"><rect width=\"200\" height=\"200\" fill=\"{color}\"/></svg>"))}'>";

    private static string Markup(int count, bool separateGalleries, bool previousResponse)
    {
        var old = previousResponse ? $"<article><div data-message-author-role='assistant'><div data-testid='generated-image-gallery'>{Image("previous", "black")}</div></div></article>" : "";
        var options = Enumerable.Range(0, count).Select(index => $"<button aria-label='Generated image' onclick='openImage(this.querySelector(\"img\"))'>{Image($"option-{index}", index == 0 ? "red" : "blue")}</button>");
        var galleries = separateGalleries
            ? string.Concat(options.Select(option => $"<div data-testid='generated-image-gallery'>{option}</div>"))
            : $"<div data-testid='generated-image-gallery'>{string.Concat(options)}</div>";
        return $"{old}<div data-message-author-role='user'>{Prompt}{Image("input", "green")}</div><article><div data-message-author-role='assistant'>Generated result</div>{galleries}</article>";
    }

    private sealed class DomHost : IAsyncDisposable
    {
        private readonly string _root = TestArtifactWorkspace.Create("gpt-offline-dom");
        private readonly TaskCompletionSource<Dispatcher> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Thread _thread;
        private Window? _window;
        private WebView2? _view;
        public WebView2 View => _view!;
        public string Root => _root;

        private DomHost()
        {
            _thread = new Thread(() => { _ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); }) { IsBackground = true };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        public static async Task<DomHost> StartAsync(string markup)
        {
            var host = new DomHost();
            await host._ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                Directory.CreateDirectory(Path.Combine(host._root, "c"));
                var page = """
                <!doctype html><html><head><style>body{margin:0}img{width:180px;height:180px}#viewer{position:fixed;inset:0;background:white;z-index:1000}#viewer button{position:absolute;top:12px;right:12px;width:90px;height:35px}</style></head><body><main id="content">
                """ + markup + """
                </main><script>function openImage(img){window.openedOption=img.dataset.option;var dialog=document.createElement('div');dialog.id='viewer';dialog.setAttribute('role','dialog');var image=img.cloneNode();dialog.append(image);var b=document.createElement('button');b.setAttribute('aria-label','Download');b.innerText='Download';b.onclick=function(){window.downloadClicks=(window.downloadClicks||0)+1;var bytes=Uint8Array.from(atob('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aNp0AAAAASUVORK5CYII='),c=>c.charCodeAt(0));var link=document.createElement('a');link.download='fixture.png';link.href=URL.createObjectURL(new Blob([bytes],{type:'image/png'}));link.click();};dialog.append(b);document.body.append(dialog);}</script></body></html>
                """;
                await host.RunOnUiAsync(async () =>
                {
                    host._view = new WebView2();
                    host._window = new Window { Content = host._view, Width = 900, Height = 700, ShowInTaskbar = false, ShowActivated = false, Left = -20000, Top = -20000 };
                    host._window.Show();
                    var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(host._root, "profile"));
                    await host._view.EnsureCoreWebView2Async(environment);
                    var core = host._view.CoreWebView2;
                    core.AddWebResourceRequestedFilter("https://openimg.test/*", CoreWebView2WebResourceContext.All);
                    core.AddWebResourceRequestedFilter("https://chatgpt.com/*", CoreWebView2WebResourceContext.All);
                    core.WebResourceRequested += (_, args) => args.Response = environment.CreateWebResourceResponse(
                        new MemoryStream(Encoding.UTF8.GetBytes(page)), 200, "OK", "Content-Type: text/html");
                    var loaded = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    core.NavigationCompleted += (_, args) => loaded.TrySetResult(args.IsSuccess ? null : args.WebErrorStatus.ToString());
                    core.Navigate("https://openimg.test/c/operation");
                    Assert.Null(await loaded.Task.WaitAsync(TimeSpan.FromSeconds(15)));
                    var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                    while (DateTimeOffset.UtcNow < deadline)
                    {
                        if (await core.ExecuteScriptAsync("Array.from(document.images).every(i=>i.complete)") == "true") return;
                        await Task.Delay(50);
                    }
                    throw new TimeoutException("Offline fixture images did not load.");
                });
                return host;
            }
            catch { await host.DisposeAsync(); throw; }
        }

        public Task RunAsync(Func<CoreWebView2, Task> action) => RunOnUiAsync(() => action(_view!.CoreWebView2));
        private async Task RunOnUiAsync(Func<Task> action) => await (await _ready.Task).InvokeAsync(action).Task.Unwrap();

        public async ValueTask DisposeAsync()
        {
            await RunOnUiAsync(() => { _view?.Dispose(); _window?.Close(); return Task.CompletedTask; });
            (await _ready.Task).BeginInvokeShutdown(DispatcherPriority.Send);
            _thread.Join(TimeSpan.FromSeconds(5));
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
