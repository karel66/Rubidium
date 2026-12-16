using Microsoft.Extensions.Options;
using Rubidium.Authentication;
using Rubidium.Hosting;
using Rubidium.Http;
using Rubidium.Logging;
using Rubidium.Options;
using Rubidium.Scheduling;
using Serilog;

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

    /// <summary>Starts the log file, then adds Rubidium's services.</summary>
    public void ConfigureServices(IServiceCollection services)
    {
        ConfigureLogging(services);
        ConfigureRubidium(services);
    }

    /// <summary>
    /// Replaces all logging providers (including the Event Log one that UseWindowsService adds) with the rolling
    /// file logger owned and disposed by the host. Throws if the log settings are invalid or the folder can't be written.
    /// The file is also registered as a <see cref="FileLog"/>, so Program can flush it when the process is crashing;
    /// as an instance registration the container never disposes it (the Serilog provider does).
    /// </summary>
    public void ConfigureLogging(IServiceCollection services)
    {
        var options = new FileLoggingOptions();
        try
        {
            Configuration.GetSection(FileLoggingOptions.SectionPath)
                .Bind(options, binder => binder.ErrorOnUnknownConfiguration = true);
        }
        catch (InvalidOperationException ex)
        {
            // There is no log file yet, so say exactly which section is wrong.
            throw new OptionsValidationException(FileLoggingOptions.SectionPath, typeof(FileLoggingOptions),
                [$"The {FileLoggingOptions.SectionPath} settings are invalid, so no log file could be started: {ex.Message} {ex.InnerException?.Message}".TrimEnd()]);
        }
        var logger = FileLogging.CreateLogger(options, baseDirectory, writeToConsole: Environment.IsDevelopment());
        services.AddLogging(logging => logging.ClearProviders());
        services.AddSerilog(logger, dispose: true);
        services.AddSingleton(new FileLog(logger));
    }

    /// <summary>Adds the options (validated and parsed once at startup), the HTTP invoker and the scheduler.</summary>
    public void ConfigureRubidium(IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<RubidiumConfigParser>();

        services.AddOptions<RubidiumOptions>()
            .Configure(options => OptionsBinding.Bind(Configuration.GetSection(RubidiumOptions.SectionName), options))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<RubidiumOptions>, RubidiumOptionsValidator>();

        // ValidateOnStart populates IOptionsMonitor<RubidiumOptions>, so reading CurrentValue reuses that same
        // validated options instance (whereas IOptions<T> creates a second copy via IOptionsFactory<T>).
        services.AddSingleton(sp =>
            sp.GetRequiredService<RubidiumConfigParser>().Parse(sp.GetRequiredService<IOptionsMonitor<RubidiumOptions>>().CurrentValue).Schedules);
        services.AddSingleton(sp =>
            sp.GetRequiredService<RubidiumConfigParser>().Parse(sp.GetRequiredService<IOptionsMonitor<RubidiumOptions>>().CurrentValue).Totp!);

        // ActionInvoker enforces each schedule's timeout (with the testable TimeProvider), so the client itself never times out.
        services.AddHttpClient(ActionInvoker.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Rubidium/1.0");
        })
            .ConfigurePrimaryHttpMessageHandler(ActionInvoker.CreatePrimaryHandler)
            .AddHttpMessageHandler<TotpAuthorizationHandler>(); // signs every request, retries included
        services.AddTransient<TotpAuthorizationHandler>();
        services.AddSingleton<ActionInvoker>();
        services.AddSingleton<IActionInvoker>(sp => sp.GetRequiredService<ActionInvoker>());

        services.AddSingleton<ServiceFailure>();
        services.AddSingleton<IServiceFailure>(sp => sp.GetRequiredService<ServiceFailure>());

        // One runner per enabled schedule; see ScheduleRunner.
        // The scheduler only reports failures; here they become a stop with exit code 1064. (Called while stopping,
        // StopApplication does nothing more, so a stop error only records the code.)
        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<SchedulerService>(sp,
            (Action<Exception>)(_ => sp.GetRequiredService<IServiceFailure>().StopService(ExitCodes.Error))));
    }
}
