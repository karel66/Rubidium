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

    private ScheduleRunner Start(string cron)
    {
        _runner = _h.Runner(Harness.Schedule(cron));
        _runner.Start(_stopping.Token);
        return _runner;
    }

    public void Dispose()
    {
        _stopping.Cancel();
        Assert.True(_runner?.Join(TimeSpan.FromSeconds(5)) ?? true, "The runner thread did not stop.");
        _stopping.Dispose();
    }

    private IEnumerable<LogEntry> Logs(LogLevel level) => _h.Log.Entries.Where(e => e.Level == level);

    [Fact]
    public void Calls_the_url_at_each_occurrence_on_its_own_thread()
    {
        Start("*/10 * * * * *");

        Assert.Equal(TimeSpan.FromSeconds(10), _h.RunnerClock.CompleteNextWait());
        var first = _h.Http.NextRequest();
        Assert.Equal(TimeSpan.FromSeconds(10), _h.RunnerClock.CompleteNextWait());
        var second = _h.Http.NextRequest();

        Assert.Equal(Harness.Start.AddSeconds(10), first.At);
        Assert.Equal(Harness.Start.AddSeconds(20), second.At);
        Assert.Equal(new Uri("http://app.local/job"), first.Url);
        Assert.Equal("Rubidium:job", first.ThreadName);
    }

    [Fact]
    public void Logs_start_and_each_result_with_the_next_run()
    {
        Start("*/10 * * * * *");
        _h.RunnerClock.CompleteNextWait();
        _h.RunnerClock.NextWait(); // result is logged before the next wait starts

        var info = Logs(LogLevel.Information).Select(e => e.Message).ToList();
        Assert.Contains("[job] Started: */10 * * * * * -> GET http://app.local/job, time zone UTC; next run 2026-12-08 12:00:10 +00:00", info);
        Assert.Contains("[job] GET http://app.local/job -> 200 in 0 ms; next run 2026-12-08 12:00:20 +00:00", info);
    }

    [Fact]
    public void Long_waits_are_sliced_and_follow_clock_changes()
    {
        Start("0 2 * * *"); // next run is 14 hours away

        Assert.Equal(ScheduleRunner.MaxWaitSlice, _h.RunnerClock.CompleteNextWait());
        Assert.Equal(ScheduleRunner.MaxWaitSlice, _h.RunnerClock.NextWait());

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

    [Fact]
    public void Unexpected_exceptions_do_not_end_the_thread()
    {
        var calls = 0;
        _h.Http.Respond = (_, _) => ++calls == 1 ? throw new InvalidOperationException("boom") : new HttpResponseMessage(HttpStatusCode.OK);
        var runner = Start("*/10 * * * * *");

        _h.RunnerClock.CompleteNextWait();
        _h.RunnerClock.CompleteNextWait();
        _h.RunnerClock.NextWait();

        Assert.True(runner.IsRunning);
        Assert.Equal(2, calls);
        Assert.Contains(Logs(LogLevel.Error), e => e.Exception?.Message == "boom" || e.Message.Contains("boom"));
    }

    [Fact]
    public void Stopping_wakes_a_waiting_thread()
    {
        var runner = Start("0 2 * * *");
        _h.RunnerClock.NextWait();

        _stopping.Cancel();

        Assert.True(runner.Join(TimeSpan.FromSeconds(5)));
        Assert.Empty(_h.Http.Requests);
        Assert.Contains(Logs(LogLevel.Information), e => e.Message == "[job] Stopped.");
    }

    [Fact]
    public void Stopping_cancels_a_request_in_flight()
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

        _stopping.Cancel();

        Assert.True(runner.Join(TimeSpan.FromSeconds(5)));
        Assert.Contains(Logs(LogLevel.Information), e => e.Message == "[job] Request cancelled because the service is stopping.");
    }

    [Fact]
    public void A_schedule_with_no_future_occurrence_ends_with_a_warning()
    {
        var runner = Start("0 0 30 2 *"); // 30 February never comes

        Assert.True(runner.Join(TimeSpan.FromSeconds(5)));
        Assert.Contains(Logs(LogLevel.Warning), e => e.Message.Contains("has no future occurrences"));
    }
}
