using Rubidium.Http;

namespace Rubidium.Scheduling;

/// <summary>
/// Runs one schedule in its own isolated async loop: wait for the next occurrence, call the action URL, repeat.
/// Because the loop is sequential, runs of the same schedule never overlap. If a run lasts past later
/// occurrences, those are skipped (logged as a warning), not caught up.
/// A failed call is retried as <see cref="RetryPolicy"/> says; it never ends the schedule, even when the invoker throws
/// something unexpected (logged with its stack trace, then retried like any failure). Only an error in the runner's own
/// code ends the loop: it is logged as Critical and reported through <c>onFatal</c> to stop the service.
/// </summary>
public sealed class ScheduleRunner(
    Schedule schedule, IActionInvoker invoker, TimeProvider timeProvider, ILogger logger, Action<Exception>? onFatal = null)
{
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss zzz";

    private Task? _task;

    public Schedule Schedule => schedule;

    public Task Completion => _task ?? Task.CompletedTask;

    public bool IsRunning => _task is { IsCompleted: false };

    public void Start(CancellationToken stopping)
    {
        if (_task is not null)
            throw new InvalidOperationException($"Schedule '{schedule.Name}' is already started.");

        _task = Task.Run(() => RunGuardedAsync(stopping), CancellationToken.None);
    }

    /// <summary>Nothing escapes the background task unobserved: unexpected bugs log Critical and stop the service.</summary>
    private async Task RunGuardedAsync(CancellationToken stopping)
    {
        try
        {
            await RunAsync(stopping).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                logger.LogCritical(ex, "[{Schedule}] Stopped because of an unexpected error; stopping the service.", schedule.Name);
            }
            catch (Exception)
            {
                // The log is unavailable too; stopping the service still matters more.
            }
            try
            {
                onFatal?.Invoke(ex);
            }
            catch (Exception)
            {
                // The stop request failed too; there is nothing left to try.
            }
        }
    }

    private async Task RunAsync(CancellationToken stopping)
    {
        var next = schedule.GetNextOccurrence(timeProvider.GetUtcNow());
        logger.LogInformation("[{Schedule}] Started: {Cron} -> GET {Url}, time zone {TimeZone}, timeout {Timeout} s; next run {Next}",
            schedule.Name, schedule.CronText, schedule.LogUrl, schedule.TimeZone.Id, schedule.Timeout.TotalSeconds, Format(next));

        while (next is not null && await Waiting.UntilAsync(timeProvider, next.Value, stopping).ConfigureAwait(false))
        {
            next = await RunOccurrenceAsync(next.Value, stopping).ConfigureAwait(false);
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
    /// Calls the URL for the occurrence due at <paramref name="ran"/>, with retries as <see cref="RetryPolicy"/> says.
    /// Returns the next occurrence; returns at once if the service is stopping.
    /// </summary>
    private async Task<DateTimeOffset?> RunOccurrenceAsync(DateTimeOffset ran, CancellationToken stopping)
    {
        for (var attempt = 1; ; attempt++)
        {
            var attemptStarted = timeProvider.GetUtcNow();
            var attemptTimestamp = timeProvider.GetTimestamp(); // monotonic, for the duration
            InvocationResult result;
            Exception? unexpected = null;
            try
            {
                result = await invoker.InvokeAsync(schedule.Url, schedule.Timeout, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                logger.LogInformation("[{Schedule}] Request cancelled because the service is stopping.", schedule.Name);
                return null;
            }
            catch (Exception ex)
            {
                // Not an HTTP failure (those come back as a result), but treated like one: log it and retry. One
                // schedule's odd error must not stop the others.
                unexpected = ex;
                result = new InvocationResult(false, null, timeProvider.GetElapsedTime(attemptTimestamp),
                    $"Unexpected error: {ex.Message}");
            }

            var now = timeProvider.GetUtcNow();
            var next = NextAfter(ran, now);
            var duration = result.Duration;
            var onAttempt = attempt > 1 ? $" on attempt {attempt}" : "";

            if (result.IsSuccess)
            {
                logger.LogInformation("[{Schedule}] GET {Url} -> {Status} in {Duration} ms{OnAttempt}; next run {Next}",
                    schedule.Name, schedule.LogUrl, (int)result.StatusCode!, Milliseconds(duration), onAttempt, Format(next));
                WarnIfSkipped(ran, attemptStarted, duration, now);
                return next;
            }

            if (RetryPolicy.RetryAt(result, now, next, schedule.Timeout) is { } retryAt)
            {
                LogFailure(unexpected, duration, onAttempt, result.Error, "retrying at " + Format(retryAt));
                if (!await Waiting.UntilAsync(timeProvider, retryAt, stopping).ConfigureAwait(false))
                    return null;
                continue;
            }

            LogFailure(unexpected, duration, onAttempt, result.Error,
                (result.TimedOut ? "not retried, as it may still be running; " : "") + "next run " + Format(next));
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

    /// <summary>One line for every failed attempt; <paramref name="then"/> says what happens next.</summary>
    private void LogFailure(Exception? unexpected, TimeSpan duration, string onAttempt, string? error, string then) =>
        logger.LogError(unexpected, "[{Schedule}] GET {Url} failed after {Duration} ms{OnAttempt}: {Error}; {Then}",
            schedule.Name, schedule.LogUrl, Milliseconds(duration), onAttempt, error, then);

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
