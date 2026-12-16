using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rubidium.Http;
using Rubidium.Scheduling;
using Rubidium.Tests.Support;

namespace Rubidium.Tests;

public class SchedulerServiceTests
{
    [Fact]
    public async Task Runs_schedules_independently_so_a_slow_schedule_never_delays_another()
    {
        var ct = TestContext.Current.CancellationToken;
        var h = new Harness();
        using var aInFlight = new ManualResetEventSlim();
        h.Http.Respond = (req, token) =>
        {
            if (req.RequestUri!.AbsolutePath == "/a")
            {
                aInFlight.Set();
                token.WaitHandle.WaitOne();
                token.ThrowIfCancellationRequested();
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        var schedules = new ScheduleSet([Harness.Schedule("*/10 * * * * *", "a"), Harness.Schedule("*/10 * * * * *", "b")], DisabledCount: 1);
        using var loggers = LoggerFactory.Create(b => b.AddProvider(h.Log));
        using var service = new SchedulerService(schedules, h.Invoker, h.RunnerClock, loggers, NullLogger<SchedulerService>.Instance, h.Failures.Report);

        await service.StartAsync(ct);

        Assert.Equal(["a", "b"], service.Runners.Select(r => r.Schedule.Name));
        Assert.All(service.Runners, r => Assert.True(r.IsRunning));

        // First occurrence at :10 fires both; "a" stays in flight while "b" finishes and waits for :20.
        Assert.Equal(TimeSpan.FromSeconds(10), h.RunnerClock.NextWait());
        Assert.Equal(TimeSpan.FromSeconds(10), h.RunnerClock.NextWait());
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        _ = h.Http.NextRequest();
        _ = h.Http.NextRequest();
        Assert.True(aInFlight.Wait(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(TimeSpan.FromSeconds(10), h.RunnerClock.NextWait()); // "b" is already waiting for :20

        // Advancing another 10 s fires "b" a second time even though "a" is still blocked on its first call.
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal("/b", h.Http.NextRequest().Url.AbsolutePath);

        await service.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.All(service.Runners, r => Assert.False(r.IsRunning));
    }

    [Fact]
    public async Task Runs_idle_with_a_warning_when_no_schedule_is_enabled()
    {
        var h = new Harness();
        var schedules = new ScheduleSet([], DisabledCount: 1);
        using var loggers = LoggerFactory.Create(b => b.AddProvider(h.Log));
        using var service = new SchedulerService(schedules, h.Invoker, h.RunnerClock, loggers, loggers.CreateLogger<SchedulerService>(), h.Failures.Report);
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);

        Assert.Empty(service.Runners);
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Information && e.Message == "Rubidium started 0 schedule(s); 1 disabled.");
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Warning && e.Message.StartsWith("No schedule is enabled"));

        await service.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Contains(h.Log.Entries, e => e.Message == "Rubidium stopped.");
    }

    [Fact]
    public async Task An_unexpected_error_in_a_runner_is_reported_through_onFailure()
    {
        var h = new Harness();
        var schedules = new ScheduleSet([Harness.Schedule("*/10 * * * * *", "a")], DisabledCount: 0);
        using var loggers = LoggerFactory.Create(b => b.AddProvider(h.Log));
        using var service = new SchedulerService(schedules, h.Invoker, new BrokenClock(), loggers, NullLogger<SchedulerService>.Instance, h.Failures.Report);
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);

        Assert.True(h.Failures.Reported.Wait(TimeSpan.FromSeconds(5), ct), "No failure was reported.");
        Assert.Equal(BrokenClock.Message, Assert.Single(h.Failures.Errors).Message);
        await service.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(Assert.Single(service.Runners).IsRunning);
    }

    [Fact]
    public async Task StopAsync_returns_promptly_at_shutdown_timeout_and_warns_for_every_stuck_schedule()
    {
        var ct = TestContext.Current.CancellationToken;
        var h = new Harness();
        var stuck = new StuckInvoker(expectedCalls: 2);
        var schedules = new ScheduleSet([Harness.Schedule("*/10 * * * * *", "a"), Harness.Schedule("*/10 * * * * *", "b")], DisabledCount: 0);
        using var loggers = LoggerFactory.Create(b => b.AddProvider(h.Log));
        using var service = new SchedulerService(schedules, stuck, h.RunnerClock, loggers, loggers.CreateLogger<SchedulerService>(), h.Failures.Report);

        await service.StartAsync(ct);
        Assert.Equal(TimeSpan.FromSeconds(10), h.RunnerClock.NextWait());
        Assert.Equal(TimeSpan.FromSeconds(10), h.RunnerClock.NextWait());
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await stuck.AllEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        using var shutdownTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var sw = Stopwatch.StartNew();
        await service.StopAsync(shutdownTimeout.Token);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(500), $"StopAsync took {sw.ElapsedTotalMilliseconds()} ms.");
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Warning && e.Message == "[a] Schedule did not stop before the shutdown timeout.");
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Warning && e.Message == "[b] Schedule did not stop before the shutdown timeout.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_error_while_stopping_is_reported_through_onFailure_even_if_logging_it_fails(bool loggingFails)
    {
        var ct = TestContext.Current.CancellationToken;
        var h = new Harness();
        var invoker = new BreaksOnStopInvoker();
        var schedules = new ScheduleSet([Harness.Schedule("*/10 * * * * *", "a")], DisabledCount: 0);
        using var loggers = LoggerFactory.Create(b => b.AddProvider(h.Log));
        ILogger<SchedulerService> logger = loggingFails ? new CriticalThrowingLogger() : loggers.CreateLogger<SchedulerService>();
        using var service = new SchedulerService(schedules, invoker, h.RunnerClock, loggers, logger, h.Failures.Report);

        await service.StartAsync(ct);
        Assert.Equal(TimeSpan.FromSeconds(10), h.RunnerClock.NextWait());
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await invoker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await service.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct); // must not throw

        var error = Assert.Single(h.Failures.Errors);
        Assert.Contains(BreaksOnStopInvoker.Message, error.ToString());
    }

    private sealed class BreaksOnStopInvoker : IActionInvoker
    {
        public const string Message = "Stopping broke.";

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<InvocationResult> InvokeAsync(Uri url, TimeSpan timeout, CancellationToken stopping)
        {
            stopping.Register(() => throw new InvalidOperationException(Message));
            Entered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, stopping);
            throw new UnreachableException();
        }
    }

    private sealed class CriticalThrowingLogger : ILogger<SchedulerService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Critical)
                throw new IOException("The log is unavailable.");
        }
    }

    private sealed class StuckInvoker(int expectedCalls) : IActionInvoker
    {
        private int _entered;
        private readonly TaskCompletionSource<InvocationResult> _never = new();

        public TaskCompletionSource AllEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<InvocationResult> InvokeAsync(Uri url, TimeSpan timeout, CancellationToken stopping)
        {
            if (Interlocked.Increment(ref _entered) == expectedCalls)
                AllEntered.TrySetResult();
            return _never.Task; // ignores cancellation to simulate a hung handler
        }
    }
}

file static class StopwatchExtensions
{
    public static long ElapsedTotalMilliseconds(this Stopwatch sw) => (long)sw.Elapsed.TotalMilliseconds;
}
