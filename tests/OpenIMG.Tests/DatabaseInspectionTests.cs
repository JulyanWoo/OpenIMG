using System.IO;
using Microsoft.EntityFrameworkCore;
using OpenIMG.Application.Configuration;
using OpenIMG.Infrastructure.Configuration;
using OpenIMG.Infrastructure.Persistence;
using Xunit;
using Xunit.Abstractions;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.DatabaseInspection)]
public class DatabaseInspectionTests
{
    private readonly ITestOutputHelper _output;

    public DatabaseInspectionTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task InspectLiveDatabaseAsync()
    {
        if (!LiveDatabaseAccessIsEnabled())
        {
            _output.WriteLine("Skipped live database inspection. Set OPENIMG_ALLOW_LIVE_DB_ACCESS=1 to enable it.");
            return;
        }

        var dbPath = Path.Combine(SettingsService.DefaultBaseDirectory, "openimg.db");
        if (!File.Exists(dbPath))
        {
            _output.WriteLine("Database file does not exist yet at: " + dbPath);
            return;
        }

        var optionsBuilder = new DbContextOptionsBuilder<OpenImgDbContext>();
        optionsBuilder.UseSqlite($"Data Source={dbPath}");

        await using var context = new OpenImgDbContext(optionsBuilder.Options);
        await DatabaseInitializer.InitializeAndMigrateAsync(context);

        var projects = await context.Projects.Include(p => p.ImageAssets).ToListAsync();
        _output.WriteLine($"Found {projects.Count} projects in live database.");

        foreach (var p in projects)
        {
            _output.WriteLine($"Project: {p.Name} (ID: {p.Id}), Assets: {p.ImageAssets.Count}");
            foreach (var a in p.ImageAssets)
            {
                _output.WriteLine($"  DB Asset: {a.OriginalFileName} | Path: {a.OriginalFilePath} | Status: {a.Status}");
            }
        }
        var manifestPath = Path.Combine(FindRepositoryRoot(), "calibration", "phase3", "calibration_manifest.json");
        var manifestItems = await OpenIMG.Application.Calibration.Phase3CalibrationService.LoadManifestAsync(manifestPath);

        _output.WriteLine("=== CALIBRATION ITEMS STATUS ===");
        var allAssets = projects.SelectMany(p => p.ImageAssets).ToList();
        foreach (var item in manifestItems)
        {
            var asset = allAssets.FirstOrDefault(a =>
                string.Equals(a.Sha256Hash, item.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.OriginalFileName, item.SourceFileName, StringComparison.OrdinalIgnoreCase));
            if (asset == null)
            {
                _output.WriteLine($"[{item.CalibrationId}] {item.SourceFileName}: NOT FOUND IN DB");
                continue;
            }

            var preservedDir = Path.Combine(FindRepositoryRoot(), "calibration", "phase3", item.CalibrationId);
            var isPreserved = Directory.Exists(preservedDir) &&
                              Directory.EnumerateFiles(preservedDir, $"{item.CalibrationId}__generated_v1.*").Any();

            _output.WriteLine($"[{item.CalibrationId}] {asset.OriginalFileName} | Status: {asset.Status} | Preserved: {isPreserved}");
            var jobs = await context.ProcessingJobs.Where(j => j.ImageAssetId == asset.Id).ToListAsync();
            foreach (var j in jobs)
            {
                _output.WriteLine($"   Job {j.Id}: Status={j.Status}, Attempts={j.AttemptCount}, FailureReason={j.FailureReason}, Error={j.ErrorMessage}");
                var attempts = await context.RestorationAttempts.Where(att => att.ProcessingJobId == j.Id).ToListAsync();
                foreach (var att in attempts)
                {
                    _output.WriteLine($"     Attempt {att.AttemptNumber}: Decision={att.FinalDecision}, GenHash={att.GeneratedSha256?[..Math.Min(8, att.GeneratedSha256.Length)]}, FailReason={att.FailureReason}, Details={att.FailureDetails?[..Math.Min(100, att.FailureDetails.Length)]}, Raw={att.RawResponse?[..Math.Min(100, att.RawResponse.Length)]}");
                }
            }
        }

        Assert.NotNull(projects);
    }

    [Fact]
    public async Task ResetSingleTestImageToPendingAsync()
    {
        if (!LiveDatabaseMutationIsEnabled())
        {
            _output.WriteLine("Skipped live database reset. Set OPENIMG_ALLOW_LIVE_DB_MUTATION=1 to run this manual utility.");
            return;
        }

        var dbPath = Path.Combine(SettingsService.DefaultBaseDirectory, "openimg.db");
        if (!File.Exists(dbPath)) return;

        var optionsBuilder = new DbContextOptionsBuilder<OpenImgDbContext>();
        optionsBuilder.UseSqlite($"Data Source={dbPath}");

        await using var context = new OpenImgDbContext(optionsBuilder.Options);
        await DatabaseInitializer.InitializeAndMigrateAsync(context);

        var assets = await context.ImageAssets.ToListAsync();
        foreach (var a in assets)
        {
            if (a.OriginalFileName == "20170521_151003.jpg")
            {
                a.Status = Core.Enums.ImageProcessingStatus.Pending;
                var jobs = await context.ProcessingJobs.Where(j => j.ImageAssetId == a.Id).ToListAsync();
                var jobIds = jobs.Select(j => j.Id).ToList();
                var oldAttempts = await context.RestorationAttempts.Where(att => jobIds.Contains(att.ProcessingJobId)).ToListAsync();
                context.RestorationAttempts.RemoveRange(oldAttempts);
                foreach (var j in jobs)
                {
                    j.AttemptCount = 0;
                    j.Status = Core.Enums.ImageProcessingStatus.Pending;
                }
                _output.WriteLine($"Reset target asset {a.OriginalFileName} to Pending with AttemptCount 0 and cleared old attempts.");
            }
            else
            {
                if (a.Status == Core.Enums.ImageProcessingStatus.Pending)
                {
                    a.Status = Core.Enums.ImageProcessingStatus.NeedsReview;
                }
            }
        }
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task PreparePhase3CalibrationQueueInDatabaseAsync()
    {
        if (!LiveDatabaseMutationIsEnabled())
        {
            _output.WriteLine("Skipped Phase 3 queue preparation. Set OPENIMG_ALLOW_LIVE_DB_MUTATION=1 to run this manual utility.");
            return;
        }

        var dbPath = Path.Combine(SettingsService.DefaultBaseDirectory, "openimg.db");
        if (!File.Exists(dbPath)) return;

        string current = Directory.GetCurrentDirectory();
        while (!string.IsNullOrEmpty(current) && !File.Exists(Path.Combine(current, "OpenIMG.slnx")))
        {
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }

        var manifestPath = Path.Combine(current, "calibration", "phase3", "calibration_manifest.json");
        var manifestItems = await OpenIMG.Application.Calibration.Phase3CalibrationService.LoadManifestAsync(manifestPath);

        var optionsBuilder = new DbContextOptionsBuilder<OpenImgDbContext>();
        optionsBuilder.UseSqlite($"Data Source={dbPath}");

        await using var context = new OpenImgDbContext(optionsBuilder.Options);
        await DatabaseInitializer.InitializeAndMigrateAsync(context);

        var assets = await context.ImageAssets.ToListAsync();
        int pendingCount = 0;

        foreach (var a in assets)
        {
            var matched = manifestItems.FirstOrDefault(m =>
                string.Equals(m.SourceSha256, a.Sha256Hash, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.SourceFileName, a.OriginalFileName, StringComparison.OrdinalIgnoreCase));

            if (matched == null)
            {
                // Non-calibration asset: ignore in queue
                a.Status = Core.Enums.ImageProcessingStatus.NeedsReview;
            }
            else if (matched.CalibrationId == "CAL01")
            {
                // CAL01 already preserved
                a.Status = Core.Enums.ImageProcessingStatus.NeedsReview;
                _output.WriteLine($"CAL01 ({a.OriginalFileName}) preserved -> NeedsReview.");
            }
            else
            {
                // CAL02 .. CAL10: Set to Pending with AttemptCount = 0
                a.Status = Core.Enums.ImageProcessingStatus.Pending;
                var jobs = await context.ProcessingJobs.Where(j => j.ImageAssetId == a.Id).ToListAsync();
                var jobIds = jobs.Select(j => j.Id).ToList();
                var oldAttempts = await context.RestorationAttempts.Where(att => jobIds.Contains(att.ProcessingJobId)).ToListAsync();
                context.RestorationAttempts.RemoveRange(oldAttempts);
                foreach (var j in jobs)
                {
                    j.AttemptCount = 0;
                    j.Status = Core.Enums.ImageProcessingStatus.Pending;
                    j.FurnitureAnalysisJson = null; // Fresh Barrier 1 analysis
                }
                pendingCount++;
                _output.WriteLine($"Queued [{matched.CalibrationId}] ({matched.Category}): {a.OriginalFileName} -> Pending.");
            }
        }

        await context.SaveChangesAsync();
        _output.WriteLine($"Phase 3 Queue Prepared: {pendingCount} calibration items pending in queue.");
        Assert.Equal(9, pendingCount);
    }

    [Fact]
    public async Task ResumeOnlyIncompletePhase3CalibrationItemsAsync()
    {
        if (!LiveDatabaseMutationIsEnabled())
        {
            _output.WriteLine("Skipped Phase 3 resume. Set OPENIMG_ALLOW_LIVE_DB_MUTATION=1 to run this manual utility.");
            return;
        }

        var dbPath = Path.Combine(SettingsService.DefaultBaseDirectory, "openimg.db");
        if (!File.Exists(dbPath)) return;

        var repositoryRoot = FindRepositoryRoot();
        var manifestPath = Path.Combine(repositoryRoot, "calibration", "phase3", "calibration_manifest.json");
        var manifestItems = await OpenIMG.Application.Calibration.Phase3CalibrationService.LoadManifestAsync(manifestPath);

        var optionsBuilder = new DbContextOptionsBuilder<OpenImgDbContext>();
        optionsBuilder.UseSqlite($"Data Source={dbPath}");

        await using var context = new OpenImgDbContext(optionsBuilder.Options);
        await DatabaseInitializer.InitializeAndMigrateAsync(context);
        var assets = await context.ImageAssets.Include(a => a.ProcessingJobs).ToListAsync();
        var resumed = 0;

        foreach (var item in manifestItems)
        {
            var preservedDirectory = Path.Combine(repositoryRoot, "calibration", "phase3", item.CalibrationId);
            var alreadyPreserved = Directory.Exists(preservedDirectory) &&
                                   Directory.EnumerateFiles(
                                       preservedDirectory,
                                       $"{item.CalibrationId}__generated_v1.*",
                                       SearchOption.TopDirectoryOnly).Any();
            if (alreadyPreserved)
                continue;

            var asset = assets.FirstOrDefault(a =>
                string.Equals(a.Sha256Hash, item.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.OriginalFileName, item.SourceFileName, StringComparison.OrdinalIgnoreCase));
            if (asset == null)
                continue;

            asset.Status = Core.Enums.ImageProcessingStatus.Pending;
            foreach (var job in asset.ProcessingJobs)
            {
                job.Status = Core.Enums.ImageProcessingStatus.Pending;
                job.AttemptCount = 0;
                job.FurnitureAnalysisJson = null;
                var oldAttempts = await context.RestorationAttempts
                    .Where(att => att.ProcessingJobId == job.Id)
                    .ToListAsync();
                context.RestorationAttempts.RemoveRange(oldAttempts);
            }

            resumed++;
            _output.WriteLine($"Resumed [{item.CalibrationId}] {asset.OriginalFileName} to Pending (cleared old attempts).");
        }

        await context.SaveChangesAsync();
        _output.WriteLine($"Phase 3 incomplete items ready to resume: {resumed}.");
    }

    private static string FindRepositoryRoot()
    {
        string current = Directory.GetCurrentDirectory();
        while (!string.IsNullOrEmpty(current) && !File.Exists(Path.Combine(current, "OpenIMG.slnx")))
        {
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }

        return current;
    }

    private static bool LiveDatabaseMutationIsEnabled() =>
        string.Equals(
            Environment.GetEnvironmentVariable("OPENIMG_ALLOW_LIVE_DB_MUTATION"),
            "1",
            StringComparison.Ordinal);

    private static bool LiveDatabaseAccessIsEnabled() =>
        LiveDatabaseMutationIsEnabled() ||
        string.Equals(
            Environment.GetEnvironmentVariable("OPENIMG_ALLOW_LIVE_DB_ACCESS"),
            "1",
            StringComparison.Ordinal);
}
