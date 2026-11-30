using System.Reflection;
using DigitalTwin.Application.Intake;
using DigitalTwin.Core.Ports;
using DigitalTwin.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>Quota relief: shed the optional raw intake index at the size quota, restore it at 25% free, never flap.</summary>
public sealed class IndexSheddingTests
{
    private static readonly IndexSheddingOptions Defaults = new();

    private static DatabaseUsage Used(double usedMb, double maxMb = 2048) => new(usedMb, usedMb, maxMb, new Dictionary<string, double>());

    [Theory]
    [InlineData(2046.5, true, IndexSheddingAction.Shed)]      // Nov 29: 0.07% free
    [InlineData(1960, true, IndexSheddingAction.Shed)]        // just under 5% free
    [InlineData(1900, true, IndexSheddingAction.None)]        // over 5% free: keep it
    [InlineData(1900, false, IndexSheddingAction.None)]       // shed, under 25% free: stays shed (hysteresis)
    [InlineData(1600, false, IndexSheddingAction.None)]       // 21.9% free: still shed
    [InlineData(1536, false, IndexSheddingAction.Restore)]    // exactly 25% free: restore
    [InlineData(900, false, IndexSheddingAction.Restore)]
    [InlineData(900, true, IndexSheddingAction.None)]
    public void DecidesFromFreeSpaceWithHysteresis(double usedMb, bool present, IndexSheddingAction expected)
        => Assert.Equal(expected, RawIntakeIndexShedder.Decide(Used(usedMb), present, Defaults));

    [Fact]
    public void WithoutAKnownCapTheIndexIsAlwaysRestored()
    {
        Assert.Equal(IndexSheddingAction.Restore, RawIntakeIndexShedder.Decide(Used(10, maxMb: 0), present: false, Defaults));
        Assert.Equal(IndexSheddingAction.None, RawIntakeIndexShedder.Decide(Used(10, maxMb: 0), present: true, Defaults));
    }

    [Fact]
    public void DisabledNeverSheds()
        => Assert.Equal(IndexSheddingAction.None, RawIntakeIndexShedder.Decide(Used(2047), present: true, new IndexSheddingOptions { Enabled = false }));

    [Fact]
    public async Task ShedsAtTheQuotaThenRestoresOnceThereIsRoomAndIsIdempotent()
    {
        var index = new FakeIndex();
        var usage = Used(2046.5);
        using var maintenance = new MaintenanceLock();
        var shedder = new RawIntakeIndexShedder(FakeStore.Returning(() => usage), index, maintenance, Options.Create(new IndexSheddingOptions()), TimeProvider.System);

        var shed = await shedder.EvaluateAsync(default);
        Assert.False(shed.Present);
        Assert.Equal(IndexSheddingAction.Shed, shed.LastAction);
        Assert.Equal(8.5, shed.FreedMb);
        Assert.True(shedder.Relieving);

        // Pruning is under way but the database is not 25% free yet: nothing changes, nothing is recreated.
        usage = Used(1700);
        Assert.False((await shedder.EvaluateAsync(default)).Present);
        await shedder.EvaluateAsync(default);
        Assert.Equal((1, 0), (index.Drops, index.Creates));

        usage = Used(1100);
        var restored = await shedder.EvaluateAsync(default);
        Assert.True(restored.Present);
        Assert.Equal(IndexSheddingAction.Restore, restored.LastAction);
        Assert.False(shedder.Relieving);
        await shedder.EvaluateAsync(default);
        Assert.Equal((1, 1), (index.Drops, index.Creates));
    }

    [Fact]
    public async Task UnderFortyPercentFreeRetentionStaysOnTheShortCadenceWithoutShedding()
    {
        var index = new FakeIndex();
        var usage = Used(2046.5, maxMb: 5120); // S0 with 5 GB: 60% free, nothing to shed
        using var maintenance = new MaintenanceLock();
        var shedder = new RawIntakeIndexShedder(FakeStore.Returning(() => usage), index, maintenance, Options.Create(new IndexSheddingOptions()), TimeProvider.System);
        await shedder.EvaluateAsync(default);
        Assert.False(shedder.UnderPressure);

        usage = Used(1500); // Basic 2 GB: 26.8% free
        var status = await shedder.EvaluateAsync(default);
        Assert.True(status.Present);
        Assert.True(shedder.UnderPressure);
        Assert.False(shedder.Relieving);

        usage = Used(1000); // 51% free
        await shedder.EvaluateAsync(default);
        Assert.False(shedder.UnderPressure);
        Assert.Equal(0, index.Drops);
    }

    [Fact]
    public async Task SkipsWhileOtherMaintenanceRuns()
    {
        var index = new FakeIndex();
        using var maintenance = new MaintenanceLock();
        var shedder = new RawIntakeIndexShedder(FakeStore.Returning(() => Used(2047)), index, maintenance, Options.Create(new IndexSheddingOptions()), TimeProvider.System);
        using (await maintenance.TryEnterAsync("retention", TimeSpan.Zero, default))
        {
            await shedder.EvaluateAsync(default);
        }
        Assert.Equal(0, index.Drops);
        Assert.True(index.Present);
    }

    [Fact]
    public async Task AFailedDropIsReportedAndLeavesTheIndexPresent()
    {
        var index = new FakeIndex { FailDrop = true };
        using var maintenance = new MaintenanceLock();
        var shedder = new RawIntakeIndexShedder(FakeStore.Returning(() => Used(2047)), index, maintenance, Options.Create(new IndexSheddingOptions()), TimeProvider.System);
        var status = await shedder.EvaluateAsync(default);
        Assert.True(status.Present);
        Assert.Contains("boom", status.LastError);
        Assert.False(shedder.Relieving);
    }

    [Fact]
    public async Task StartupShedsBeforeTheHostStartsAndNeverFailsStartup()
    {
        var index = new FakeIndex();
        using var maintenance = new MaintenanceLock();
        var services = new ServiceCollection()
            .AddSingleton(new RawIntakeIndexShedder(FakeStore.Returning(() => Used(2046.5)), index, maintenance, Options.Create(new IndexSheddingOptions()), TimeProvider.System))
            .BuildServiceProvider();
        await services.ShedOrRestoreRawIntakeIndexAsync(NullLogger.Instance);
        Assert.False(index.Present);

        var failing = new ServiceCollection()
            .AddSingleton(new RawIntakeIndexShedder(FakeStore.Returning(() => throw new InvalidOperationException("db down")), new FakeIndex(), maintenance, Options.Create(new IndexSheddingOptions()), TimeProvider.System))
            .BuildServiceProvider();
        await failing.ShedOrRestoreRawIntakeIndexAsync(NullLogger.Instance);
    }

    [Fact]
    public async Task QuotaFailuresAreRetriedAfterABackoff()
    {
        var calls = 0;
        var result = await SizeQuotaBackoff.RunAsync(_ => ++calls < 3 ? throw new QuotaException() : Task.FromResult(42),
            [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero], TimeProvider.System, e => e is QuotaException, default);
        Assert.Equal((42, 3), (result, calls));
    }

    [Fact]
    public async Task OtherFailuresAndExhaustedRetriesAreThrown()
    {
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => SizeQuotaBackoff.RunAsync<int>(_ => { calls++; throw new InvalidOperationException(); },
            [TimeSpan.Zero], TimeProvider.System, e => e is QuotaException, default));
        Assert.Equal(1, calls);

        calls = 0;
        await Assert.ThrowsAsync<QuotaException>(() => SizeQuotaBackoff.RunAsync<int>(_ => { calls++; throw new QuotaException(); },
            [TimeSpan.Zero, TimeSpan.Zero], TimeProvider.System, e => e is QuotaException, default));
        Assert.Equal(3, calls);
        Assert.False(SizeQuotaBackoff.Matches(new QuotaException()));
    }

    private sealed class QuotaException : Exception;

    private sealed class FakeIndex : IRawIntakeIndexMaintenance
    {
        public bool Present { get; private set; } = true;
        public bool FailDrop { get; init; }
        public int Drops { get; private set; }
        public int Creates { get; private set; }
        public string IndexName => "ix_raw_intake_received";
        public Task<bool> ExistsAsync(CancellationToken ct) => Task.FromResult(Present);

        public Task<double> DropAsync(CancellationToken ct)
        {
            if (FailDrop)
            {
                throw new InvalidOperationException("boom");
            }
            Drops++;
            Present = false;
            return Task.FromResult(8.5);
        }

        public Task CreateAsync(CancellationToken ct)
        {
            Creates++;
            Present = true;
            return Task.CompletedTask;
        }
    }

    /// <summary>An ITwinStore that answers only GetDatabaseUsageAsync (all the shedder reads).</summary>
    public class FakeStore : DispatchProxy
    {
        private Func<DatabaseUsage> _usage = () => throw new InvalidOperationException();

        public static ITwinStore Returning(Func<DatabaseUsage> usage)
        {
            var store = Create<ITwinStore, FakeStore>();
            ((FakeStore)(object)store)._usage = usage;
            return store;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(ITwinStore.GetDatabaseUsageAsync)
                ? Task.FromResult(_usage())
                : throw new NotSupportedException(targetMethod?.Name);
    }
}
