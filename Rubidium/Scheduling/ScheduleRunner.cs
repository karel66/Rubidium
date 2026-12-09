using Rubidium.Http;

namespace Rubidium.Scheduling;

/// <summary>
/// Runs one schedule on its own dedicated thread: wait for the next occurrence, call the action URL, repeat.
/// Because the loop is sequential, runs of the same schedule never overlap. If a run lasts past later
/// occurrences, those are skipped (logged as a warning), not caught up.
/// Errors from a run are logged and the schedule carries on. Any other error ends the thread: it is logged as
/// Critical and reported through <c>onFatal</c>, instead of escaping the thread and crashing the process.
/// </summary>
public sealed class ScheduleRunner(
    Schedule schedule, ActionInvoker invoker, TimeProvider timeProvider, ILogger logger, Action<Exception>? onFatal = null)
{
    /// <summary>
    /// Longest single wait. The thread wakes at least this often and recomputes the time left, so system clock
    /// changes and sleep/resume are picked up within this interval.
    /// </summary>
    public static readonly TimeSpan MaxWaitSlice = TimeSpan.FromMinutes(1);

    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss zzz";

    private Thread? _thread;

    public Schedule Schedule => schedule;

    public bool IsRunning => _thread?.IsAlive ?? false;

    public void Start(CancellationToken stopping)
    {
        if (_thread is not null)
            throw new InvalidOperationException($"Schedule '{schedule.Name}' is already started.");

        _thread = new Thread(() => RunGuarded(stopping))
        {
            Name = $"Rubidium:{schedule.Name}",
            IsBackground = true, // never keeps the process alive on its own
        };
        _thread.Start();
    }

    /// <summary>Waits for the thread to end; true if it ended (or never started) within <paramref name="timeout"/>.</summary>
    public bool Join(TimeSpan timeout) => _thread?.Join(timeout) ?? true;

    /// <summary>An exception escaping a thread would crash the whole process, so nothing may leave this method.</summary>
    private void RunGuarded(CancellationToken stopping)
    {
        try
        {
            Run(stopping);
        }
        catch (Exception ex)
        {
            try
            {
                logger.LogCritical(ex, "[{Schedule}] Stopped because of an unexpected error; stopping the service.", schedule.Name);
                onFatal?.Invoke(ex);
            }
            catch (Exception)
            {
                // Logging or the stop request failed too; there is nothing left to try.
            }
        }
    }

    private void Run(CancellationToken stopping)
    {
        var next = schedule.GetNextOccurrence(timeProvider.GetUtcNow());
        logger.LogInformation("[{Schedule}] Started: {Cron} -> GET {Url}, time zone {TimeZone}; next run {Next}",
            schedule.Name, schedule.CronText, schedule.LogUrl, schedule.TimeZone.Id, Format(next));

        while (next is not null && WaitUntil(next.Value, stopping))
        {
            var ran = next.Value;
            try
            {
                var result = invoker.Invoke(schedule, stopping);

                var now = timeProvider.GetUtcNow();
                var skipped = CountSkipped(ran, now);
                next = NextAfter(ran, now);

                if (result.IsSuccess)
                    logger.LogInformation("[{Schedule}] GET {Url} -> {Status} in {Duration} ms; next run {Next}",
                        schedule.Name, schedule.LogUrl, (int)result.StatusCode!, Milliseconds(result.Duration), Format(next));
                else
                    logger.LogError("[{Schedule}] GET {Url} failed after {Duration} ms: {Error}; next run {Next}",
                        schedule.Name, schedule.LogUrl, Milliseconds(result.Duration), result.Error, Format(next));

                if (skipped > 0)
                {
                    // The duration comes from a monotonic timer, so it only covers the run itself. If the run alone
                    // didn't reach the following occurrence, the wall clock jumped (clock change, resume from sleep).
                    if (CountSkipped(ran, ran + result.Duration) > 0)
                        logger.LogWarning("[{Schedule}] The run took {Duration} ms, so {Skipped} scheduled run(s) were skipped.",
                            schedule.Name, Milliseconds(result.Duration), skipped);
                    else
                        logger.LogWarning("[{Schedule}] The system clock moved forward (clock change or resume from sleep), so {Skipped} scheduled run(s) were skipped.",
                            schedule.Name, skipped);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                logger.LogInformation("[{Schedule}] Request cancelled because the service is stopping.", schedule.Name);
                break;
            }
            catch (Exception ex)
            {
                // A failed run doesn't end the schedule: log it and carry on with the next occurrence.
                next = NextAfter(ran, timeProvider.GetUtcNow());
                logger.LogError(ex, "[{Schedule}] Unexpected error calling {Url}; next run {Next}",
                    schedule.Name, schedule.LogUrl, Format(next));
            }
        }

        if (next is null && !stopping.IsCancellationRequested)
            logger.LogWarning("[{Schedule}] Cron expression {Cron} has no future occurrences; the schedule has ended.",
                schedule.Name, schedule.CronText);
        else
            logger.LogInformation("[{Schedule}] Stopped.", schedule.Name);
    }

    /// <summary>Waits until <paramref name="target"/>, in slices of at most <see cref="MaxWaitSlice"/>. False if stopped.</summary>
    private bool WaitUntil(DateTimeOffset target, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            var remaining = target - timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                return true;

            using var elapsed = new ManualResetEventSlim();
            using var timer = timeProvider.CreateTimer(static state => ((ManualResetEventSlim)state!).Set(), elapsed,
                remaining < MaxWaitSlice ? remaining : MaxWaitSlice, Timeout.InfiniteTimeSpan);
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

    /// <summary>
    /// Next occurrence after the one just run. Counting from the later of the two times means a clock stepped back
    /// during or after the run can never return the same occurrence again.
    /// </summary>
    private DateTimeOffset? NextAfter(DateTimeOffset ran, DateTimeOffset now) =>
        schedule.GetNextOccurrence(now > ran ? now : ran);

    /// <summary>Occurrences after the one just run, up to and including <paramref name="now"/>.</summary>
    private int CountSkipped(DateTimeOffset ran, DateTimeOffset now) =>
        now <= ran ? 0 : schedule.Cron.GetOccurrences(ran, now, schedule.TimeZone, fromInclusive: false, toInclusive: true).Count();

    private static string Format(DateTimeOffset? time) => time?.ToString(TimeFormat) ?? "never";

    private static long Milliseconds(TimeSpan duration) => (long)duration.TotalMilliseconds;
}
