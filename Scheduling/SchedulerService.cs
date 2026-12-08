using Microsoft.Extensions.Options;
using Rubidium.Http;
using Rubidium.Options;

namespace Rubidium.Scheduling;

/// <summary>Starts one <see cref="ScheduleRunner"/> thread per enabled schedule and stops them with the service.</summary>
public sealed class SchedulerService(
    IOptions<RubidiumOptions> options,
    ActionInvoker invoker,
    TimeProvider timeProvider,
    ILoggerFactory loggerFactory,
    ILogger<SchedulerService> logger) : IHostedService, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<ScheduleRunner> _runners = [];

    internal IReadOnlyList<ScheduleRunner> Runners => _runners;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var schedules = ScheduleParser.ParseEnabled(options.Value);
        var runnerLogger = loggerFactory.CreateLogger<ScheduleRunner>();

        foreach (var schedule in schedules)
        {
            var runner = new ScheduleRunner(schedule, invoker, timeProvider, runnerLogger);
            runner.Start(_stopping.Token);
            _runners.Add(runner);
        }

        logger.LogInformation("Rubidium started {Count} schedule(s); {Disabled} disabled.",
            schedules.Count, options.Value.Schedules.Count - schedules.Count);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Signals every runner to stop (which also cancels requests in flight) and waits for the threads to end,
    /// until the host's shutdown timeout cancels <paramref name="cancellationToken"/>.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();

        await Task.Run(() =>
        {
            foreach (var runner in _runners)
            {
                while (!runner.Join(TimeSpan.FromMilliseconds(100)))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        logger.LogWarning("[{Schedule}] Thread did not stop before the shutdown timeout.", runner.Schedule.Name);
                        break;
                    }
                }
            }
        }, CancellationToken.None);

        logger.LogInformation("Rubidium stopped.");
    }

    public void Dispose() => _stopping.Dispose();
}
