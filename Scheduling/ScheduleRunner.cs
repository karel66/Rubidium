using Rubidium.Http;

namespace Rubidium.Scheduling;

/// <summary>
/// Runs one schedule on its own dedicated thread: wait for the next occurrence, call the action URL, repeat.
/// Because the loop is sequential, runs of the same schedule never overlap. If a run lasts past later
/// occurrences, those are skipped (logged as a warning), not caught up.
/// </summary>
public sealed class ScheduleRunner(Schedule schedule, ActionInvoker invoker, TimeProvider timeProvider, ILogger logger)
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

        _thread = new Thread(() => Run(stopping))
        {
            Name = $"Rubidium:{schedule.Name}",
            IsBackground = true, // never keeps the process alive on its own
        };
        _thread.Start();
    }

    /// <summary>Waits for the thread to end; true if it ended (or never started) within <paramref name="timeout"/>.</summary>
    public bool Join(TimeSpan timeout) => _thread?.Join(timeout) ?? true;

    private void Run(CancellationToken stopping)
    {
        var next = schedule.GetNextOccurrence(timeProvider.GetUtcNow());
        logger.LogInformation("[{Schedule}] Started: {Cron} -> GET {Url}, time zone {TimeZone}; next run {Next}",
            schedule.Name, schedule.CronText, schedule.Url.AbsoluteUri, schedule.TimeZone.Id, Format(next));

        while (next is not null && WaitUntil(next.Value, stopping))
        {
            try
            {
                var result = invoker.Invoke(schedule, stopping);

                var now = timeProvider.GetUtcNow();
                var skipped = CountSkipped(next.Value, now);
                next = schedule.GetNextOccurrence(now);

                if (result.IsSuccess)
                    logger.LogInformation("[{Schedule}] GET {Url} -> {Status} in {Duration} ms; next run {Next}",
                        schedule.Name, schedule.Url.AbsoluteUri, (int)result.StatusCode!, Milliseconds(result.Duration), Format(next));
                else
                    logger.LogError("[{Schedule}] GET {Url} failed after {Duration} ms: {Error}; next run {Next}",
                        schedule.Name, schedule.Url.AbsoluteUri, Milliseconds(result.Duration), result.Error, Format(next));

                if (skipped > 0)
                    logger.LogWarning("[{Schedule}] The run took {Duration} ms, so {Skipped} scheduled run(s) were skipped.",
                        schedule.Name, Milliseconds(result.Duration), skipped);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                logger.LogInformation("[{Schedule}] Request cancelled because the service is stopping.", schedule.Name);
                break;
            }
            catch (Exception ex)
            {
                // An exception escaping a raw thread would crash the whole service, so log it and keep going.
                next = schedule.GetNextOccurrence(timeProvider.GetUtcNow());
                logger.LogError(ex, "[{Schedule}] Unexpected error calling {Url}; next run {Next}",
                    schedule.Name, schedule.Url.AbsoluteUri, Format(next));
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

    /// <summary>Occurrences after the one just run, up to and including <paramref name="now"/>.</summary>
    private int CountSkipped(DateTimeOffset ran, DateTimeOffset now) =>
        now <= ran ? 0 : schedule.Cron.GetOccurrences(ran, now, schedule.TimeZone, fromInclusive: false, toInclusive: true).Count();

    private static string Format(DateTimeOffset? time) => time?.ToString(TimeFormat) ?? "never";

    private static long Milliseconds(TimeSpan duration) => (long)duration.TotalMilliseconds;
}
