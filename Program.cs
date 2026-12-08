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
catch (Exception ex)
{
    logger.Fatal(ex, "Rubidium stopped because of an error.");
    throw;
}
finally
{
    logger.Dispose(); // flushes the last lines to the file
}
