using Microsoft.EntityFrameworkCore;

namespace OpenIMG.Infrastructure.Persistence;

public static class DatabaseInitializer
{
    public static async Task InitializeAndMigrateAsync(OpenImgDbContext dbContext, CancellationToken cancellationToken = default)
    {
        await dbContext.Database.EnsureCreatedAsync(cancellationToken);

        // Safe idempotent column additions for schema evolution
        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE RestorationAttempts ADD COLUMN CalibrationRemoteValidationJson TEXT;",
                cancellationToken);
        }
        catch
        {
            // Column already exists or table does not exist
        }

        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE RestorationAttempts ADD COLUMN AnalysisSource INTEGER;",
                cancellationToken);
        }
        catch
        {
            // Column already exists or table does not exist
        }

        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE ProcessingJobs ADD COLUMN LocalFurnitureContractJson TEXT;",
                cancellationToken);
        }
        catch
        {
            // Column already exists or table does not exist
        }

        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE ProcessingJobs ADD COLUMN AnalysisComparisonJson TEXT;",
                cancellationToken);
        }
        catch
        {
            // Column already exists or table does not exist
        }

        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE RestorationAttempts ADD COLUMN GeminiStructuredAnalysisUsed INTEGER DEFAULT 0;",
                cancellationToken);
        }
        catch { }

        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE RestorationAttempts ADD COLUMN GeminiRestorationUsed INTEGER DEFAULT 0;",
                cancellationToken);
        }
        catch { }

        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE RestorationAttempts ADD COLUMN GeminiComparativeValidationUsed INTEGER DEFAULT 0;",
                cancellationToken);
        }
        catch { }

        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE RestorationAttempts ADD COLUMN GeminiOperationsTotal INTEGER DEFAULT 0;",
                cancellationToken);
        }
        catch { }

        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE RestorationAttempts ADD COLUMN RemoteValidationSkipped INTEGER DEFAULT 0;",
                cancellationToken);
        }
        catch { }

        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE RestorationAttempts ADD COLUMN RemoteValidationSkipReason TEXT;",
                cancellationToken);
        }
        catch { }

        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE RestorationAttempts ADD COLUMN RemoteValidationRequirement TEXT;",
                cancellationToken);
        }
        catch { }

        try
        {
            await dbContext.Database.ExecuteSqlRawAsync(
                "ALTER TABLE RestorationAttempts ADD COLUMN RemoteValidationReasonsJson TEXT;",
                cancellationToken);
        }
        catch { }
    }
}
