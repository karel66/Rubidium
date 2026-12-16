using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
    private readonly TestWebServer _server = new();

    public EndToEndTests() => Directory.CreateDirectory(AppFolder);

    /// <summary>
    /// The content root, like the folder of Rubidium.exe. It is a subfolder so the server settings file
    /// (..\config) is inside the test folder too. Empty, so the shipped appsettings.json doesn't mix in.
    /// </summary>
    private string AppFolder => Path.Combine(_root, "app");

    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private (IHost Host, Serilog.Core.Logger Logger) BuildHost(Dictionary<string, string?> settings)
    {
        settings.TryAdd("Rubidium:Seed", TestSeed.Value);
        return BuildHost(settings, []);
    }

    /// <summary>The same builder as Program; <paramref name="settings"/> override every other source.</summary>
    private (IHost Host, Serilog.Core.Logger Logger) BuildHost(Dictionary<string, string?> settings, string[] args)
    {
        Startup? startup = null;
        var host = Program.CreateHostBuilder(
                ["--contentRoot", AppFolder, "--environment", Environments.Production, .. args],
                baseDirectory: _root,
                startupCreated: s => startup = s)
            .ConfigureAppConfiguration(config => config.AddInMemoryCollection(settings))
            .Build();
        return (host, startup!.Logger!);
    }

    private string ReadLog() =>
        string.Concat(Directory.GetFiles(Path.Combine(_root, "logs"), "rubidium-*.log").Order().Select(File.ReadAllText));

    [Fact]
    public async Task Calls_each_url_on_schedule_and_logs_the_results()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, logger) = BuildHost(new()
        {
            ["Rubidium:Schedules:0:Name"] = "ok",
            ["Rubidium:Schedules:0:Cron"] = "* * * * * *",
            ["Rubidium:Schedules:0:Url"] = _server.Url("ok").ToString(),
            ["Rubidium:Schedules:1:Name"] = "broken",
            ["Rubidium:Schedules:1:Cron"] = "* * * * * *",
            ["Rubidium:Schedules:1:Url"] = _server.Url("status/500").ToString(),
            ["Rubidium:Schedules:2:Name"] = "parked",
            ["Rubidium:Schedules:2:Enabled"] = "false",
        });

        using (logger)
        using (host)
        {
            await host.StartAsync(ct);
            var seedKey = Base32.Decode(TestSeed.Value);

            // Wait until each schedule has run twice (they fire every second).
            var seen = new List<string>();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while ((seen.Count(p => p == "/ok") < 2 || seen.Count(p => p == "/status/500") < 2) && DateTime.UtcNow < deadline)
                if (_server.Requests.TryTake(out var request, 1000, ct))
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
        var (host, logger) = BuildHost(new()
        {
            ["Rubidium:Schedules:0:Name"] = "bad",
            ["Rubidium:Schedules:0:Cron"] = "every day",
            ["Rubidium:Schedules:0:Url"] = "app.local/run",
        });

        using (logger)
        using (host)
        {
            var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

            Assert.Contains(ex.Failures, f => f.StartsWith("Schedule 'bad': Cron 'every day' is invalid"));
            Assert.Contains(ex.Failures, f => f.StartsWith("Schedule 'bad': Url 'app.local/run'"));
        }

        Assert.Empty(_server.Requests);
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
        var (host, logger) = BuildHost([], ["--Rubidium:DefaultTimeZone=FLE Standard Time"]);
        using (logger)
        using (host)
        {
            var options = host.Services.GetRequiredService<IOptions<RubidiumOptions>>().Value;

            Assert.Equal(serverSeed, options.Seed);                       // server file over appsettings.json
            Assert.Equal("server-job", Assert.Single(options.Schedules).Name);
            Assert.True(options.Schedules[0].Enabled);
            Assert.Equal(9, options.Logging.RetainedFileCount);            // kept from appsettings.json
            Assert.Equal("FLE Standard Time", options.DefaultTimeZone);   // command line over the server file
        }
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

        var (host, logger) = BuildHost([]);
        using (host)
        {
            using (logger)
            {
                ServerSettings.LogWhereFrom(host, logger);
                var schedules = host.Services.GetRequiredService<ScheduleSet>().Enabled;

                Assert.Equal([TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(45)], schedules.Select(s => s.Timeout));
            }
        }

        Assert.Contains("[INF] Server settings read from ", ReadLog());
    }

    [Fact]
    public void ScheduleSet_cannot_be_resolved_from_invalid_configuration()
    {
        var (host, logger) = BuildHost(new() { ["Rubidium:Seed"] = "too-short" });
        using (logger)
        using (host)
        {
            Assert.Throws<OptionsValidationException>(() => host.Services.GetRequiredService<ScheduleSet>());
        }
    }

    [Fact]
    public void The_rubidium_client_uses_the_handler_with_the_connect_timeout()
    {
        var (host, logger) = BuildHost([]);
        using (logger)
        using (host)
        {
            var handler = host.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(ActionInvoker.HttpClientName);
            while (handler is DelegatingHandler { InnerHandler: { } inner })
                handler = inner; // past the factory's logging and lifetime handlers to the primary one

            Assert.Equal(ActionInvoker.ConnectTimeout, Assert.IsType<SocketsHttpHandler>(handler).ConnectTimeout);
        }
    }

    [Fact]
    public void A_missing_server_settings_file_is_fine()
    {
        var (host, logger) = BuildHost(new() { ["Rubidium:Schedules:0:Name"] = "only", ["Rubidium:Schedules:0:Cron"] = "0 2 * * *", ["Rubidium:Schedules:0:Url"] = "http://127.0.0.1:5000/" });
        using (logger)
        using (host)
            Assert.Equal("only", Assert.Single(host.Services.GetRequiredService<IOptions<RubidiumOptions>>().Value.Schedules).Name);
    }
}
