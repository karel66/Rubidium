using System.Net;
using Microsoft.Extensions.Logging;
using Rubidium.Scheduling;
using Rubidium.Tests.Support;

namespace Rubidium.Tests;

public sealed class ScheduleRunnerTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly CancellationTokenSource _stopping = new();
    private ScheduleRunner? _runner;

    private ScheduleRunner Start(string cron, int timeoutSeconds = 30)
    {
        _runner = _h.Runner(Harness.Schedule(cron, timeoutSeconds: timeoutSeconds));
        _runner.Start(_stopping.Token);
        return _runner;
    }

    public void Dispose()
    {
        _stopping.Cancel();
        Assert.True(_runner?.Completion.Wait(TimeSpan.FromSeconds(5)) ?? true, "The runner did not stop.");
        _stopping.Dispose();
    }

    private IEnumerable<LogEntry> Logs(LogLevel level) => _h.Log.Entries.Where(e => e.Level == level);

    [Fact]
    public void Calls_the_url_at_each_occurrence()
    {
        Start("*/10 * * * * *");

        Assert.Equal(TimeSpan.FromSeconds(10), _h.RunnerClock.CompleteNextWait());
        var first = _h.Http.NextRequest();
        Assert.Equal(TimeSpan.FromSeconds(10), _h.RunnerClock.CompleteNextWait());
        var second = _h.Http.NextRequest();

        Assert.Equal(Harness.Start.AddSeconds(10), first.At);
        Assert.Equal(Harness.Start.AddSeconds(20), second.At);
        Assert.Equal(new Uri("http://app.local/job"), first.Url);
    }

    [Fact]
    public void Logs_start_and_each_result_with_the_next_run()
    {
        Start("*/10 * * * * *");
        _h.RunnerClock.CompleteNextWait();
        _h.RunnerClock.NextWait(); // result is logged before the next wait starts

        var info = Logs(LogLevel.Information).Select(e => e.Message).ToList();
        Assert.Contains("[job] Started: */10 * * * * * -> GET http://app.local/job, time zone UTC, timeout 30 s; next run 2026-12-08 12:00:10 +00:00", info);
        Assert.Contains("[job] GET http://app.local/job -> 200 in 0 ms; next run 2026-12-08 12:00:20 +00:00", info);
    }

    [Fact]
    public void Long_waits_are_sliced_and_follow_clock_changes()
    {
        Start("0 2 * * *"); // next run is 14 hours away

        Assert.Equal(Waiting.MaxSlice, _h.RunnerClock.CompleteNextWait());
        Assert.Equal(Waiting.MaxSlice, _h.RunnerClock.NextWait());

        // The system clock jumps to just before the run: the runner notices at the end of the current slice.
        _h.Clock.SetUtcNow(new DateTimeOffset(2026, 12, 9, 1, 59, 59, 500, TimeSpan.Zero));

        Assert.Equal(TimeSpan.FromMilliseconds(500), _h.RunnerClock.CompleteNextWait());
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero), _h.Http.NextRequest().At);
        Assert.Empty(_h.Http.Requests);
    }

    [Fact]
    public void Runs_that_overrun_skip_missed_occurrences()
    {
        _h.Http.Respond = (_, _) =>
        {
            _h.Clock.Advance(TimeSpan.FromSeconds(25)); // run at :10 ends at :35, so :20 and :30 are missed
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        Start("*/10 * * * * *");

        _h.RunnerClock.CompleteNextWait();
        Assert.Equal(TimeSpan.FromSeconds(5), _h.RunnerClock.NextWait()); // :35 -> :40, no catch-up

        Assert.Single(_h.Http.Requests);
        var warning = Assert.Single(Logs(LogLevel.Warning));
        Assert.Equal("[job] The run took 25000 ms, so 2 scheduled run(s) were skipped.", warning.Message);
    }

    [Fact]
    public void A_clock_stepped_back_after_a_run_does_not_repeat_that_run()
    {
        _h.Http.Respond = (_, _) =>
        {
            _h.RunnerClock.WallClockShift = TimeSpan.FromSeconds(-2); // run at :10, clock corrected back to :08
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        Start("*/10 * * * * *");

        _h.RunnerClock.CompleteNextWait();

        // Waits for :20 (12 s from :08), not for :10 again.
        Assert.Equal(TimeSpan.FromSeconds(12), _h.RunnerClock.NextWait());
        Assert.Single(_h.Http.Requests);
        Assert.Contains(Logs(LogLevel.Information), e => e.Message.EndsWith("next run 2026-12-08 12:00:20 +00:00"));
    }

    [Fact]
    public void A_clock_jump_forward_is_not_blamed_on_the_run()
    {
        _h.Http.Respond = (_, _) =>
        {
            _h.RunnerClock.WallClockShift = TimeSpan.FromSeconds(25); // e.g. resume from sleep; the run itself took 0 ms
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        Start("*/10 * * * * *");

        _h.RunnerClock.CompleteNextWait();
        Assert.Equal(TimeSpan.FromSeconds(5), _h.RunnerClock.NextWait());

        var warning = Assert.Single(Logs(LogLevel.Warning));
        Assert.Equal("[job] The system clock moved forward (clock change or resume from sleep), so 2 scheduled run(s) were skipped.", warning.Message);
    }

    [Fact]
    public void Log_lines_show_the_url_with_secrets_masked()
    {
        _runner = _h.Runner(Harness.Schedule("*/10 * * * * *") with { Url = new Uri("https://user:pw@app.local/run?apiKey=abc123&mode=full") });
        _runner.Start(_stopping.Token);

        _h.RunnerClock.CompleteNextWait();
        _h.RunnerClock.NextWait();

        Assert.Equal(new Uri("https://user:pw@app.local/run?apiKey=abc123&mode=full"), _h.Http.NextRequest().Url);
        Assert.All(_h.Log.Entries, e => Assert.DoesNotContain("abc123", e.Message));
        Assert.All(_h.Log.Entries, e => Assert.DoesNotContain("pw@", e.Message));
        Assert.Contains(Logs(LogLevel.Information), e => e.Message.StartsWith("[job] GET https://app.local/run?apiKey=***&mode=*** -> 200"));
    }

    [Fact]
    public void Failed_calls_are_logged_as_errors_and_the_schedule_continues()
    {
        _h.Http.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Start("*/10 * * * * *");

        _h.RunnerClock.CompleteNextWait();
        _h.RunnerClock.CompleteNextWait();
        _h.RunnerClock.NextWait();

        Assert.Equal(2, _h.Http.Requests.Count);
        Assert.All(Logs(LogLevel.Error), e => Assert.Contains("failed after 0 ms: HTTP 503 Service Unavailable", e.Message));
        Assert.Equal(2, Logs(LogLevel.Error).Count());
    }

    /// <summary>Lets the runner wait out the 5 minutes to 12:05:00 in its one-minute slices.</summary>
    private void WaitForFirstRunAtFivePast()
    {
        for (var i = 0; i < 5; i++)
            Assert.Equal(TimeSpan.FromMinutes(1), _h.RunnerClock.CompleteNextWait());
    }

    [Fact]
    public void A_failed_call_is_retried_every_minute_until_it_succeeds()
    {
        var calls = 0;
        _h.Http.Respond = (_, _) => ++calls <= 2
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK);
        Start("0 */5 * * * *"); // 12:05, 12:10, ...

        WaitForFirstRunAtFivePast();
        Assert.Equal(RetryPolicy.Interval, _h.RunnerClock.CompleteNextWait());
        Assert.Equal(RetryPolicy.Interval, _h.RunnerClock.CompleteNextWait());
        _h.RunnerClock.NextWait(); // succeeded: now waiting for 12:10

        Assert.Equal([Harness.Start.AddMinutes(5), Harness.Start.AddMinutes(6), Harness.Start.AddMinutes(7)],
            _h.Http.Requests.Select(r => r.At));
        Assert.Equal(
            [
                "[job] GET http://app.local/job failed after 0 ms: HTTP 503 Service Unavailable; retrying at 2026-12-08 12:06:00 +00:00",
                "[job] GET http://app.local/job failed after 0 ms on attempt 2: HTTP 503 Service Unavailable; retrying at 2026-12-08 12:07:00 +00:00",
            ],
            Logs(LogLevel.Error).Select(e => e.Message));
        Assert.Contains("[job] GET http://app.local/job -> 200 in 0 ms on attempt 3; next run 2026-12-08 12:10:00 +00:00",
            Logs(LogLevel.Information).Select(e => e.Message));
        Assert.Empty(Logs(LogLevel.Warning));
    }

    [Fact]
    public void Retries_stop_when_the_next_scheduled_run_is_due()
    {
        _h.Http.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Start("0 */5 * * * *");

        WaitForFirstRunAtFivePast();
        for (var retry = 0; retry < 4; retry++) // 12:06, 12:07, 12:08, 12:09
            Assert.Equal(RetryPolicy.Interval, _h.RunnerClock.CompleteNextWait());
        _h.RunnerClock.CompleteNextWait(); // 12:09 failed; a retry at 12:10 would meet the next run, so that takes over
        Assert.Equal(RetryPolicy.Interval, _h.RunnerClock.NextWait()); // the 12:10 run failed and waits to retry

        Assert.Equal(Enumerable.Range(5, 6).Select(m => Harness.Start.AddMinutes(m)), _h.Http.Requests.Select(r => r.At));
        var errors = Logs(LogLevel.Error).Select(e => e.Message).ToList();
        Assert.Equal("[job] GET http://app.local/job failed after 0 ms on attempt 5: HTTP 503 Service Unavailable; next run 2026-12-08 12:10:00 +00:00", errors[4]);
        Assert.Equal("[job] GET http://app.local/job failed after 0 ms: HTTP 503 Service Unavailable; retrying at 2026-12-08 12:11:00 +00:00", errors[5]);
        Assert.Empty(Logs(LogLevel.Warning));
    }

    [Fact]
    public void No_retry_starts_unless_it_can_finish_before_the_next_run()
    {
        _h.Http.Respond = (_, _) =>
        {
            // The call ends at 12:08:28 by the wall clock. A retry at 12:09:28 would time out at 12:09:58, before
            // 12:10, but without the 5-second margin, so it isn't made.
            _h.RunnerClock.WallClockShift = TimeSpan.FromSeconds(3 * 60 + 28);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };
        Start("0 */5 * * * *");

        WaitForFirstRunAtFivePast();
        _h.RunnerClock.NextWait(); // waiting for 12:10

        Assert.Single(_h.Http.Requests);
        Assert.Equal("[job] GET http://app.local/job failed after 0 ms: HTTP 503 Service Unavailable; next run 2026-12-08 12:10:00 +00:00",
            Assert.Single(Logs(LogLevel.Error)).Message);
    }

    [Fact]
    public void A_longer_timeout_leaves_room_for_fewer_retries()
    {
        _h.Http.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Start("0 */5 * * * *", timeoutSeconds: 120);

        WaitForFirstRunAtFivePast();
        Assert.Equal(RetryPolicy.Interval, _h.RunnerClock.CompleteNextWait()); // 12:06 + 2:05 is before 12:10
        Assert.Equal(RetryPolicy.Interval, _h.RunnerClock.CompleteNextWait()); // 12:07 + 2:05 too
        _h.RunnerClock.NextWait(); // 12:07 failed; a retry at 12:08 could run until 12:10:05, so it waits for 12:10

        Assert.Equal(3, _h.Http.Requests.Count);
        Assert.Equal("[job] GET http://app.local/job failed after 0 ms on attempt 3: HTTP 503 Service Unavailable; next run 2026-12-08 12:10:00 +00:00",
            Logs(LogLevel.Error).Last().Message);
    }

    [Fact]
    public void A_retry_is_made_when_it_leaves_exactly_the_margin()
    {
        _h.Http.Respond = (_, _) =>
        {
            // The call ends at 12:08:25 by the wall clock: a retry at 12:09:25 times out at 12:09:55 at the latest,
            // exactly 5 seconds before 12:10, so it is made.
            _h.RunnerClock.WallClockShift = TimeSpan.FromSeconds(3 * 60 + 25);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };
        Start("0 */5 * * * *");

        WaitForFirstRunAtFivePast();
        Assert.Equal(RetryPolicy.Interval, _h.RunnerClock.NextWait()); // waiting for the retry

        Assert.Equal("[job] GET http://app.local/job failed after 0 ms: HTTP 503 Service Unavailable; retrying at 2026-12-08 12:09:25 +00:00",
            Assert.Single(Logs(LogLevel.Error)).Message);
    }

    [Fact]
    public void A_timed_out_call_is_not_retried()
    {
        using var inFlight = new ManualResetEventSlim();
        _h.Http.Respond = (_, token) =>
        {
            inFlight.Set();
            token.WaitHandle.WaitOne();
            token.ThrowIfCancellationRequested();
            return null!;
        };
        Start("0 */5 * * * *");

        WaitForFirstRunAtFivePast();
        Assert.True(inFlight.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        _h.Clock.Advance(TimeSpan.FromSeconds(30));
        _h.RunnerClock.NextWait(); // waiting for 12:10, not for a retry

        Assert.Single(_h.Http.Requests);
        Assert.Equal("[job] GET http://app.local/job failed after 30000 ms: Timed out after 30 s; not retried, as it may still be running; next run 2026-12-08 12:10:00 +00:00",
            Assert.Single(Logs(LogLevel.Error)).Message);
    }

    [Fact]
    public void Each_schedule_uses_its_own_timeout()
    {
        using var inFlight = new ManualResetEventSlim();
        _h.Http.Respond = (_, token) =>
        {
            inFlight.Set();
            token.WaitHandle.WaitOne();
            token.ThrowIfCancellationRequested();
            return null!;
        };
        Start("0 */5 * * * *", timeoutSeconds: 15);

        WaitForFirstRunAtFivePast();
        Assert.True(inFlight.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        _h.Clock.Advance(TimeSpan.FromSeconds(15));
        _h.RunnerClock.NextWait();

        Assert.Contains("Timed out after 15 s", Assert.Single(Logs(LogLevel.Error)).Message);
    }

    [Fact]
    public void An_unexpected_exception_from_the_invoker_is_logged_and_retried_without_stopping_the_service()
    {
        Exception? fatal = null;
        var calls = 0;
        _h.Http.Respond = (_, _) => ++calls == 1
            ? throw new InvalidOperationException("boom")
            : new HttpResponseMessage(HttpStatusCode.OK);
        _runner = _h.Runner(Harness.Schedule("0 */5 * * * *"), onFatal: ex => fatal = ex);
        _runner.Start(_stopping.Token);

        WaitForFirstRunAtFivePast();
        Assert.Equal(RetryPolicy.Interval, _h.RunnerClock.CompleteNextWait());
        _h.RunnerClock.NextWait(); // succeeded: now waiting for 12:10

        Assert.Equal(2, _h.Http.Requests.Count);
        var error = Assert.Single(Logs(LogLevel.Error));
        Assert.Equal("[job] GET http://app.local/job failed after 0 ms: Unexpected error: boom; retrying at 2026-12-08 12:06:00 +00:00",
            error.Message);
        Assert.Equal("boom", error.Exception?.Message);
        Assert.Null(fatal);
        Assert.True(_runner.IsRunning);
    }

    [Fact]
    public async Task An_internal_error_ends_the_runner_and_calls_onFatal()
    {
        Exception? fatal = null;
        _runner = new ScheduleRunner(Harness.Schedule("*/10 * * * * *"), _h.Invoker, new BrokenClock(), _h.Log,
            onFatal: ex => fatal = ex);
        _runner.Start(_stopping.Token);

        await _runner.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(_runner.IsRunning);
        Assert.Equal(BrokenClock.Message, Assert.IsType<InvalidOperationException>(fatal).Message);
        var critical = Assert.Single(Logs(LogLevel.Critical));
        Assert.Equal(BrokenClock.Message, critical.Exception?.Message);
        Assert.Equal("[job] Stopped because of an unexpected error; stopping the service.", critical.Message);
    }

    [Fact]
    public async Task onFatal_is_called_even_when_logging_the_error_fails()
    {
        Exception? fatal = null;
        _runner = new ScheduleRunner(Harness.Schedule("*/10 * * * * *"), _h.Invoker, new BrokenClock(), new ThrowingLogger(),
            onFatal: ex => fatal = ex);
        _runner.Start(_stopping.Token);

        await _runner.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.IsType<InvalidOperationException>(fatal);
    }

    [Fact]
    public async Task Stopping_ends_a_retry_wait()
    {
        _h.Http.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var runner = Start("0 */5 * * * *");
        WaitForFirstRunAtFivePast();
        Assert.Equal(RetryPolicy.Interval, _h.RunnerClock.NextWait());

        await _stopping.CancelAsync();

        await runner.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Single(_h.Http.Requests);
        Assert.Contains(Logs(LogLevel.Information), e => e.Message == "[job] Stopped.");
    }

    [Fact]
    public async Task Stopping_wakes_a_waiting_thread()
    {
        var runner = Start("0 2 * * *");
        _h.RunnerClock.NextWait();

        await _stopping.CancelAsync();

        await runner.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Empty(_h.Http.Requests);
        Assert.Contains(Logs(LogLevel.Information), e => e.Message == "[job] Stopped.");
    }

    [Fact]
    public async Task Stopping_cancels_a_request_in_flight()
    {
        using var inFlight = new ManualResetEventSlim();
        _h.Http.Respond = (_, token) =>
        {
            inFlight.Set();
            token.WaitHandle.WaitOne();
            token.ThrowIfCancellationRequested();
            return null!;
        };
        var runner = Start("*/10 * * * * *");
        _h.RunnerClock.CompleteNextWait();
        Assert.True(inFlight.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        await _stopping.CancelAsync();

        await runner.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains(Logs(LogLevel.Information), e => e.Message == "[job] Request cancelled because the service is stopping.");
    }

    [Fact]
    public async Task A_schedule_with_no_future_occurrence_ends_with_a_warning()
    {
        var runner = Start("0 0 30 2 *"); // 30 February never comes

        await runner.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains(Logs(LogLevel.Warning), e => e.Message.Contains("has no future occurrences"));
    }
}
