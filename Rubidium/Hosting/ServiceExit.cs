using System.Diagnostics;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;

namespace Rubidium.Hosting;

/// <summary>
/// Win32 error codes Rubidium exits with. As a service, the SCM records the code when the service stops
/// (System event log, Service Control Manager event 7023).
/// </summary>
public static class ExitCodes
{
    public const int Success = 0;

    /// <summary>ERROR_INVALID_DATA, "The data is invalid.": appsettings.json is malformed or a setting is wrong.</summary>
    public const int InvalidConfiguration = 13;

    /// <summary>ERROR_EXCEPTION_IN_SERVICE: any other error at startup or while running.</summary>
    public const int Error = 1064;

    public static int For(Exception ex) =>
        ex is OptionsValidationException or InvalidConfigurationException or InvalidDataException ? InvalidConfiguration : Error;
}

/// <summary>
/// Ends the process without crashing when startup fails. An unhandled exception would kill the process while the
/// SCM still sees the service as running: Windows then records a crash (.NET Runtime and Application Error events,
/// a Windows Error Reporting dump) and the service's failure actions restart it, only to fail again. Instead the
/// service reports Stopped with an error code, which is a normal stop for the SCM and doesn't trigger restarts.
/// </summary>
public static class ServiceExit
{
    /// <summary>
    /// Stops a host whose start failed (or that failed while running) and, as a service, has the SCM record the
    /// exit code. If a failure was already recorded (for example a schedule thread failed first), that code is
    /// kept; otherwise <paramref name="exitCode"/>. Returns the code for the process.
    /// </summary>
    public static int StopHost(IHost host, int exitCode)
    {
        // The Rubidium host registers an IServiceFailure; the empty fallback host from WithoutHost doesn't.
        var failure = host.Services.GetService<IServiceFailure>() ?? new ServiceFailure(
            host.Services.GetRequiredService<IHostLifetime>(), host.Services.GetRequiredService<IHostApplicationLifetime>());
        failure.SetExitCode(exitCode);
        try
        {
            // Host.StopAsync ends with the lifetime's StopAsync, which reports Stopped to the SCM.
            host.StopAsync().GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // The cause has been logged already; stopping is best effort.
        }
        return failure.ExitCode;
    }

    /// <summary>
    /// For failures before the real host exists (unreadable appsettings.json, no log file). As a service, starts an
    /// empty host only to connect to the SCM and report Stopped with <paramref name="exitCode"/>; otherwise does
    /// nothing. Returns the exit code for the process.
    /// </summary>
    public static int WithoutHost(int exitCode)
    {
        if (!WindowsServiceHelpers.IsWindowsService())
            return exitCode;

        // No defaults: the configuration files may be what failed.
        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddWindowsService();
        builder.Logging.ClearProviders();
        using var host = builder.Build();
        try
        {
            host.Start();
        }
        catch (Exception)
        {
            return exitCode;
        }
        return StopHost(host, exitCode);
    }

    /// <summary>There is no log file yet, so report to the console, or as a service to the Application event log.</summary>
    public static void ReportWithoutLogFile(Exception ex)
    {
        var detail = ex.InnerException is { } inner && !ex.Message.Contains(inner.Message) ? " " + inner.Message : "";
        var message = $"Rubidium did not start: {ex.Message}{detail}";
        Console.Error.WriteLine(message);
        if (WindowsServiceHelpers.IsWindowsService())
            WriteToEventLog(message + System.Environment.NewLine + System.Environment.NewLine + ex);
    }

    /// <summary>
    /// Writes to the Application event log, for errors that happen before there is a log file. Uses the
    /// ".NET Runtime" source, which exists on every machine with .NET, because registering a source of our own
    /// needs administrator rights. Best effort: failures are ignored.
    /// </summary>
    public static void WriteToEventLog(string message)
    {
        try
        {
            EventLog.WriteEntry(".NET Runtime", message, EventLogEntryType.Error, 1000);
        }
        catch (Exception)
        {
            // Nowhere left to report it; the SCM still records the exit code.
        }
    }
}
