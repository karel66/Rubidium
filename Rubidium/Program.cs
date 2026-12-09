using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using Rubidium;
using Rubidium.Hosting;

// Runs as a Windows service when started by the SCM, as a console app otherwise.
// Errors never crash the process: they are logged, the service reports Stopped to the SCM with an error code
// (see ExitCodes), and the process exits with that code. See ServiceExit for why.

HostApplicationBuilder builder;
Serilog.Core.Logger logger;
try
{
    // Throws if appsettings.json is malformed, the log settings are wrong or the log folder can't be written.
    builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddWindowsService(o => o.ServiceName = "Rubidium");
    logger = builder.AddRubidiumLogging(AppContext.BaseDirectory);
}
catch (Exception ex)
{
    // There is no log file yet, so report to the console, or as a service to the Application event log.
    var detail = ex.InnerException is { } inner && !ex.Message.Contains(inner.Message) ? " " + inner.Message : "";
    var message = $"Rubidium did not start: {ex.Message}{detail}";
    Console.Error.WriteLine(message);
    if (WindowsServiceHelpers.IsWindowsService())
        ServiceExit.WriteToEventLog(message + Environment.NewLine + Environment.NewLine + ex);
    return ServiceExit.WithoutHost(ExitCodes.For(ex));
}

// Last resort for an exception on a thread Rubidium doesn't guard: the process can't be saved, but the reason
// gets into the log file before it ends.
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    logger.Fatal(e.ExceptionObject as Exception, "Rubidium crashed because of an unexpected error.");
    logger.Dispose();
};

using (logger) // disposing flushes the last lines to the file
{
    IHost host;
    try
    {
        builder.Services.AddRubidium(builder.Configuration);
        host = builder.Build();
    }
    catch (Exception ex)
    {
        logger.Fatal(ex, "Rubidium did not start because of an error.");
        return ServiceExit.WithoutHost(ExitCodes.For(ex));
    }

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
                string.Concat(ex.Failures.Select(f => Environment.NewLine + "  - " + f)));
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
