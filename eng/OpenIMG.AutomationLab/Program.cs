using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace OpenIMG.AutomationLab;

internal static class Program
{
    internal const string Prompt = "Restore the fixture photograph without redesign.";
    internal const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aNp0AAAAASUVORK5CYII=";
    internal static readonly string[] Scenarios = ["normal", "gallery", "viewer-unmount", "viewer-route", "two-options", "wrong-conversation", "wrong-prompt", "warning", "rate-limit", "home-redirect", "network"];

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length < 2) { Console.Error.WriteLine("historical <app.dll> <dependency-directory> <result.json> [scenario]"); return 2; }
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var exit = 1;
        app.Startup += async (_, _) =>
        {
            try
            {
                exit = args[0] == "historical" ? await RunHistoricalAsync(args) : 2;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message); }
            finally { app.Shutdown(); }
        };
        app.Run();
        return exit;
    }

    private static async Task<int> RunHistoricalAsync(string[] args)
    {
        var assemblyPath = Path.GetFullPath(args[1]);
        var directory = Path.GetDirectoryName(assemblyPath)!;
        var fallback = Path.GetFullPath(args[2]);
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            var path = new[] { directory, fallback }.Select(root => Path.Combine(root, name.Name + ".dll")).FirstOrDefault(File.Exists);
            return path is null ? null : AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
        };
        var assembly = Assembly.LoadFrom(assemblyPath);
        var clientType = assembly.GetType("OpenIMG.App.Browser.GptWebClient", throwOnError: true)!;
        var logger = typeof(NullLogger<>).MakeGenericType(clientType).GetField("Instance")!.GetValue(null);
        var results = new List<object>();
        var scenarios = args.Length > 4 ? new[] { args[4] } : Scenarios;
        foreach (var scenario in scenarios)
        {
            await using var host = await FixtureHost.StartAsync(scenario);
            var client = Activator.CreateInstance(clientType, logger)!;
            clientType.GetMethod("AttachWebView")!.Invoke(client, [host.View]);
            var stage = "PromptVerification";
            var downloaded = false;
            string? error = null;
            try
            {
                var verified = await InvokeAsync(client, "InsertAndVerifyPromptAsync", Prompt, CancellationToken.None);
                if (!Flag(verified, "PromptContentVerified")) throw new InvalidOperationException("Fixture prompt verification failed.");
                stage = "Submission";
                var submitted = await InvokeAsync(client, "SubmitPromptOnceAsync", Prompt, 0, 0, TimeSpan.FromSeconds(3), CancellationToken.None);
                if (!Flag(submitted, "SubmissionAcknowledged")) throw new InvalidOperationException("Fixture submission not acknowledged.");
                stage = "Generation";
                var image = await InvokeAsync(client, "WaitForCurrentResponseImageAsync", 0, TimeSpan.FromSeconds(4), CancellationToken.None);
                if (!Flag(image, "GenerationCompleted"))
                    throw new InvalidOperationException("Generation:" + Read(image, "FailureStage"));
                stage = "Download";
                var destination = Path.Combine(host.Root, "operation", "result.png");
                await InvokeAsync(client, "DownloadLatestGeneratedImageAsync", "fixture-operation", destination, TimeSpan.FromSeconds(4), CancellationToken.None);
                downloaded = File.Exists(destination) && Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(destination))) ==
                    Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(Png)));
            }
            catch (Exception ex) { error = ex.GetBaseException().Message; }
            finally { clientType.GetMethod("DetachAndCancel")!.Invoke(client, null); }
            var counts = await host.View.CoreWebView2.ExecuteScriptAsync("JSON.stringify({sends:Number(sessionStorage.sends||0),opens:Number(sessionStorage.opens||0),clicks:Number(sessionStorage.downloadClicks||0)})");
            results.Add(new { scenario, stage, downloaded, nativeDownloads = host.Downloads, error, counts = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Deserialize<string>(counts)!) });
            Console.WriteLine(JsonSerializer.Serialize(results[^1]));
        }
        var output = Path.GetFullPath(args[3]);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { assemblySha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(assemblyPath))), version = System.Diagnostics.FileVersionInfo.GetVersionInfo(assemblyPath).ProductVersion, results }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    internal static async Task<object?> InvokeAsync(object target, string name, params object?[] args)
    {
        var task = (Task)target.GetType().GetMethod(name)!.Invoke(target, args)!;
        await task.WaitAsync(TimeSpan.FromSeconds(20));
        return task.GetType().GetProperty("Result")?.GetValue(task);
    }
    private static bool Flag(object? result, string name) => Read(result, name) is true;
    private static object? Read(object? result, string name) => result?.GetType().GetProperty(name)?.GetValue(result);
}

internal sealed class FixtureHost : IAsyncDisposable
{
    public string Root { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenIMG-AutomationLab", Guid.NewGuid().ToString("N"));
    public WebView2 View { get; } = new();
    public int Downloads { get; private set; }
    private Window? _window;
    public static string Page(string scenario) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "chat.html")).Replace("__SCENARIO__", JsonSerializer.Serialize(scenario), StringComparison.Ordinal);

    public static async Task<FixtureHost> StartAsync(string scenario)
    {
        var host = new FixtureHost();
        Directory.CreateDirectory(host.Root);
        host._window = new Window { Title = "OpenIMG — OFFLINE automation fixture", Content = host.View, Width = 950, Height = 750, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        host._window.Show();
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(host.Root, "profile"));
        await host.View.EnsureCoreWebView2Async(environment);
        var core = host.View.CoreWebView2;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, args) =>
        {
            var svg = new Uri(args.Request.Uri).AbsolutePath.EndsWith(".svg", StringComparison.Ordinal);
            var content = svg ? "<svg xmlns='http://www.w3.org/2000/svg' width='400' height='300'><rect width='400' height='300' fill='#176c9d'/></svg>" : Page(scenario);
            args.Response = environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(content)), 200, "OK", "Content-Type: " + (svg ? "image/svg+xml" : "text/html"));
        };
        core.DownloadStarting += (_, _) => host.Downloads++;
        var ready = new TaskCompletionSource<bool>();
        core.NavigationCompleted += (_, e) => ready.TrySetResult(e.IsSuccess);
        core.Navigate("https://chatgpt.com/");
        if (!await ready.Task.WaitAsync(TimeSpan.FromSeconds(10))) throw new IOException("Offline fixture navigation failed.");
        return host;
    }

    public ValueTask DisposeAsync() { View.Dispose(); _window?.Close(); return ValueTask.CompletedTask; }
}
