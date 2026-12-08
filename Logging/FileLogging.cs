using Rubidium.Options;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Rubidium.Logging;

public static class FileLogging
{
    public const string FileNamePrefix = "rubidium-";
    public const string OutputTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}";

    public static string ResolveDirectory(FileLoggingOptions options, string baseDirectory) =>
        Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.Directory.Trim()), baseDirectory);

    /// <summary>
    /// Creates the file logger. Throws if the settings are invalid or the folder can't be written, so the service
    /// fails to start instead of running without logs.
    /// </summary>
    public static Logger CreateLogger(FileLoggingOptions options, string baseDirectory, bool writeToConsole)
    {
        var errors = options.Validate();
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join(" ", errors));

        var directory = ResolveDirectory(options, baseDirectory);
        EnsureWritable(directory);

        var config = new LoggerConfiguration()
            .MinimumLevel.Is(options.MinimumLevel)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
            // IHttpClientFactory logs every request at Information; Rubidium logs its own result line instead.
            .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
            .WriteTo.File(
                Path.Combine(directory, FileNamePrefix + ".log"),
                rollingInterval: options.RollingInterval,
                retainedFileCountLimit: options.RetainedFileCount,
                fileSizeLimitBytes: options.FileSizeLimitMB * 1024L * 1024L,
                rollOnFileSizeLimit: true,
                outputTemplate: OutputTemplate);

        if (writeToConsole)
            config.WriteTo.Console(outputTemplate: OutputTemplate);

        return config.CreateLogger();
    }

    private static void EnsureWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Log folder '{directory}' can't be written. Check that it exists or can be created, and that the service account has write access. {ex.Message}", ex);
        }
    }
}
