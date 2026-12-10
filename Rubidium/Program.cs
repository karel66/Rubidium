using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using Rubidium.Hosting;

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
        Startup? startup = null;
        IHost host;
        try
        {
            // Reads appsettings.json, starts the log file and registers the services (Startup.ConfigureServices).
            host = CreateHostBuilder(args, startupCreated: s => startup = s).Build();
        }
        catch (Exception ex)
        {
            if (startup?.Logger is { } startedLogger)
            {
                using (startedLogger)
                    startedLogger.Fatal(ex, "Rubidium did not start because of an error.");
            }
            else
            {
                // appsettings.json is malformed, the log settings are wrong or the log folder can't be written.
                ReportWithoutLogFile(ex);
            }
            return ServiceExit.WithoutHost(ExitCodes.For(ex));
        }

        // A successful Build ran Startup.ConfigureServices, which created the logger.
        var logger = startup!.Logger!;

        // Last resort for an exception on a thread Rubidium doesn't guard: the process can't be saved, but the
        // reason gets into the log file before it ends.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            logger.Fatal(e.ExceptionObject as Exception, "Rubidium crashed because of an unexpected error.");
            logger.Dispose();
        };

        using (logger) // disposing flushes the last lines to the file
        using (host)
        {
            try
            {
                host.Start();
            }
            catch (OptionsValidationException ex)
            {
                // The host has already logged this exception with its stack trace; here just list what to fix.
                logger.Fatal("Rubidium did not start because the configuration is invalid:{Errors}",
                    string.Concat(ex.Failures.Select(f => System.Environment.NewLine + "  - " + f)));
                return ServiceExit.StopHost(host, ExitCodes.InvalidConfiguration);
            }
            catch (Exception ex)
            {
                logger.Fatal(ex, "Rubidium did not start because of an error.");
                return ServiceExit.StopHost(host, ExitCodes.Error);
            }

            try
            {
                host.WaitForShutdown();
                // Non-zero if a schedule thread failed or stopping went wrong; the SCM got the same code.
                return host.Services.GetRequiredService<ServiceFailure>().ExitCode;
            }
            catch (Exception ex)
            {
                logger.Fatal(ex, "Rubidium stopped because of an error.");
                return ServiceExit.StopHost(host, ExitCodes.Error);
            }
        }
    }

    /// <summary>
    /// Creates the host: default configuration (appsettings.json, environment variables, command line), Windows
    /// service support, and the services from <see cref="Startup"/>.
    /// </summary>
    /// <param name="args">Command-line arguments; they override appsettings.json.</param>
    /// <param name="baseDirectory">Folder a relative log directory is resolved against; defaults to the exe's folder.</param>
    /// <param name="startupCreated">Receives the Startup before it runs, so its logger is reachable if Build fails.</param>
    public static IHostBuilder CreateHostBuilder(string[] args, string? baseDirectory = null, Action<Startup>? startupCreated = null) =>
        Host.CreateDefaultBuilder(args)
            .UseWindowsService(options => options.ServiceName = ServiceName)
            .ConfigureServices((context, services) =>
            {
                var startup = new Startup(context.Configuration, context.HostingEnvironment, baseDirectory ?? AppContext.BaseDirectory);
                startupCreated?.Invoke(startup);
                startup.ConfigureServices(services);
            });

    /// <summary>There is no log file yet, so report to the console, or as a service to the Application event log.</summary>
    private static void ReportWithoutLogFile(Exception ex)
    {
        var detail = ex.InnerException is { } inner && !ex.Message.Contains(inner.Message) ? " " + inner.Message : "";
        var message = $"Rubidium did not start: {ex.Message}{detail}";
        Console.Error.WriteLine(message);
        if (WindowsServiceHelpers.IsWindowsService())
            ServiceExit.WriteToEventLog(message + System.Environment.NewLine + System.Environment.NewLine + ex);
    }
}
