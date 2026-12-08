using Microsoft.Extensions.Options;
using Rubidium;

var builder = Host.CreateApplicationBuilder(args);

// Runs as a Windows service when started by the SCM, as a console app otherwise.
builder.Services.AddWindowsService(o => o.ServiceName = "Rubidium");

// A bad or unwritable log folder throws here, so the service fails to start.
var logger = builder.AddRubidiumLogging(AppContext.BaseDirectory);

try
{
    builder.Services.AddRubidium(builder.Configuration);
    builder.Build().Run();
}
catch (OptionsValidationException ex)
{
    // The host has already logged this exception with its stack trace; here just list what to fix.
    logger.Fatal("Rubidium did not start because the configuration is invalid:{Errors}",
        string.Concat(ex.Failures.Select(f => Environment.NewLine + "  - " + f)));
    throw;
}
catch (Exception ex)
{
    logger.Fatal(ex, "Rubidium stopped because of an error.");
    throw;
}
finally
{
    logger.Dispose(); // flushes the last lines to the file
}
