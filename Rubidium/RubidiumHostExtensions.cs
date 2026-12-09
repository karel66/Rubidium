using Microsoft.Extensions.Options;
using Rubidium.Hosting;
using Rubidium.Http;
using Rubidium.Logging;
using Rubidium.Options;
using Rubidium.Scheduling;
using Serilog;
using Serilog.Core;

namespace Rubidium;

/// <summary>Host setup shared by Program and the end-to-end tests.</summary>
public static class RubidiumHostExtensions
{
    /// <summary>
    /// Replaces all logging providers (including the Event Log one that AddWindowsService adds) with the rolling
    /// file logger. Throws if the log settings are invalid or the folder can't be written. The caller owns the
    /// returned logger and disposes it at exit, which flushes the last lines.
    /// </summary>
    public static Logger AddRubidiumLogging(this HostApplicationBuilder builder, string baseDirectory)
    {
        FileLoggingOptions options;
        try
        {
            options = builder.Configuration.GetSection(FileLoggingOptions.SectionPath).Get<FileLoggingOptions>() ?? new();
        }
        catch (InvalidOperationException ex)
        {
            // There is no log file yet, so say exactly which section is wrong.
            throw new InvalidConfigurationException(
                $"The {FileLoggingOptions.SectionPath} settings are invalid, so no log file could be started: {ex.Message} {ex.InnerException?.Message}".TrimEnd(), ex);
        }
        var logger = FileLogging.CreateLogger(options, baseDirectory, writeToConsole: builder.Environment.IsDevelopment());
        builder.Logging.ClearProviders();
        builder.Services.AddSerilog(logger, dispose: false);
        return logger;
    }

    /// <summary>Adds the options (validated at startup), the HTTP invoker and the scheduler.</summary>
    public static IServiceCollection AddRubidium(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RubidiumOptions>()
            .Bind(configuration.GetSection(RubidiumOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<RubidiumOptions>, RubidiumOptionsValidator>();

        services.AddSingleton(TimeProvider.System);

        // Timeouts are per schedule and enforced by ActionInvoker, so the client itself never times out.
        services.AddHttpClient(ActionInvoker.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Rubidium/1.0");
        });
        // Reading Value runs the options validation first, so a bad seed fails with the usual configuration error.
        services.AddSingleton(sp => new Totp(
            Base32.Decode(sp.GetRequiredService<IOptions<RubidiumOptions>>().Value.Seed),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ActionInvoker>();

        services.AddSingleton<ServiceFailure>();

        // One thread per enabled schedule; see ScheduleRunner.
        services.AddHostedService<SchedulerService>();
        return services;
    }
}
