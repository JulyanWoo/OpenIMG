using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenIMG.Core.Entities;
using OpenIMG.Core.Enums;
using OpenIMG.Infrastructure.Persistence;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Integration)]
public sealed class UpdateDataPreservationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShippedUpdaterPreservesLibraryAndFilesAndRejectsAlteredPayload(bool tamper)
    {
        var root = TestArtifactWorkspace.Create(nameof(UpdateDataPreservationTests));
        var package = Path.Combine(root, "package");
        var payload = Path.Combine(package, "app");
        var install = Path.Combine(root, "installation");
        var runtime = Path.Combine(root, "user data");
        var library = Path.Combine(root, "custom library");
        foreach (var directory in new[] { package, payload, install, runtime, library }) Directory.CreateDirectory(directory);
        var script = Path.Combine(package, "update.ps1");
        File.Copy(Path.Combine(TestArtifactWorkspace.FindRepoRoot(), "scripts", "Apply-OpenImgUpdate.ps1"), script);
        var names = new[] { "OpenIMG.App.exe", "OpenIMG.App.dll", "OpenIMG.Application.dll", "OpenIMG.Infrastructure.dll", "OpenIMG.Core.dll", "build-manifest.json" };
        foreach (var name in names)
        {
            await File.WriteAllTextAsync(Path.Combine(payload, name), "new " + name);
            await File.WriteAllTextAsync(Path.Combine(install, name), "old " + name);
        }
        var files = names.Select(name => new { path = name, sha256 = Hash(Path.Combine(payload, name)) }).ToArray();
        await File.WriteAllTextAsync(Path.Combine(package, "update-manifest.json"), JsonSerializer.Serialize(new { version = "fixture", files }));
        if (tamper) await File.AppendAllTextAsync(Path.Combine(payload, "OpenIMG.App.dll"), "corrupted");

        var database = Path.Combine(library, "existing.sqlite");
        var options = new DbContextOptionsBuilder<OpenImgDbContext>().UseSqlite($"Data Source={database};Pooling=False").Options;
        var statuses = new[] { ImageProcessingStatus.Pending, ImageProcessingStatus.Failed, ImageProcessingStatus.Accepted, ImageProcessingStatus.NeedsReview };
        await using (var db = new OpenImgDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            var project = new Project { Name = "Existing library" };
            db.Projects.Add(project);
            foreach (var status in statuses)
                db.ImageAssets.Add(new ImageAsset { ProjectId = project.Id, OriginalFileName = status + ".jpg", Sha256Hash = status.ToString(), Status = status });
            await db.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();
        var settingsPath = Path.Combine(runtime, "settings.json");
        await File.WriteAllTextAsync(settingsPath, JsonSerializer.Serialize(new { databasePath = database, retainedSetting = "unchanged" }));
        var result = Path.Combine(install, "my-saved-result.png");
        await File.WriteAllTextAsync(result, "preserved user result");
        Directory.CreateDirectory(Path.Combine(install, "models"));
        var model = Path.Combine(install, "models", "existing.onnx");
        await File.WriteAllTextAsync(model, "retained installed model");
        var protectedHashes = new[] { database, settingsPath, result, model }.ToDictionary(path => path, Hash);

        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-InstallDirectory", install, "-RuntimeDirectory", runtime }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);
        var output = await stdout + await stderr;
        Assert.True(tamper ? process.ExitCode != 0 : process.ExitCode == 0, output);
        if (tamper) Assert.Contains("incompleto o alterado", output);
        foreach (var pair in protectedHashes) Assert.Equal(pair.Value, Hash(pair.Key));
        foreach (var name in names) Assert.Equal((tamper ? "old " : "new ") + name, await File.ReadAllTextAsync(Path.Combine(install, name)));
        await using (var db = new OpenImgDbContext(options))
            Assert.Equal(statuses.Order(), (await db.ImageAssets.Select(asset => asset.Status).ToArrayAsync()).Order());
        if (!tamper)
        {
            var backup = Directory.GetDirectories(Path.Combine(runtime, "Backups")).Single();
            Assert.Equal(protectedHashes[database], Hash(Path.Combine(backup, "database", "existing.sqlite")));
            Assert.Equal(protectedHashes[settingsPath], Hash(Path.Combine(backup, "settings.json")));
        }
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
