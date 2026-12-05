using DigitalTwin.Core.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DigitalTwin.Persistence;

public static partial class PersistenceServiceCollectionExtensions
{
    public static IServiceCollection AddTwinPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = ResolveConnectionString(configuration);
        var useSqlServer = IsSqlServer(connectionString);

        void Configure(DbContextOptionsBuilder dbOpts)
        {
            if (useSqlServer)
            {
                dbOpts.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure(5, TimeSpan.FromSeconds(10), null));
            }
            else
            {
                dbOpts.UseSqlite(connectionString);
            }
        }
        services.AddDbContextFactory<TwinDbContext>(Configure);
        // Rebuild batches write thousands of rows per statement on a 5 DTU tier: allow minutes, not 30 s.
        services.AddDbContextFactory<ShadowTwinDbContext>(dbOpts =>
        {
            Configure(dbOpts);
            if (useSqlServer)
            {
                dbOpts.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure(5, TimeSpan.FromSeconds(10), null).CommandTimeout(300));
            }
        });
        // ADR-055: the primary watched system's partition is the dbo tables; every other system has its own partition.
        services.AddSingleton<EfTwinStore>(sp => new EfTwinStore(sp.GetRequiredService<IDbContextFactory<TwinDbContext>>(), WatchedSystemIds(sp)[0]));
        services.AddSingleton<ITwinStore>(sp => sp.GetRequiredService<EfTwinStore>());
        services.AddSingleton(sp => new SystemPartitionStores(sp.GetRequiredService<ITwinStore>(), WatchedSystemIds(sp), connectionString));
        services.AddSingleton<ISystemStores>(sp => sp.GetRequiredService<SystemPartitionStores>());
        services.AddSingleton<IRebuildTarget, ShadowRebuildTarget>();
        return services;
    }

    /// <summary>The watched systems in configuration order; a host without a registry watches the default system only.</summary>
    private static List<string> WatchedSystemIds(IServiceProvider sp)
        => sp.GetService<Core.Systems.SystemRegistry>()?.Systems.Select(s => s.SystemSlug).ToList()
            ?? [sp.GetService<Core.Hierarchy.PlatformDefinition>()?.SystemSlug ?? Core.Hierarchy.PlatformDefinition.Default.SystemSlug];

    public static string ResolveConnectionString(IConfiguration configuration)
        => new[]
        {
            configuration.GetConnectionString("TwinDb"),
            configuration["TWIN_DB_CONNECTION_STRING"],
            configuration["Twin:ConnectionString"]
        }.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "Data Source=twin.db";

    /// <summary>SQLite only for file (*.db) or in-memory data sources; everything else is SQL Server.</summary>
    public static bool IsSqlServer(string connectionString)
        => !(connectionString.Contains(".db", StringComparison.OrdinalIgnoreCase)
            || connectionString.Contains(":memory:", StringComparison.OrdinalIgnoreCase)
            || connectionString.Contains("Mode=Memory", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Creates the twin model tables. Must run before any other component (Wolverine, raw intake) creates
    /// tables, because EnsureCreated is a no-op once a database contains any table.
    /// </summary>
    public static async Task InitializeTwinPersistenceAsync(this IServiceProvider services, ILogger logger, CancellationToken ct = default)
    {
        var dbFactory = services.GetRequiredService<IDbContextFactory<TwinDbContext>>();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                await db.Database.EnsureCreatedAsync(ct);
                if (db.Database.IsSqlServer())
                {
                    // ADR-055: journal rows carry their system. Nullable, so adding it is metadata-only on the large journal.
                    await db.Database.ExecuteSqlRawAsync(JournalSystemIdDdl, ct);
                    await db.Database.ExecuteSqlRawAsync(TwinDbContext.LegacyJournalIndexDdl("dbo"), ct);
                    // Tables added after the first deploy: EnsureCreated never alters an existing database.
                    await db.Database.ExecuteSqlRawAsync(ProjectionVersionsDdl, ct);
                    await db.Database.ExecuteSqlRawAsync(StateAsOfIndexDdl, ct);
                    await db.Database.ExecuteSqlRawAsync(ChainIndexDdl, ct);
                    await db.Database.ExecuteSqlRawAsync(TwinDbContext.RecentJournalIndexDdl("dbo"), ct);
                    await db.Database.ExecuteSqlRawAsync(TypeTimeIndexDdl, ct);
                    // ADR-055: the replay check's journal fingerprint reads only this index (Basic tier budget). Building it
                    // reads the whole journal once, which can take minutes on 5 DTU: online and off the startup path.
                    _ = Task.Run(() => CreateFingerprintIndexAsync(dbFactory, logger), CancellationToken.None);
                    await EnableAsyncStatisticsAsync(db, logger, ct);
                    // A rebuild interrupted by a restart left its shadow behind; live tables were never touched.
                    await services.GetRequiredService<IRebuildTarget>().DiscardAsync(ct);
                }
                // ADR-055: the partitions of the other watched systems (none when the twin watches one system).
                await services.GetRequiredService<SystemPartitionStores>().InitializeAsync(ct);
                return;
            }
            catch (Exception ex) when (attempt < 6)
            {
                LogDatabaseRetry(logger, attempt, ex);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    /// <summary>
    /// Queries compile on the statistics they have while a stale one refreshes in the background: on S0 a synchronous
    /// auto-update after a large compaction (STATMAN over the journal) held a storage read and IO at 100% for minutes
    /// and pushed live intake past its 30-second command timeout (Nov 30). Best effort: the twin runs either way.
    /// </summary>
    private static async Task EnableAsyncStatisticsAsync(TwinDbContext db, ILogger logger, CancellationToken ct)
    {
        try
        {
            var on = await db.Database.SqlQueryRaw<bool>(AsyncStatisticsQuery).SingleAsync(ct);
            if (!on)
            {
                // Azure SQL: ALTER DATABASE must be the only statement in its batch, so the check above is a separate query.
                db.Database.SetCommandTimeout(TimeSpan.FromSeconds(30));
                await db.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS_ASYNC ON", ct);
            }
            // A finished background update waits at low priority for its schema lock instead of queueing intake behind it.
            var lowPriority = await db.Database.SqlQueryRaw<int>(LowPriorityQuery).ToListAsync(ct);
            if (lowPriority is [0])
            {
                db.Database.SetCommandTimeout(TimeSpan.FromSeconds(30));
                await db.Database.ExecuteSqlRawAsync("ALTER DATABASE SCOPED CONFIGURATION SET ASYNC_STATS_UPDATE_WAIT_AT_LOW_PRIORITY = ON", ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogAsyncStatisticsFailed(logger, ex);
        }
        finally
        {
            db.Database.SetCommandTimeout(null);
        }
    }

    private static async Task CreateFingerprintIndexAsync(IDbContextFactory<TwinDbContext> dbFactory, ILogger logger)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
            await db.Database.ExecuteSqlRawAsync(TwinDbContext.FingerprintIndexDdl("dbo"), CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogFingerprintIndexFailed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Journal fingerprint index not created; the replay check's fingerprint reads the journal instead")]
    private static partial void LogFingerprintIndexFailed(ILogger logger, Exception ex);

    private const string AsyncStatisticsQuery = "SELECT is_auto_update_stats_async_on AS [Value] FROM sys.databases WHERE database_id = DB_ID()";

    /// <summary>No row where the option does not exist (before SQL Server 2022): then nothing is set.</summary>
    private const string LowPriorityQuery =
        "SELECT CAST(value AS int) AS [Value] FROM sys.database_scoped_configurations WHERE name = 'ASYNC_STATS_UPDATE_WAIT_AT_LOW_PRIORITY'";

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not turn on asynchronous statistics updates; queries keep waiting on stale statistics")]
    private static partial void LogAsyncStatisticsFailed(ILogger logger, Exception ex);

    private const string JournalSystemIdDdl = """
        IF COL_LENGTH('dbo.ObservedEvents', 'SystemId') IS NULL
        ALTER TABLE dbo.ObservedEvents ADD [SystemId] nvarchar(64) NULL;
        """;

    private const string ProjectionVersionsDdl = """
        IF OBJECT_ID('dbo.TwinProjectionVersions') IS NULL
        CREATE TABLE dbo.TwinProjectionVersions (
            [Kind] nvarchar(64) NOT NULL,
            [Key] nvarchar(256) NOT NULL,
            [ObservedAt] datetimeoffset NOT NULL,
            [EventKey] nvarchar(256) NOT NULL,
            [ContentHash] nvarchar(32) NOT NULL,
            CONSTRAINT PK_TwinProjectionVersions PRIMARY KEY ([Kind], [Key])
        );
        """;

    private const string StateAsOfIndexDdl = $"""
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = '{TwinDbContext.StateAsOfIndexName}' AND object_id = OBJECT_ID('dbo.ObservedEvents'))
        CREATE INDEX [{TwinDbContext.StateAsOfIndexName}] ON dbo.ObservedEvents ([EventType], [SubjectType], [SubjectId], [OccurredAt]);
        """;

    private const string TypeTimeIndexDdl = $"""
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = '{TwinDbContext.TypeTimeIndexName}' AND object_id = OBJECT_ID('dbo.ObservedEvents'))
        CREATE INDEX [{TwinDbContext.TypeTimeIndexName}] ON dbo.ObservedEvents ([EventType], [OccurredAt]);
        """;

    private const string ChainIndexDdl = $"""
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = '{TwinDbContext.ChainIndexName}' AND object_id = OBJECT_ID('dbo.ObservedEvents'))
        CREATE INDEX [{TwinDbContext.ChainIndexName}] ON dbo.ObservedEvents ([ChainId]);
        """;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Twin database initialization attempt {Attempt} failed; retrying in 5s")]
    private static partial void LogDatabaseRetry(ILogger logger, int attempt, Exception ex);
}
