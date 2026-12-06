using DigitalTwin.Application.Configuration;
using DigitalTwin.Core.Configuration;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Systems;
using DigitalTwin.Persistence;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#77, ADR-061: systems a merged twin-config adds start with one restart, from the stored last good config.</summary>
public sealed class TwinConfigApplyTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 21, 0, 0, TimeSpan.Zero);
    private static readonly TwinConfigRevision Revision = new("ccc333", "jpalermo", Now);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "twin-apply-" + Guid.NewGuid().ToString("N"));
    private readonly Source _source = new();
    private readonly Lifetime _lifetime = new();
    private string _connectionString = null!;
    private EfTwinStore _store = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _connectionString = $"Data Source={Path.Combine(_directory, "twin.db")}";
        var options = new DbContextOptionsBuilder<TwinDbContext>().UseSqlite(_connectionString).Options;
        var factory = new Factory(options);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
        }
        _store = new EfTwinStore(factory, "cmdemo1");
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a temp directory left behind does not affect the result.
        }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AnAddedSystemRestartsTheTwinOnceAndStartsFromTheStoredConfig()
    {
        _source.Next = Snapshot(("cmdemo1", true), ("contoso", true));
        using var reconciler = Reconciler(Single());

        var first = await reconciler.RunAsync(CancellationToken.None);
        var second = await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal("restarting", first.State);
        Assert.Equal(1, _lifetime.Stops);
        Assert.Equal("pending", second.State);
        Assert.Equal(["contoso"], second.Plan!.Added);

        var stored = await TwinConfigCursorReader.ReadAsync(Configuration(_connectionString), CancellationToken.None);
        var (registry, added, problem) = TwinConfigReconciler.WithStoredSystems(Single(), stored);
        Assert.Null(problem);
        Assert.Equal(["contoso"], added);
        Assert.Equal(["cmdemo1", "contoso"], registry.Systems.Select(s => s.SystemSlug));
        Assert.Equal("cmdemo1", registry.Primary.SystemSlug);

        using var restarted = Reconciler(registry);
        var after = await restarted.RunAsync(CancellationToken.None);
        Assert.Equal("in-sync", after.State);
        Assert.Equal(1, _lifetime.Stops);
    }

    [Fact]
    public async Task AnInactiveSystemIsNotStartedAndARunningOneIsRetired()
    {
        _source.Next = Snapshot(("cmdemo1", true), ("contoso", false));
        using (var single = Reconciler(Single()))
        {
            var status = await single.RunAsync(CancellationToken.None);
            Assert.Equal("in-sync", status.State);
            Assert.False(status.Systems.Single(s => s.SystemId == "contoso").Active);
        }

        using var both = Reconciler(SystemFixtures.TwoSystems());
        var retired = await both.RunAsync(CancellationToken.None);

        Assert.Equal(["contoso"], retired.Retired);
        Assert.Equal(0, _lifetime.Stops);
    }

    [Fact]
    public async Task WithRestartToApplyOffTheAddedSystemWaitsForTheNextDeploy()
    {
        _source.Next = Snapshot(("cmdemo1", true), ("contoso", true));
        using var reconciler = Reconciler(Single(), restart: false);

        var status = await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal("pending", status.State);
        Assert.Equal(0, _lifetime.Stops);
    }

    [Fact]
    public async Task ASystemWhosePlatformDoesNotBuildIsReportedAndNeverRestartsTheTwin()
    {
        _source.Next = Snapshot(("cmdemo1", true), ("contoso", true)) with
        {
            Platforms = new Dictionary<string, string>
            {
                ["cmdemo1.platform.json"] = """{"systemSlug":"cmdemo1"}""",
                ["contoso.platform.json"] = """{"systemSlug":"contoso"}"""
            }
        };
        using var reconciler = Reconciler(Single());

        var status = await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal("pending", status.State);
        Assert.Contains(status.Problems, p => p.Contains("contoso", StringComparison.Ordinal));
        Assert.Equal(0, _lifetime.Stops);
    }

    [Fact]
    public void AddingSystemsReportsMissingMismatchedAndConflictingPlatforms()
    {
        var running = Single();

        Assert.Equal("system 'contoso' has no readable platform file",
            TwinConfigReconciliation.WithAddedSystems(running, ["contoso"], new Dictionary<string, string>()).Problem);
        Assert.Equal("system 'other' names a platform file for 'contoso'",
            TwinConfigReconciliation.WithAddedSystems(running, ["other"], new Dictionary<string, string> { ["other"] = ContosoPlatform() }).Problem);
        var conflict = TwinConfigReconciliation.WithAddedSystems(running, ["cmdemo2"],
            new Dictionary<string, string> { ["cmdemo2"] = PlatformJson("cmdemo1").Replace("\"systemSlug\": \"cmdemo1\"", "\"systemSlug\": \"cmdemo2\"", StringComparison.Ordinal) });
        Assert.Same(running, conflict.Registry);
        Assert.Empty(conflict.Added);
        Assert.NotNull(conflict.Problem);
        Assert.Same(running, TwinConfigReconciliation.WithAddedSystems(running, ["cmdemo1"], new Dictionary<string, string>()).Registry);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    public void WithoutAReadableStoredConfigTheDeployedSystemsStart(string? stored)
    {
        var deployed = Single();

        var (registry, added, _) = TwinConfigReconciler.WithStoredSystems(deployed, stored);

        Assert.Same(deployed, registry);
        Assert.Empty(added);
    }

    [Fact]
    public async Task TheConfigStatusShowsWhatStartupAdded()
    {
        _source.Next = Snapshot(("cmdemo1", true));
        using var reconciler = new TwinConfigReconciler(_source, _store, Single(), new SystemLifecycle(Single()), new ManualClock(Now),
            startup: new TwinConfigStartup(["contoso"], "a problem"));

        var status = await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal(["contoso"], status.Startup!.Added);
        Assert.Equal("a problem", status.Startup.Problem);
    }

    [Fact]
    public async Task TheCursorReaderReturnsNothingWhenTheDatabaseHasNoTwinTables()
    {
        var empty = $"Data Source={Path.Combine(_directory, "empty.db")}";

        Assert.Null(await TwinConfigCursorReader.ReadAsync(Configuration(empty), CancellationToken.None));
        Assert.Null(await TwinConfigCursorReader.ReadAsync(Configuration(_connectionString), CancellationToken.None));
    }

    [Fact]
    public void ActiveMustBeABoolean()
    {
        var errors = TwinConfigValidator.Validate(
            [new TwinSystemConfig("contoso.system.json", """{"system":"contoso","active":"no","platform":"p.json","connectors":[]}""")],
            _ => """{"systemSlug":"contoso"}""");

        Assert.Contains("contoso.system.json: active must be true or false", errors);
    }

    [Fact]
    public async Task AHealthWindowOverrideAppliesAtOnceAndIsDroppedWhenRemoved()
    {
        var overrides = new TwinOverrides();
        _source.Next = WithOverrides("""{"healthWindowMinutes":30}""");
        using var reconciler = new TwinConfigReconciler(_source, _store, Single(), new SystemLifecycle(Single()), new ManualClock(Now), _lifetime,
            overrides: overrides);

        var status = await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal("in-sync", status.State);
        Assert.Equal(0, _lifetime.Stops);
        Assert.Equal(30, Assert.Single(status.Systems).HealthWindowMinutes);
        Assert.Equal(TimeSpan.FromMinutes(30), overrides.HealthWindows["cmdemo1"]);

        _source.Next = WithOverrides("{}");
        await reconciler.RunAsync(CancellationToken.None);

        Assert.Empty(overrides.HealthWindows);
        Assert.Equal(0, _lifetime.Stops);
    }

    [Fact]
    public async Task StoredOverridesApplyAtStartup()
    {
        _source.Next = WithOverrides("""{"healthWindowMinutes":45}""");
        using (var first = Reconciler(Single()))
        {
            await first.RunAsync(CancellationToken.None);
        }
        var overrides = new TwinOverrides();
        using var restarted = new TwinConfigReconciler(_source, _store, Single(), new SystemLifecycle(Single()), new ManualClock(Now),
            overrides: overrides);

        await restarted.ApplyStoredAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromMinutes(45), overrides.HealthWindows["cmdemo1"]);
    }

    [Theory]
    [InlineData("""{"healthWindowMinutes":0}""", "healthWindowMinutes")]
    [InlineData("""{"healthWindowMinutes":"30"}""", "healthWindowMinutes")]
    [InlineData("""{"healthWindowMinutes":2000}""", "healthWindowMinutes")]
    [InlineData("""{"correlationWindowMinutes":7.5}""", "correlationWindowMinutes")]
    public void AWindowOverrideMustBeWholeMinutesUpToADay(string overrides, string key)
    {
        var snapshot = WithOverrides(overrides);

        var errors = TwinConfigValidator.Validate(snapshot.Files, p => snapshot.Platforms.GetValueOrDefault(p));

        Assert.Contains($"cmdemo1.system.json: overrides.{key} must be a whole number of minutes from 1 to 1440", errors);
    }

    [Fact]
    public void AValidWindowOverridePassesValidation()
    {
        var snapshot = WithOverrides("""{"healthWindowMinutes":30,"correlationWindowMinutes":20}""");

        Assert.Empty(TwinConfigValidator.Validate(snapshot.Files, p => snapshot.Platforms.GetValueOrDefault(p)));
    }

    private static TwinConfigSnapshot WithOverrides(string overrides)
        => Snapshot(("cmdemo1", true)) with
        {
            Files = [new TwinSystemConfig("cmdemo1.system.json",
                $$"""{"system":"cmdemo1","platform":"cmdemo1.platform.json","connectors":[],"overrides":{{overrides}}}""")]
        };

    private TwinConfigReconciler Reconciler(SystemRegistry registry, bool restart = true)
        => new(_source, _store, registry, new SystemLifecycle(registry), new ManualClock(Now), _lifetime,
            Options.Create(new TwinConfigOptions { RestartToApply = restart }));

    private static SystemRegistry Single() => new([PlatformDefinition.Cmdemo1()]);

    private static TwinConfigSnapshot Snapshot(params (string Id, bool Active)[] systems)
        => new(
            Revision,
            [.. systems.Select(s => new TwinSystemConfig($"{s.Id}.system.json",
                $$"""{"system":"{{s.Id}}","active":{{(s.Active ? "true" : "false")}},"platform":"{{s.Id}}.platform.json","connectors":[]}"""))],
            systems.ToDictionary(s => $"{s.Id}.platform.json", s => PlatformJson(s.Id)),
            systems.ToDictionary(s => $"{s.Id}.system.json", _ => Revision));

    private static string ContosoPlatform() => PlatformJson("contoso");

    private static string PlatformJson(string id) => File.ReadAllText(Path.Combine(RepoRoot(), "docs", "platforms", $"{id}.platform.json"));

    private static IConfiguration Configuration(string connectionString)
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Twin:ConnectionString"] = connectionString }).Build();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "cmdemo1-digitaltwin.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class Source : ITwinConfigSource
    {
        public TwinConfigSnapshot? Next { get; set; }

        public Task<TwinConfigSnapshot?> ReadAsync(CancellationToken ct) => Task.FromResult(Next);
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public int Stops { get; private set; }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => Stops++;
    }

    private sealed class Factory(DbContextOptions<TwinDbContext> options) : IDbContextFactory<TwinDbContext>
    {
        public TwinDbContext CreateDbContext() => new(options);
    }
}
