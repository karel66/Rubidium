namespace Rubidium.Scheduling;

internal static class Waiting
{
    /// <summary>
    /// Longest single wait. The thread wakes at least this often and recomputes the time left, so system clock
    /// changes and sleep/resume are picked up within this interval.
    /// </summary>
    public static readonly TimeSpan MaxSlice = TimeSpan.FromMinutes(1);

    /// <summary>Waits until <paramref name="target"/>, in slices of at most <see cref="MaxSlice"/>. False if stopped.</summary>
    public static bool Until(TimeProvider time, DateTimeOffset target, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            var remaining = target - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                return true;

            using var elapsed = new ManualResetEventSlim();
            using var timer = time.CreateTimer(static state => ((ManualResetEventSlim)state!).Set(), elapsed,
                remaining < MaxSlice ? remaining : MaxSlice, Timeout.InfiniteTimeSpan);
            try
            {
                elapsed.Wait(stopping);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return false;
    }
}
