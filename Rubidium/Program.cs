using Microsoft.Extensions.Configuration.Json;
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
            LogConfigurationNotes(host, logger);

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
    /// The server's own settings file, outside the published folder so a new release doesn't overwrite it:
    /// <c>..\config\appsettings.json</c> from the content root (the folder of Rubidium.exe when run as a service).
    /// </summary>
    /// <summary>Logs where the settings came from and warns about settings that are no longer used.</summary>
    public static void LogConfigurationNotes(IHost host, Serilog.ILogger logger)
    {
        var serverSettings = ServerSettingsPath(host.Services.GetRequiredService<IHostEnvironment>().ContentRootPath);
        if (File.Exists(serverSettings))
            logger.Information("Server settings read from {Path}.", serverSettings);
        else
            logger.Information("No server settings file at {Path}; using appsettings.json only.", serverSettings);

        foreach (var key in Startup.FindRemovedTimeoutSettings(host.Services.GetRequiredService<IConfiguration>()))
            logger.Warning("{Setting} is no longer used and is ignored: every call times out after {Seconds} s.",
                key, Http.ActionInvoker.Timeout.TotalSeconds);
    }

    public static string ServerSettingsPath(string contentRoot) =>
        Path.GetFullPath(Path.Combine(contentRoot, "..", "config", "appsettings.json"));

    /// <summary>
    /// Creates the host: default configuration (appsettings.json, the optional server settings file, environment
    /// variables, command line), Windows service support, and the services from <see cref="Startup"/>.
    /// </summary>
    /// <param name="args">Command-line arguments; they override every settings file.</param>
    /// <param name="baseDirectory">Folder a relative log directory is resolved against; defaults to the exe's folder.</param>
    /// <param name="startupCreated">Receives the Startup before it runs, so its logger is reachable if Build fails.</param>
    public static IHostBuilder CreateHostBuilder(string[] args, string? baseDirectory = null, Action<Startup>? startupCreated = null) =>
        Host.CreateDefaultBuilder(args)
            .UseWindowsService(options => options.ServiceName = ServiceName)
            .ConfigureAppConfiguration((context, config) =>
                AddServerSettings(config, ServerSettingsPath(context.HostingEnvironment.ContentRootPath)))
            .ConfigureServices((context, services) =>
            {
                var startup = new Startup(context.Configuration, context.HostingEnvironment, baseDirectory ?? AppContext.BaseDirectory);
                startupCreated?.Invoke(startup);
                startup.ConfigureServices(services);
            });

    /// <summary>
    /// Adds the optional server settings file right after the shipped appsettings(.Environment).json, so it
    /// overrides them while environment variables and the command line still override it.
    /// </summary>
    private static void AddServerSettings(IConfigurationBuilder config, string path)
    {
        var source = new JsonConfigurationSource { Path = path, Optional = true, ReloadOnChange = false };
        source.ResolveFileProvider(); // an absolute path needs its own file provider
        var index = config.Sources.Count;
        for (var i = config.Sources.Count - 1; i >= 0; i--)
        {
            if (config.Sources[i] is JsonConfigurationSource { Path: { } p } && p.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase))
            {
                index = i + 1;
                break;
            }
        }
        config.Sources.Insert(index, source);
    }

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
