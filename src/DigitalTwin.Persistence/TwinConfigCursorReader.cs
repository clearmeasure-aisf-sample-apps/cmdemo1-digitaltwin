using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace DigitalTwin.Persistence;

/// <summary>
/// Reads the stored last good twin config (ADR-061) before the service container is built, so systems a merged config added start
/// with this process. Any failure (no database yet, no table, a timeout) returns null and the twin starts with its deployed systems.
/// </summary>
public static class TwinConfigCursorReader
{
    private const string CursorKey = "twin-config";

    public static async Task<string?> ReadAsync(IConfiguration configuration, CancellationToken ct)
    {
        try
        {
            var connectionString = PersistenceServiceCollectionExtensions.ResolveConnectionString(configuration);
            var builder = new DbContextOptionsBuilder<TwinDbContext>();
            if (PersistenceServiceCollectionExtensions.IsSqlServer(connectionString))
            {
                builder.UseSqlServer(connectionString, sql => sql.CommandTimeout(30).EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null));
            }
            else
            {
                builder.UseSqlite(connectionString);
            }
            await using var db = new TwinDbContext(builder.Options);
            return await db.IngestionCursors.AsNoTracking().Where(c => c.SourceKey == CursorKey).Select(c => c.LastCursor).FirstOrDefaultAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }
}
