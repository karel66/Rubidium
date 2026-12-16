using Rubidium.Http;

namespace Rubidium.Scheduling;

/// <summary>
/// Starts one isolated <see cref="ScheduleRunner"/> loop per enabled schedule and stops them with the service. A
/// runner's internal error, or an error while stopping, is passed to <c>onFailure</c>; what that means for the process
/// (Startup stops the service with an error exit code) is the host's decision, not the scheduler's.
/// </summary>
public sealed class SchedulerService(
    ScheduleSet schedules,
    IActionInvoker invoker,
    TimeProvider timeProvider,
    ILoggerFactory loggerFactory,
    ILogger<SchedulerService> logger,
    Action<Exception> onFailure) : IHostedService, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<ScheduleRunner> _runners = [];

    internal IReadOnlyList<ScheduleRunner> Runners => _runners;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var runnerLogger = loggerFactory.CreateLogger<ScheduleRunner>();

        foreach (var schedule in schedules.Enabled)
        {
            var runner = new ScheduleRunner(schedule, invoker, timeProvider, runnerLogger,
                onFatal: onFailure);
            runner.Start(_stopping.Token);
            _runners.Add(runner);
        }

        logger.LogInformation("Rubidium started {Count} schedule(s); {Disabled} disabled.",
            schedules.Enabled.Count, schedules.DisabledCount);
        if (schedules.Enabled.Count == 0)
            logger.LogWarning("No schedule is enabled, so Rubidium will not call any URL. Add or enable a schedule in Rubidium:Schedules and restart the service.");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Signals every runner to stop (which also cancels requests in flight) and awaits all runner tasks together
    /// until the host's shutdown timeout cancels <paramref name="cancellationToken"/>. Never throws: an error here
    /// is logged and reported through <c>onFailure</c>, because by the time the host rethrew it the SCM would already have
    /// been told the service stopped cleanly.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Exception? error = null;
        try
        {
            // The token is cancelled even if a callback throws, so the runners still see the stop.
            await _stopping.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        try
        {
            // Wait for every runner to finish so none is still calling a URL while the host disposes its services.
            await Task.WhenAll(_runners.Select(r => r.Completion)).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            foreach (var runner in _runners.Where(r => r.IsRunning))
                logger.LogWarning("[{Schedule}] Schedule did not stop before the shutdown timeout.", runner.Schedule.Name);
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
            // Report first, so the exit code is recorded even if the log is unavailable; StopAsync must not throw.
            try
            {
                onFailure(error);
            }
            catch (Exception)
            {
            }
            try
            {
                logger.LogCritical(error, "Rubidium stopped because of an error while stopping the schedules.");
            }
            catch (Exception)
            {
            }
        }
    }

    public void Dispose() => _stopping.Dispose();
}
