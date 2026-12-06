using System.Text.RegularExpressions;
using DigitalTwin.Core.Ports;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace DigitalTwin.Persistence;

/// <summary>
/// ADR-055: each watched system's journal and read models. The primary system keeps the dbo tables (so a twin that watches
/// one system is unchanged); every other system gets the same tables in its own SQL schema (<c>twin_&lt;system&gt;</c>), or its
/// own database file on SQLite. A partition is created from the EF model on startup, like a rebuild's shadow.
/// </summary>
public sealed partial class SystemPartitionStores : ISystemStores
{
    private readonly Dictionary<string, ITwinStore> _stores;
    private readonly List<(string SystemId, IDbContextFactory<TwinDbContext> Factory, string? Schema)> _partitions = [];

    public SystemPartitionStores(ITwinStore primary, IReadOnlyList<string> systemIds, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(systemIds);
        if (systemIds.Count == 0)
        {
            throw new ArgumentException("At least one watched system is required.", nameof(systemIds));
        }
        SystemIds = systemIds.ToList();
        PrimarySystemId = SystemIds[0];
        _stores = new Dictionary<string, ITwinStore>(StringComparer.OrdinalIgnoreCase) { [PrimarySystemId] = primary };
        var sqlServer = PersistenceServiceCollectionExtensions.IsSqlServer(connectionString);
        foreach (var systemId in SystemIds.Skip(1))
        {
            var schema = sqlServer ? SchemaFor(systemId) : null;
            var builder = new DbContextOptionsBuilder<PartitionTwinDbContext>();
            if (sqlServer)
            {
                builder.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure(5, TimeSpan.FromSeconds(10), null));
            }
            else
            {
                builder.UseSqlite(SqliteConnectionFor(connectionString, systemId));
            }
            builder.ReplaceService<IModelCacheKeyFactory, PartitionModelCacheKeyFactory>();
            var factory = new PartitionContextFactory(builder.Options, schema);
            _partitions.Add((systemId, factory, schema));
            _stores[systemId] = new EfTwinStore(factory, systemId);
        }
    }

    public string PrimarySystemId { get; }

    public IReadOnlyList<string> SystemIds { get; }

    public ITwinStore Partition(string systemId)
        => _stores.TryGetValue(systemId, out var store)
            ? store
            : throw new KeyNotFoundException($"System '{systemId}' is not watched by this twin.");

    /// <summary>The SQL schema of a non-primary system's partition: <c>twin_</c> plus the system id in lower-case letters, digits and underscores.</summary>
    public static string SchemaFor(string systemId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(systemId);
        var safe = UnsafeSchemaCharacters().Replace(systemId.Trim().ToLowerInvariant(), "_");
        return "twin_" + safe;
    }

    /// <summary>The SQLite database of a non-primary system's partition: the primary's file or in-memory name with the system id added.</summary>
    public static string SqliteConnectionFor(string connectionString, string systemId)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        var suffix = "-" + SchemaFor(systemId);
        var source = builder.DataSource;
        var query = source.IndexOf('?', StringComparison.Ordinal);
        var path = query >= 0 ? source[..query] : source;
        var rest = query >= 0 ? source[query..] : "";
        builder.DataSource = path.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
            ? path[..^3] + suffix + ".db" + rest
            : path + suffix + rest;
        return builder.ToString();
    }

    /// <summary>Creates every non-primary partition that does not exist yet. Idempotent; the primary's tables are created by the caller.</summary>
    public async Task InitializeAsync(CancellationToken ct)
    {
        foreach (var (_, factory, schema) in _partitions)
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            if (schema is null)
            {
                await db.Database.EnsureCreatedAsync(ct);
                continue;
            }
            var exists = await db.Database.SqlQueryRaw<int>(
                "SELECT CASE WHEN OBJECT_ID({0}) IS NULL THEN 0 ELSE 1 END AS [Value]", $"[{schema}].[ObservedEvents]").SingleAsync(ct);
            if (exists == 1)
            {
                continue;
            }
            var script = db.Database.GenerateCreateScript();
            foreach (var batch in script.Split(["\nGO", "\r\nGO"], StringSplitOptions.RemoveEmptyEntries).Select(b => b.Trim()).Where(b => b.Length > 0))
            {
                await db.Database.ExecuteSqlRawAsync(batch, ct);
            }
            await db.Database.ExecuteSqlRawAsync(TwinDbContext.RecentJournalIndexDdl(schema), ct);
            await db.Database.ExecuteSqlRawAsync(TwinDbContext.LegacyJournalIndexDdl(schema), ct);
            await db.Database.ExecuteSqlRawAsync(TwinDbContext.FingerprintIndexDdl(schema), ct);
        }
    }

    [GeneratedRegex("[^a-z0-9_]")]
    private static partial Regex UnsafeSchemaCharacters();

    private sealed class PartitionContextFactory(DbContextOptions<PartitionTwinDbContext> options, string? schema) : IDbContextFactory<TwinDbContext>
    {
        public TwinDbContext CreateDbContext() => new PartitionTwinDbContext(options, schema);
    }
}

/// <summary>The twin model in one system's partition schema (ADR-055); null schema is the provider default (SQLite).</summary>
public sealed class PartitionTwinDbContext(DbContextOptions<PartitionTwinDbContext> options, string? schema) : TwinDbContext(options)
{
    public string? PartitionSchema => schema;

    protected override string? Schema => schema;
}

/// <summary>EF caches one model per context type; partitions differ only by schema, so the schema is part of the key.</summary>
// ReSharper disable once ClassNeverInstantiated.Global (EF creates it through ReplaceService)
internal sealed class PartitionModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime)
        => context is PartitionTwinDbContext partition
            ? (context.GetType(), partition.PartitionSchema, designTime)
            : (context.GetType(), designTime);
}
