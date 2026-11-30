using Microsoft.Data.SqlClient;

namespace DigitalTwin.Messaging;

/// <summary>
/// Retries a statement that failed because the database reached its size quota. Deletes free space only after the
/// version store and ghost cleanup reclaim the old rows, so a delete at the quota can itself fail; waiting lets cleanup
/// catch up instead of abandoning the retention run.
/// </summary>
public static class SizeQuotaBackoff
{
    // 40544: Azure SQL database reached its size quota. 1105/1101: no space in the filegroup.
    private static readonly HashSet<int> SqlNumbers = [40544, 1105, 1101];

    public static bool Matches(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            // A batch can report several errors; the quota one is not always first.
            if (e is SqlException sql && (SqlNumbers.Contains(sql.Number) || sql.Errors.Cast<SqlError>().Any(err => SqlNumbers.Contains(err.Number))))
            {
                return true;
            }
        }
        return false;
    }

    public static Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, IReadOnlyList<TimeSpan> delays, TimeProvider timeProvider, CancellationToken ct)
        => RunAsync(action, delays, timeProvider, Matches, ct);

    public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, IReadOnlyList<TimeSpan> delays, TimeProvider timeProvider,
        Func<Exception, bool> isQuotaFailure, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await action(ct);
            }
            catch (Exception ex) when (attempt < delays.Count && isQuotaFailure(ex))
            {
                await Task.Delay(delays[attempt], timeProvider, ct);
            }
        }
    }
}
