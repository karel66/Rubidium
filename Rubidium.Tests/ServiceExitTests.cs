using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Rubidium.Hosting;
using Rubidium.Options;
using Rubidium.Tests.Support;

namespace Rubidium.Tests;

public class ServiceExitTests
{
    private static (IHost Host, RecordingServiceLifetime Lifetime) BuildHost(Dictionary<string, string?> settings)
    {
        var lifetime = new RecordingServiceLifetime();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddSingleton<IHostLifetime>(lifetime);
        new Startup(builder.Configuration, builder.Environment, AppContext.BaseDirectory).ConfigureRubidium(builder.Services);
        return (builder.Build(), lifetime);
    }

    [Fact]
    public void Invalid_configuration_stops_the_service_with_an_error_code_instead_of_crashing()
    {
        var (host, lifetime) = BuildHost(new() { ["Rubidium:Seed"] = "not a seed" });
        using (host)
        using (lifetime)
        {
            Assert.Throws<OptionsValidationException>(() => host.Start());

            Assert.Equal(ExitCodes.InvalidConfiguration, ServiceExit.StopHost(host, ExitCodes.InvalidConfiguration));
            Assert.True(lifetime.StopRequested);
            Assert.Equal(ExitCodes.InvalidConfiguration, lifetime.ExitCode);
        }
    }

    [Fact]
    public void Stopping_the_host_keeps_a_failure_recorded_earlier()
    {
        var (host, lifetime) = BuildHost(new() { ["Rubidium:Seed"] = TestSeed.Value });
        using (host)
        using (lifetime)
        {
            host.Services.GetRequiredService<ServiceFailure>().SetExitCode(ExitCodes.Error);

            Assert.Equal(ExitCodes.Error, ServiceExit.StopHost(host, ExitCodes.InvalidConfiguration));
            Assert.Equal(ExitCodes.Error, lifetime.ExitCode);
            Assert.True(lifetime.StopRequested);
        }
    }

    [Fact]
    public void Stopping_a_host_without_rubidium_services_still_reports_the_exit_code()
    {
        // Built like ServiceExit.WithoutHost: no defaults and no AddRubidium, so no ServiceFailure is registered.
        var lifetime = new RecordingServiceLifetime();
        var builder = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<IHostLifetime>(lifetime);
        using var host = builder.Build();
        using (lifetime)
        {
            host.Start();

            Assert.Equal(ExitCodes.Error, ServiceExit.StopHost(host, ExitCodes.Error));
            Assert.Equal(ExitCodes.Error, lifetime.ExitCode);
            Assert.True(lifetime.StopRequested);
        }
    }

    [Fact]
    public void Fallback_host_has_the_lifetime_services_StopHost_needs()
    {
        using var host = new HostApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true }).Build();

        Assert.NotNull(host.Services.GetService<IHostLifetime>());
        Assert.NotNull(host.Services.GetService<IHostApplicationLifetime>());
    }

    [Fact]
    public void Exit_code_reflects_the_kind_of_error()
    {
        Assert.Equal(13, ExitCodes.For(new OptionsValidationException("Rubidium", typeof(object), ["bad"])));
        Assert.Equal(13, ExitCodes.For(new InvalidDataException("Failed to load configuration from file 'appsettings.json'.")));
        Assert.Equal(13, ExitCodes.For(new InvalidConfigurationException("Rubidium:Logging:RetainedFileCount must be at least 1.")));
        Assert.Equal(1064, ExitCodes.For(new InvalidOperationException("Log folder can't be written.")));
    }

    [Fact]
    public void Service_failure_sets_the_code_on_the_service_before_stopping_and_the_first_failure_wins()
    {
        using var serviceLifetime = new RecordingServiceLifetime();
        var stopCalled = false;
        using var cts = new CancellationTokenSource();
        cts.Token.Register(() => stopCalled = true);
        IServiceFailure failure = new ServiceFailure(serviceLifetime, new StubHostApplicationLifetime(cts));

        failure.SetExitCode(ExitCodes.Success); // 0 is ignored and does not block the real failure code
        failure.StopService(ExitCodes.Error);
        failure.SetExitCode(ExitCodes.InvalidConfiguration);

        Assert.Equal(ExitCodes.Error, failure.ExitCode);
        Assert.Equal(ExitCodes.Error, serviceLifetime.ExitCode);
        Assert.True(stopCalled);
    }

    private sealed class StubHostApplicationLifetime(CancellationTokenSource stopping) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
    }

    /// <summary>Stands in for WindowsServiceLifetime: a ServiceBase that records the stop instead of telling the SCM.</summary>
    private sealed class RecordingServiceLifetime : System.ServiceProcess.ServiceBase, IHostLifetime
    {
        public bool StopRequested { get; private set; }

        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopRequested = true;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void Without_a_host_outside_a_service_only_returns_the_code()
    {
        Assert.Equal(ExitCodes.Error, ServiceExit.WithoutHost(ExitCodes.Error));
    }
}
