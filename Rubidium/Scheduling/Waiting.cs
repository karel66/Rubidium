namespace Rubidium.Scheduling;

internal static class Waiting
{
    /// <summary>
    /// Longest single wait. The runner wakes at least this often and recomputes the time left, so system clock
    /// changes and sleep/resume are picked up within this interval.
    /// </summary>
    public static readonly TimeSpan MaxSlice = TimeSpan.FromMinutes(1);

    /// <summary>Waits asynchronously until <paramref name="target"/>, in slices of at most <see cref="MaxSlice"/>. False if stopped.</summary>
    public static async Task<bool> UntilAsync(TimeProvider time, DateTimeOffset target, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            var remaining = target - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                return true;

            try
            {
                await Task.Delay(remaining < MaxSlice ? remaining : MaxSlice, time, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return false;
    }
}
