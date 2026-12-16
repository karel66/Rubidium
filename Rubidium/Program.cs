using Microsoft.Extensions.Options;
using Rubidium.Hosting;
using Rubidium.Logging;

namespace Rubidium;

/// <summary>
/// Entry point. Runs as a Windows service when started by the SCM, as a console app otherwise.
/// Errors never crash the process: they are logged, the service reports Stopped to the SCM with an error code
/// (see ExitCodes), and the process exits with that code. See ServiceExit for why.
/// </summary>
public static class Program
{
    public const string ServiceName = "Rubidium";

    public static int Main(string[] args)
    {
        IHost host;
        FileLog? fileLog = null;
        try
        {
            // Reads appsettings.json, starts the log file and registers the services (Startup.ConfigureServices).
            host = CreateHostBuilder(args, fileLogCreated: created => fileLog = created).Build();
        }
        catch (Exception ex)
        {
            return ReportBuildFailure(ex, fileLog);
        }

        using (host) // disposing the host disposes Serilog and flushes the last lines to the file
        {
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(ServiceName);
            var hostFileLog = host.Services.GetRequiredService<FileLog>();

            // Last resort for an exception on a thread Rubidium doesn't guard: the process can't be saved, but the
            // reason gets into the log file before it ends.
            void OnUnhandledException(object sender, UnhandledExceptionEventArgs e) =>
                ReportCrash(logger, hostFileLog, e.ExceptionObject as Exception);

            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            try
            {
                ServerSettings.LogWhereFrom(host, logger);

                try
                {
                    host.Start();
                }
                catch (OptionsValidationException ex)
                {
                    // The host has already logged this exception with its stack trace; here just list what to fix.
                    logger.LogCritical("Rubidium did not start because the configuration is invalid:{Errors}",
                        string.Concat(ex.Failures.Select(f => System.Environment.NewLine + "  - " + f)));
                    return ServiceExit.StopHost(host, ExitCodes.InvalidConfiguration);
                }
                catch (InvalidConfigurationException ex)
                {
                    logger.LogCritical("Rubidium did not start because the configuration is invalid: {Message}", ex.Message);
                    return ServiceExit.StopHost(host, ExitCodes.InvalidConfiguration);
                }
                catch (Exception ex)
                {
                    logger.LogCritical(ex, "Rubidium did not start because of an error.");
                    return ServiceExit.StopHost(host, ExitCodes.Error);
                }

                try
                {
                    host.WaitForShutdown();
                    // Non-zero if a schedule failed unexpectedly or stopping went wrong; the SCM got the same code.
                    return host.Services.GetRequiredService<IServiceFailure>().ExitCode;
                }
                catch (Exception ex)
                {
                    logger.LogCritical(ex, "Rubidium stopped because of an error.");
                    return ServiceExit.StopHost(host, ExitCodes.Error);
                }
            }
            finally
            {
                AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
            }
        }
    }

    /// <summary>
    /// Reports an error from building the host. If the log file had already started, the error goes there (and the
    /// file is closed, since no host owns it); otherwise to the console or Event Log. Returns the exit code.
    /// </summary>
    internal static int ReportBuildFailure(Exception ex, FileLog? fileLog)
    {
        if (fileLog is null)
        {
            // appsettings.json is malformed, the log settings are wrong or the log folder can't be written.
            ServiceExit.ReportWithoutLogFile(ex);
        }
        else
        {
            using (fileLog)
                fileLog.Fatal(ex, "Rubidium did not start because of an error.");
        }
        return ServiceExit.WithoutHost(ExitCodes.For(ex));
    }

    /// <summary>
    /// Writes an unhandled exception to the log file and flushes it. Only the file logger is closed: disposing the
    /// whole host here, on the crashing thread while the schedules may still run, could throw or hang.
    /// </summary>
    internal static void ReportCrash(ILogger logger, FileLog fileLog, Exception? ex)
    {
        try
        {
            logger.LogCritical(ex, "Rubidium crashed because of an unexpected error.");
        }
        catch (Exception)
        {
            // Nothing more can be done while the process is ending.
        }
        finally
        {
            fileLog.Dispose(); // flushes the last lines
        }
    }

    /// <summary>
    /// Creates the host: default configuration (appsettings.json, the optional server settings file, environment
    /// variables, command line), Windows service support, and the services from <see cref="Startup"/>.
    /// </summary>
    /// <param name="args">Command-line arguments; they override every settings file.</param>
    /// <param name="baseDirectory">Folder a relative log directory is resolved against; defaults to the exe's folder.</param>
    /// <param name="fileLogCreated">Receives the log file as soon as it exists, so a later Build error can be logged.</param>
    public static IHostBuilder CreateHostBuilder(string[] args, string? baseDirectory = null, Action<FileLog>? fileLogCreated = null) =>
        Host.CreateDefaultBuilder(args)
            .UseWindowsService(options => options.ServiceName = ServiceName)
            .ConfigureAppConfiguration((context, config) =>
                ServerSettings.AddTo(config, ServerSettings.PathFor(context.HostingEnvironment.ContentRootPath)))
            .ConfigureServices((context, services) =>
            {
                try
                {
                    new Startup(context.Configuration, context.HostingEnvironment, baseDirectory ?? AppContext.BaseDirectory)
                        .ConfigureServices(services);
                }
                finally
                {
                    // Startup registers the FileLog as an instance once the log file has started.
                    if (fileLogCreated is not null
                        && services.Select(d => d.ImplementationInstance).OfType<FileLog>().FirstOrDefault() is { } created)
                        fileLogCreated(created);
                }
            });
}
