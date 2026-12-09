using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rubidium.Options;
using Rubidium.Scheduling;
using Rubidium.Tests.Support;

namespace Rubidium.Tests;

public class SchedulerServiceTests
{
    [Fact]
    public async Task Starts_a_thread_per_enabled_schedule_and_stops_them_all()
    {
        var h = new Harness();
        var options = Microsoft.Extensions.Options.Options.Create(new RubidiumOptions
        {
            DefaultTimeZone = "UTC",
            Schedules =
            [
                new() { Name = "a", Cron = "*/10 * * * * *", Url = "http://app.local/a" },
                new() { Name = "b", Cron = "*/10 * * * * *", Url = "http://app.local/b" },
                new() { Name = "off", Enabled = false },
            ],
        });
        using var loggers = LoggerFactory.Create(b => b.AddProvider(h.Log));
        using var service = new SchedulerService(options, h.Invoker, h.RunnerClock, h.Failure, loggers, NullLogger<SchedulerService>.Instance);
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);

        Assert.Equal(["a", "b"], service.Runners.Select(r => r.Schedule.Name));
        Assert.All(service.Runners, r => Assert.True(r.IsRunning));

        // Both runners wait for the same occurrence; letting it pass fires both, each on its own thread.
        Assert.Equal(TimeSpan.FromSeconds(10), h.RunnerClock.NextWait());
        Assert.Equal(TimeSpan.FromSeconds(10), h.RunnerClock.NextWait());
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        var requests = new[] { h.Http.NextRequest(), h.Http.NextRequest() };
        Assert.Equal(["Rubidium:a", "Rubidium:b"], requests.Select(r => r.ThreadName).Order());

        await service.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.All(service.Runners, r => Assert.False(r.IsRunning));
    }

    [Fact]
    public async Task Runs_idle_with_a_warning_when_no_schedule_is_enabled()
    {
        var h = new Harness();
        var options = Microsoft.Extensions.Options.Options.Create(new RubidiumOptions
        {
            Schedules = [new() { Name = "off", Enabled = false }],
        });
        using var loggers = LoggerFactory.Create(b => b.AddProvider(h.Log));
        using var service = new SchedulerService(options, h.Invoker, h.RunnerClock, h.Failure, loggers, loggers.CreateLogger<SchedulerService>());
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);

        Assert.Empty(service.Runners);
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Information && e.Message == "Rubidium started 0 schedule(s); 1 disabled.");
        Assert.Contains(h.Log.Entries, e => e.Level == LogLevel.Warning && e.Message.StartsWith("No schedule is enabled"));

        await service.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Contains(h.Log.Entries, e => e.Message == "Rubidium stopped.");
    }

    [Fact]
    public async Task An_unexpected_error_in_a_runner_thread_stops_the_service_with_an_error_code()
    {
        var h = new Harness();
        var options = Microsoft.Extensions.Options.Options.Create(new RubidiumOptions
        {
            DefaultTimeZone = "UTC",
            Schedules = [new() { Name = "a", Cron = "*/10 * * * * *", Url = "http://app.local/a" }],
        });
        // Fails outside the guarded run: the first log line of the thread throws.
        using var loggers = LoggerFactory.Create(b => b.AddProvider(new ThrowingLogger("Started:")));
        using var service = new SchedulerService(options, h.Invoker, h.RunnerClock, h.Failure, loggers, NullLogger<SchedulerService>.Instance);
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);

        Assert.True(h.AppLifetime.ApplicationStopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)), "The service was not stopped.");
        Assert.Equal(Hosting.ExitCodes.Error, h.Failure.ExitCode);
        Assert.Equal(Hosting.ExitCodes.Error, h.ServiceLifetime.ExitCode);
        await service.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(Assert.Single(service.Runners).IsRunning);
    }

    /// <summary>Throws for messages containing <paramref name="trigger"/>; records everything else.</summary>
    private sealed class ThrowingLogger(string trigger) : ILogger, ILoggerProvider
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.Contains(trigger))
                throw new InvalidOperationException("Logger failed.");
            lock (Entries)
                Entries.Add((logLevel, message));
        }

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
    }
}
