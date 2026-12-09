using Microsoft.Extensions.Options;
using Rubidium.Hosting;
using Rubidium.Http;
using Rubidium.Options;

namespace Rubidium.Scheduling;

/// <summary>
/// Starts one <see cref="ScheduleRunner"/> thread per enabled schedule and stops them with the service. If a runner
/// thread fails unexpectedly, the whole service stops with <see cref="ExitCodes.Error"/>.
/// </summary>
public sealed class SchedulerService(
    IOptions<RubidiumOptions> options,
    ActionInvoker invoker,
    TimeProvider timeProvider,
    ServiceFailure failure,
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
            var runner = new ScheduleRunner(schedule, invoker, timeProvider, runnerLogger,
                onFatal: _ => failure.StopService(ExitCodes.Error));
            runner.Start(_stopping.Token);
            _runners.Add(runner);
        }

        logger.LogInformation("Rubidium started {Count} schedule(s); {Disabled} disabled.",
            schedules.Count, options.Value.Schedules.Count - schedules.Count);
        if (schedules.Count == 0)
            logger.LogWarning("No schedule is enabled, so Rubidium will not call any URL. Add or enable a schedule in Rubidium:Schedules and restart the service.");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Signals every runner to stop (which also cancels requests in flight) and waits for the threads to end,
    /// until the host's shutdown timeout cancels <paramref name="cancellationToken"/>. Never throws: an error here
    /// is logged and recorded as the exit code, because by the time the host rethrew it the SCM would already have
    /// been told the service stopped cleanly.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Exception? error = null;
        try
        {
            // The token is cancelled even if a callback throws, so the runners still see the stop.
            await _stopping.CancelAsync();
        }
        catch (Exception ex)
        {
            error = ex;
        }

        try
        {
            // Always wait for the threads, so none is still calling a URL while the host disposes its services.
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
        }
        catch (Exception ex)
        {
            error ??= ex;
        }

        if (error is null)
        {
            logger.LogInformation("Rubidium stopped.");
        }
        else
        {
            failure.SetExitCode(ExitCodes.Error);
            logger.LogCritical(error, "Rubidium stopped because of an error while stopping the schedules.");
        }
    }

    public void Dispose() => _stopping.Dispose();
}
