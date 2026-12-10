using Microsoft.Extensions.Options;
using Rubidium.Hosting;
using Rubidium.Http;
using Rubidium.Logging;
using Rubidium.Options;
using Rubidium.Scheduling;
using Serilog;
using Serilog.Core;

namespace Rubidium;

/// <summary>
/// Registers Rubidium's services, in the style of the classic Startup class. Program creates it from the host's
/// configuration; the tests use it to build the same host.
/// </summary>
/// <param name="configuration">The host configuration (appsettings.json, environment, command line).</param>
/// <param name="environment">The host environment; Development also logs to the console.</param>
/// <param name="baseDirectory">The folder a relative log <c>Directory</c> is resolved against.</param>
public sealed class Startup(IConfiguration configuration, IHostEnvironment environment, string baseDirectory)
{
    public IConfiguration Configuration { get; } = configuration;

    public IHostEnvironment Environment { get; } = environment;

    /// <summary>
    /// The file logger, once <see cref="ConfigureLogging"/> has created it. The caller owns it and disposes it at
    /// exit, which flushes the last lines; until it exists, errors can only go to the console or event log.
    /// </summary>
    public Logger? Logger { get; private set; }

    /// <summary>Starts the log file, then adds Rubidium's services.</summary>
    public void ConfigureServices(IServiceCollection services)
    {
        ConfigureLogging(services);
        ConfigureRubidium(services);
    }

    /// <summary>
    /// Replaces all logging providers (including the Event Log one that UseWindowsService adds) with the rolling
    /// file logger. Throws if the log settings are invalid or the folder can't be written.
    /// </summary>
    public Logger ConfigureLogging(IServiceCollection services)
    {
        FileLoggingOptions options;
        try
        {
            options = Configuration.GetSection(FileLoggingOptions.SectionPath).Get<FileLoggingOptions>() ?? new();
        }
        catch (InvalidOperationException ex)
        {
            // There is no log file yet, so say exactly which section is wrong.
            throw new InvalidConfigurationException(
                $"The {FileLoggingOptions.SectionPath} settings are invalid, so no log file could be started: {ex.Message} {ex.InnerException?.Message}".TrimEnd(), ex);
        }
        Logger = FileLogging.CreateLogger(options, baseDirectory, writeToConsole: Environment.IsDevelopment());
        services.AddLogging(logging => logging.ClearProviders());
        services.AddSerilog(Logger, dispose: false);
        return Logger;
    }

    /// <summary>
    /// The timeout settings that earlier versions read, where the configuration still sets them. The timeout is now
    /// fixed, so binding drops them silently; Program warns about each so an admin knows the value doesn't apply.
    /// </summary>
    public static IReadOnlyList<string> FindRemovedTimeoutSettings(IConfiguration configuration)
    {
        var found = new List<string>();
        var section = configuration.GetSection(RubidiumOptions.SectionName);
        if (section["DefaultTimeoutSeconds"] is not null)
            found.Add($"{RubidiumOptions.SectionName}:DefaultTimeoutSeconds");
        foreach (var schedule in section.GetSection(nameof(RubidiumOptions.Schedules)).GetChildren())
            if (schedule["TimeoutSeconds"] is not null)
                found.Add($"{schedule.Path}:TimeoutSeconds");
        return found;
    }

    /// <summary>
    /// The handler behind the "Rubidium" client. A short connect timeout makes an unreachable server a retried
    /// failure instead of a 30-second timeout, which isn't retried.
    /// </summary>
    public static SocketsHttpHandler CreatePrimaryHandler() => new() { ConnectTimeout = ActionInvoker.ConnectTimeout };

    /// <summary>Adds the options (validated at startup), the HTTP invoker and the scheduler.</summary>
    public void ConfigureRubidium(IServiceCollection services)
    {
        services.AddOptions<RubidiumOptions>()
            .Bind(Configuration.GetSection(RubidiumOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<RubidiumOptions>, RubidiumOptionsValidator>();

        services.AddSingleton(TimeProvider.System);

        // ActionInvoker enforces the 30-second timeout (with the testable TimeProvider), so the client itself never times out.
        services.AddHttpClient(ActionInvoker.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Rubidium/1.0");
        }).ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler);
        // Reading Value runs the options validation first, so a bad seed fails with the usual configuration error.
        services.AddSingleton(sp => new Totp(
            Base32.Decode(sp.GetRequiredService<IOptions<RubidiumOptions>>().Value.Seed),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ActionInvoker>();

        services.AddSingleton<ServiceFailure>();

        // One thread per enabled schedule; see ScheduleRunner.
        services.AddHostedService<SchedulerService>();
    }
}
