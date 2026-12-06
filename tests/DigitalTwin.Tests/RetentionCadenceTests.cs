using DigitalTwin.Application.Intake;
using DigitalTwin.Application.Workers;
using Xunit;

namespace DigitalTwin.Tests;

public sealed class RetentionCadenceTests
{
    private static readonly TimeSpan Relief = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Backlog = new JournalRetentionOptions { BacklogInterval = TimeSpan.FromHours(3) }.BacklogInterval;
    private static readonly TimeSpan Daily = TimeSpan.FromHours(24);

    [Theory]
    [InlineData(false, false, 24 * 60)]
    [InlineData(false, true, 3 * 60)]
    [InlineData(true, false, 15)]
    [InlineData(true, true, 15)]
    public void TheShortestApplicableCadenceWins(bool underPressure, bool journalBacklog, int expectedMinutes)
        => Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), RawIntakeRetentionHostedService.NextDelay(underPressure, journalBacklog, Relief, Backlog, Daily));

    [Fact]
    public void ABacklogNeverStretchesAShorterConfiguredInterval()
        => Assert.Equal(TimeSpan.FromHours(1), RawIntakeRetentionHostedService.NextDelay(false, true, Relief, Backlog, TimeSpan.FromHours(1)));

    [Theory]
    [InlineData(2, "2026-12-04")]
    [InlineData(12, "2026-11-24")]
    public void TheRawArchiveKeepsItsWindowOfWholeDays(int archiveDays, string keptFrom)
    {
        // ADR-065: with ArchiveDays = 2, on Dec 6 (any time of day, UTC) the archive keeps Dec 4 onwards.
        var now = DateTimeOffset.Parse("2026-12-06T23:59:00Z", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(DateOnly.Parse(keptFrom, System.Globalization.CultureInfo.InvariantCulture), RawIntakeRetentionService.ArchiveKeptFrom(now, new RetentionOptions { ArchiveDays = archiveDays }));
    }

    [Fact]
    public void WithoutAnArchiveWindowEveryDayFileIsKept()
        => Assert.Null(RawIntakeRetentionService.ArchiveKeptFrom(DateTimeOffset.UnixEpoch, new RetentionOptions()));
}
