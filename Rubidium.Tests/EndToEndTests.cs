using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rubidium.Authentication;
using Rubidium.Hosting;
using Rubidium.Http;
using Rubidium.Options;
using Rubidium.Scheduling;
using Rubidium.Tests.Support;

namespace Rubidium.Tests;

/// <summary>
/// Runs the real host (same setup as Program, real clock, real HttpClient, real file logging) against a local
/// HTTP server. Each test takes a few seconds because the schedules fire on real one-second boundaries.
/// </summary>
[Trait("Category", "EndToEnd")]
public sealed class EndToEndTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rubidium-e2e-" + Guid.NewGuid().ToString("N"));

    public EndToEndTests() => Directory.CreateDirectory(AppFolder);

    /// <summary>
    /// The content root, like the folder of Rubidium.exe. It is a subfolder so the server settings file
    /// (..\config) is inside the test folder too. Empty, so the shipped appsettings.json doesn't mix in.
    /// </summary>
    private string AppFolder => Path.Combine(_root, "app");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private IHost BuildHost(Dictionary<string, string?> settings)
    {
        settings.TryAdd("Rubidium:Seed", TestSeed.Value);
        return BuildHost(settings, []);
    }

    /// <summary>The same builder as Program; <paramref name="settings"/> override every other source.</summary>
    private IHost BuildHost(Dictionary<string, string?> settings, string[] args) =>
        Program.CreateHostBuilder(
                ["--contentRoot", AppFolder, "--environment", Environments.Production, .. args],
                baseDirectory: _root)
            .ConfigureAppConfiguration(config => config.AddInMemoryCollection(settings))
            .Build();

    private string ReadLog() =>
        string.Concat(Directory.GetFiles(Path.Combine(_root, "logs"), "rubidium-*.log").Order().Select(File.ReadAllText));

    [Fact]
    public async Task Calls_each_url_on_schedule_and_logs_the_results()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new TestWebServer();
        using (var host = BuildHost(new()
        {
            ["Rubidium:Schedules:0:Name"] = "ok",
            ["Rubidium:Schedules:0:Cron"] = "* * * * * *",
            ["Rubidium:Schedules:0:Url"] = server.Url("ok").ToString(),
            ["Rubidium:Schedules:1:Name"] = "broken",
            ["Rubidium:Schedules:1:Cron"] = "* * * * * *",
            ["Rubidium:Schedules:1:Url"] = server.Url("status/500").ToString(),
            ["Rubidium:Schedules:2:Name"] = "parked",
            ["Rubidium:Schedules:2:Enabled"] = "false",
        }))
        {
            await host.StartAsync(ct);
            var seedKey = Base32.Decode(TestSeed.Value);

            // Wait until each schedule has run twice (they fire every second).
            var seen = new List<string>();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while ((seen.Count(p => p == "/ok") < 2 || seen.Count(p => p == "/status/500") < 2) && DateTime.UtcNow < deadline)
                if (server.Requests.TryTake(out var request, 1000, ct))
                {
                    Assert.Equal("GET", request.Method);
                    Assert.Equal("Rubidium/1.0", request.UserAgent);
                    // The code is for the second the request was sent, which may be a little before it is read here.
                    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    Assert.Contains(request.Authorization, Enumerable.Range(-2, 4).Select(d => "TOTP " + Totp.Compute(seedKey, now + d)));
                    seen.Add(request.Path);
                }

            Assert.True(seen.Count(p => p == "/ok") >= 2, $"Requests seen: {string.Join(", ", seen)}");
            Assert.True(seen.Count(p => p == "/status/500") >= 2, $"Requests seen: {string.Join(", ", seen)}");

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            await host.StopAsync(ct);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Stopping took {stopwatch.Elapsed}.");
        }

        var log = ReadLog();
        Assert.Contains("Rubidium started 2 schedule(s); 1 disabled.", log);
        Assert.Matches(@"\[INF\] \[ok\] GET http://localhost:\d+/ok -> 200 in \d+ ms; next run ", log);
        Assert.Matches(@"\[ERR\] \[broken\] GET http://localhost:\d+/status/500 failed after \d+ ms: HTTP 500 Internal Server Error; next run ", log);
        Assert.Contains("[INF] [ok] Stopped.", log);
        Assert.Contains("[INF] [broken] Stopped.", log);
        Assert.Contains("Rubidium stopped.", log);
        Assert.DoesNotContain("[parked]", log);
    }

    [Fact]
    public async Task Invalid_configuration_stops_startup_and_lists_every_error()
    {
        using var host = BuildHost(new()
        {
            ["Rubidium:Schedules:0:Name"] = "bad",
            ["Rubidium:Schedules:0:Cron"] = "every day",
            ["Rubidium:Schedules:0:Url"] = "app.local/run",
        });

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains(ex.Failures, f => f.StartsWith("Schedule 'bad': Cron 'every day' is invalid"));
        Assert.Contains(ex.Failures, f => f.StartsWith("Schedule 'bad': Url 'app.local/run'"));
    }

    [Theory]
    [InlineData("Rubidium:DefaultTimeoutSeconds", "thirty")]
    [InlineData("Rubidium:TypoSetting", "123")]
    public async Task Unconvertible_or_unknown_settings_fail_startup_with_invalid_configuration_exit_code(string key, string value)
    {
        using var host = BuildHost(new() { [key] = value });

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() =>
            host.StartAsync(TestContext.Current.CancellationToken));
        Assert.Equal(ExitCodes.InvalidConfiguration, ExitCodes.For(ex));
    }

    [Fact]
    public void An_unknown_logging_setting_fails_startup_with_invalid_configuration_exit_code()
    {
        var ex = Assert.Throws<OptionsValidationException>(() => BuildHost(new() { ["Rubidium:Logging:Typo"] = "1" }));

        Assert.Contains("Typo", ex.Message);
        Assert.Equal(ExitCodes.InvalidConfiguration, ExitCodes.For(ex));
    }

    [Fact]
    public void Server_settings_override_appsettings_and_the_command_line_overrides_both()
    {
        const string serverSeed = "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP";
        File.WriteAllText(Path.Combine(AppFolder, "appsettings.json"), """
            { "Rubidium": { "Seed": "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", "DefaultTimeZone": "UTC", "Logging": { "RetainedFileCount": 9 }, "Schedules": [] } }
            """);
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Path.Combine(_root, "config", "appsettings.json"), $$"""
            { "Rubidium": { "Seed": "{{serverSeed}}", "DefaultTimeZone": "Europe/Tallinn",
              "Schedules": [ { "Name": "server-job", "Cron": "0 2 * * *", "Url": "http://127.0.0.1:5000/job" } ] } }
            """);

        Assert.Equal(Path.Combine(_root, "config", "appsettings.json"), ServerSettings.PathFor(AppFolder));
        using var host = BuildHost([], ["--Rubidium:DefaultTimeZone=FLE Standard Time"]);
        var options = host.Services.GetRequiredService<IOptions<RubidiumOptions>>().Value;

        Assert.Equal(serverSeed, options.Seed);                       // server file over appsettings.json
        Assert.Equal("server-job", Assert.Single(options.Schedules).Name);
        Assert.True(options.Schedules[0].Enabled);
        Assert.Equal(9, host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()
            .GetValue<int>("Rubidium:Logging:RetainedFileCount"));      // kept from appsettings.json
        Assert.Equal("FLE Standard Time", options.DefaultTimeZone);   // command line over the server file
    }

    [Fact]
    public void Timeouts_in_the_server_file_apply_to_the_schedules()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Path.Combine(_root, "config", "appsettings.json"), """
            { "Rubidium": { "DefaultTimeoutSeconds": 45, "Schedules": [
                { "Name": "slow", "Cron": "0 2 * * *", "Url": "http://127.0.0.1:5000/slow", "TimeoutSeconds": 300 },
                { "Name": "usual", "Cron": "0 3 * * *", "Url": "http://127.0.0.1:5000/usual" } ] } }
            """);

        using (var host = BuildHost([]))
        {
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Program.ServiceName);
            ServerSettings.LogWhereFrom(host, logger);
            var schedules = host.Services.GetRequiredService<ScheduleSet>().Enabled;

            Assert.Equal([TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(45)], schedules.Select(s => s.Timeout));
        }

        Assert.Contains("[INF] Server settings read from ", ReadLog());
    }

    [Fact]
    public void ScheduleSet_cannot_be_resolved_from_invalid_configuration()
    {
        using var host = BuildHost(new() { ["Rubidium:Seed"] = "too-short" });
        Assert.Throws<OptionsValidationException>(() => host.Services.GetRequiredService<ScheduleSet>());
    }

    [Fact]
    public void The_rubidium_client_uses_the_handler_with_the_connect_timeout()
    {
        using var host = BuildHost([]);
        var handler = host.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(ActionInvoker.HttpClientName);
        while (handler is DelegatingHandler { InnerHandler: { } inner })
            handler = inner; // past the factory's logging and lifetime handlers to the primary one

        var socketsHandler = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.Equal(ActionInvoker.ConnectTimeout, socketsHandler.ConnectTimeout);
        Assert.False(socketsHandler.AllowAutoRedirect);
    }

    [Fact]
    public async Task Redirects_are_not_followed_and_fail_with_the_redirect_status()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new TestWebServer();
        using (var host = BuildHost(new()
        {
            ["Rubidium:Schedules:0:Name"] = "redir",
            ["Rubidium:Schedules:0:Cron"] = "* * * * * *",
            ["Rubidium:Schedules:0:Url"] = server.Url("redirect/ok").ToString(),
        }))
        {
            await host.StartAsync(ct);

            Assert.True(server.Requests.TryTake(out var request, 5000, ct));
            Assert.Equal("/redirect/ok", request.Path);
            Assert.False(server.Requests.TryTake(out var second, 300, ct) && second.Path == "/ok");

            await host.StopAsync(ct);
        }

        var log = ReadLog();
        Assert.Contains("HTTP 302 Found", log);
        Assert.DoesNotContain("/ok -> 200", log);
    }

    [Fact]
    public async Task Configuration_is_parsed_only_once_across_validation_and_service_resolution()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = BuildHost(new()
        {
            ["Rubidium:Schedules:0:Name"] = "only",
            ["Rubidium:Schedules:0:Cron"] = "0 2 * * *",
            ["Rubidium:Schedules:0:Url"] = "http://127.0.0.1:5000/",
        });

        await host.StartAsync(ct);
        _ = host.Services.GetRequiredService<ScheduleSet>();
        _ = host.Services.GetRequiredService<Totp>();
        await host.StopAsync(ct);

        Assert.Equal(1, host.Services.GetRequiredService<RubidiumConfigParser>().ParseCount);
    }

    [Fact]
    public void A_missing_server_settings_file_is_fine()
    {
        using var host = BuildHost(new() { ["Rubidium:Schedules:0:Name"] = "only", ["Rubidium:Schedules:0:Cron"] = "0 2 * * *", ["Rubidium:Schedules:0:Url"] = "http://127.0.0.1:5000/" });
        Assert.Equal("only", Assert.Single(host.Services.GetRequiredService<IOptions<RubidiumOptions>>().Value.Schedules).Name);
    }

    [Fact]
    public void A_crash_is_written_to_the_log_file_without_disposing_the_host()
    {
        using var host = BuildHost(new());
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Program.ServiceName);

        Program.ReportCrash(logger, host.Services.GetRequiredService<Rubidium.Logging.FileLog>(), new InvalidOperationException("kaboom"));

        var log = ReadLog();
        Assert.Contains("Rubidium crashed because of an unexpected error.", log);
        Assert.Contains("kaboom", log);
        Assert.NotNull(host.Services.GetService<IServiceFailure>()); // still usable: the host was not disposed
    }

    [Fact]
    public void A_build_failure_after_the_log_file_started_is_written_to_it()
    {
        Rubidium.Logging.FileLog? fileLog = null;
        var builder = Program.CreateHostBuilder(["--contentRoot", AppFolder, "--environment", Environments.Production],
                baseDirectory: _root, fileLogCreated: l => fileLog = l)
            .ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?> { ["Rubidium:Seed"] = TestSeed.Value }))
            .ConfigureServices(_ => throw new InvalidOperationException("late failure"));
        var ex = Assert.Throws<InvalidOperationException>(() => builder.Build());

        Assert.Equal(ExitCodes.Error, Program.ReportBuildFailure(ex, fileLog));

        var log = ReadLog();
        Assert.Contains("Rubidium did not start because of an error.", log);
        Assert.Contains("late failure", log);
    }

    [Fact]
    public async Task A_runner_failure_stops_the_host_with_exit_code_1064()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = Program.CreateHostBuilder(["--contentRoot", AppFolder, "--environment", Environments.Production], baseDirectory: _root)
            .ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Rubidium:Seed"] = TestSeed.Value,
                ["Rubidium:Schedules:0:Name"] = "a",
                ["Rubidium:Schedules:0:Cron"] = "* * * * * *",
                ["Rubidium:Schedules:0:Url"] = "http://127.0.0.1:9/",
            }))
            .ConfigureServices(services => services.AddSingleton<TimeProvider>(new BrokenClock()))
            .Build();
        var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

        await host.StartAsync(ct);
        await Task.Delay(Timeout.Infinite, stopping).ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(ExitCodes.Error, host.Services.GetRequiredService<IServiceFailure>().ExitCode);
        await host.StopAsync(ct);
    }
}
