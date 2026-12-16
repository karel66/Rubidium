using Microsoft.Extensions.Configuration.Json;

namespace Rubidium.Hosting;

/// <summary>
/// The server's own settings file, outside the published folder so a new release doesn't overwrite it:
/// <c>..\config\appsettings.json</c> from the content root (the folder of Rubidium.exe when run as a service).
/// </summary>
public static class ServerSettings
{
    /// <summary>The full path of the server settings file for <paramref name="contentRoot"/>.</summary>
    public static string PathFor(string contentRoot) =>
        Path.GetFullPath(Path.Combine(contentRoot, "..", "config", "appsettings.json"));

    /// <summary>
    /// Adds the optional server settings file right after the shipped appsettings(.Environment).json, so it
    /// overrides them while environment variables and the command line still override it.
    /// </summary>
    public static void AddTo(IConfigurationBuilder config, string path)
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

    /// <summary>Logs where the settings came from.</summary>
    public static void LogWhereFrom(IHost host, Serilog.ILogger logger)
    {
        var path = PathFor(host.Services.GetRequiredService<IHostEnvironment>().ContentRootPath);
        if (File.Exists(path))
            logger.Information("Server settings read from {Path}.", path);
        else
            logger.Information("No server settings file at {Path}; using appsettings.json only.", path);
    }
}
