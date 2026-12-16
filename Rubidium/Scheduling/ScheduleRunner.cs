using Rubidium.Http;

namespace Rubidium.Scheduling;

/// <summary>
/// Runs one schedule on its own dedicated thread: wait for the next occurrence, call the action URL, repeat.
/// Because the loop is sequential, runs of the same schedule never overlap. If a run lasts past later
/// occurrences, those are skipped (logged as a warning), not caught up.
/// A failed call is retried every minute until it succeeds or the next scheduled run is due (a timed-out call
/// isn't retried); it never ends the schedule. Any other error ends the thread: it is logged as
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

    /// <summary>Wait between a failed call and its retry.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Extra room a retry must leave before the next run, beyond the schedule's timeout: the retry can
    /// start a little late and a timeout can arrive a little late.
    /// </summary>
    public static readonly TimeSpan RetryMargin = TimeSpan.FromSeconds(5);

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
        logger.LogInformation("[{Schedule}] Started: {Cron} -> GET {Url}, time zone {TimeZone}, timeout {Timeout} s; next run {Next}",
            schedule.Name, schedule.CronText, schedule.LogUrl, schedule.TimeZone.Id, schedule.Timeout.TotalSeconds, Format(next));

        while (next is not null && WaitUntil(next.Value, stopping))
        {
            next = RunOccurrence(next.Value, stopping);
            if (stopping.IsCancellationRequested)
                break;
        }

        if (next is null && !stopping.IsCancellationRequested)
            logger.LogWarning("[{Schedule}] Cron expression {Cron} has no future occurrences; the schedule has ended.",
                schedule.Name, schedule.CronText);
        else
            logger.LogInformation("[{Schedule}] Stopped.", schedule.Name);
    }

    /// <summary>
    /// Calls the URL for the occurrence due at <paramref name="ran"/>. A failed call is retried every
    /// <see cref="RetryInterval"/> until it succeeds, as long as the retry can finish (time out at the latest)
    /// before the next scheduled run, which otherwise takes over. A timed-out call isn't retried: the target may
    /// still be working on it. Returns the next occurrence; returns at once if the service is stopping.
    /// </summary>
    private DateTimeOffset? RunOccurrence(DateTimeOffset ran, CancellationToken stopping)
    {
        for (var attempt = 1; ; attempt++)
        {
            var attemptStarted = timeProvider.GetUtcNow();
            var attemptTimestamp = timeProvider.GetTimestamp(); // monotonic, for the duration
            InvocationResult? result = null;
            Exception? unexpected = null;
            try
            {
                result = invoker.Invoke(schedule.Url, schedule.Timeout, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                logger.LogInformation("[{Schedule}] Request cancelled because the service is stopping.", schedule.Name);
                return null;
            }
            catch (Exception ex)
            {
                // Not an HTTP failure (those come back as a result), but treated like one: log and retry.
                unexpected = ex;
            }

            var now = timeProvider.GetUtcNow();
            var next = NextAfter(ran, now);
            var duration = result?.Duration ?? timeProvider.GetElapsedTime(attemptTimestamp);
            var onAttempt = attempt > 1 ? $" on attempt {attempt}" : "";

            if (result is { IsSuccess: true })
            {
                logger.LogInformation("[{Schedule}] GET {Url} -> {Status} in {Duration} ms{OnAttempt}; next run {Next}",
                    schedule.Name, schedule.LogUrl, (int)result.StatusCode!, Milliseconds(duration), onAttempt, Format(next));
                WarnIfSkipped(ran, attemptStarted, duration, now);
                return next;
            }

            var error = unexpected is null ? result!.Error : $"Unexpected error: {unexpected.Message}";
            if (result is { TimedOut: true })
            {
                logger.LogError("[{Schedule}] GET {Url} failed after {Duration} ms{OnAttempt}: {Error}; not retried, as it may still be running; next run {Next}",
                    schedule.Name, schedule.LogUrl, Milliseconds(duration), onAttempt, error, Format(next));
                WarnIfSkipped(ran, attemptStarted, duration, now);
                return next;
            }

            // The retry must be over, even if it times out, before the next run is due.
            var retryAt = now + RetryInterval;
            if (next is null || retryAt + schedule.Timeout + RetryMargin <= next)
            {
                logger.LogError(unexpected, "[{Schedule}] GET {Url} failed after {Duration} ms{OnAttempt}: {Error}; retrying at {RetryAt}",
                    schedule.Name, schedule.LogUrl, Milliseconds(duration), onAttempt, error, Format(retryAt));
                if (!WaitUntil(retryAt, stopping))
                    return null;
                continue;
            }

            logger.LogError(unexpected, "[{Schedule}] GET {Url} failed after {Duration} ms{OnAttempt}: {Error}; next run {Next}",
                schedule.Name, schedule.LogUrl, Milliseconds(duration), onAttempt, error, Format(next));
            WarnIfSkipped(ran, attemptStarted, duration, now);
            return next;
        }
    }

    /// <summary>Warns if scheduled runs were missed while this occurrence ran (retries never wait past the next run).</summary>
    private void WarnIfSkipped(DateTimeOffset ran, DateTimeOffset attemptStarted, TimeSpan duration, DateTimeOffset now)
    {
        var skipped = CountSkipped(ran, now);
        if (skipped == 0)
            return;

        // The duration comes from a monotonic timer, so it only covers the call itself. If the call alone didn't
        // reach the following occurrence, the wall clock jumped (clock change, resume from sleep).
        if (CountSkipped(ran, attemptStarted + duration) > 0)
            logger.LogWarning("[{Schedule}] The run took {Duration} ms, so {Skipped} scheduled run(s) were skipped.",
                schedule.Name, Milliseconds(duration), skipped);
        else
            logger.LogWarning("[{Schedule}] The system clock moved forward (clock change or resume from sleep), so {Skipped} scheduled run(s) were skipped.",
                schedule.Name, skipped);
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
