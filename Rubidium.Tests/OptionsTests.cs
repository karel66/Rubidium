using Microsoft.Extensions.Configuration;
using Rubidium.Options;
using Rubidium.Tests.Support;
using Serilog;
using Serilog.Events;

namespace Rubidium.Tests;

public class OptionsTests
{
    private static RubidiumOptions Bind(Dictionary<string, string?> values)
    {
        values.TryAdd("Rubidium:Seed", TestSeed.Value);
        var options = new RubidiumOptions();
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        OptionsBinding.Bind(config.GetSection(RubidiumOptions.SectionName), options);
        return options;
    }

    private static IReadOnlyList<string> Errors(RubidiumOptions options) =>
        new RubidiumOptionsValidator(new RubidiumConfigParser(TimeProvider.System)).Validate(null, options).Failures?.ToList() ?? [];

    private static Dictionary<string, string?> OneSchedule(string cron = "*/5 * * * *", string url = "http://localhost/ping") => new()
    {
        ["Rubidium:Schedules:0:Name"] = "ping",
        ["Rubidium:Schedules:0:Cron"] = cron,
        ["Rubidium:Schedules:0:Url"] = url,
    };

    [Fact]
    public void Logging_section_is_under_the_rubidium_section() =>
        Assert.Equal(RubidiumOptions.SectionName + ":Logging", Rubidium.Logging.FileLoggingOptions.SectionPath);

    [Fact]
    public void Unconfigured_values_use_defaults()
    {
        var options = Bind(OneSchedule());

        Assert.Equal("Local", options.DefaultTimeZone);
        Assert.Equal("logs", options.Logging.Directory);
        Assert.Equal(LogEventLevel.Information, options.Logging.MinimumLevel);
        Assert.Equal(RollingInterval.Day, options.Logging.RollingInterval);
        var schedule = Assert.Single(options.Schedules);
        Assert.True(schedule.Enabled);
        Assert.Null(schedule.TimeZone);
        Assert.Empty(Errors(options));
    }

    [Fact]
    public void All_settings_bind()
    {
        var options = Bind(new()
        {
            ["Rubidium:DefaultTimeZone"] = "UTC",
            ["Rubidium:Logging:Directory"] = @"C:\Logs\Rubidium",
            ["Rubidium:Logging:MinimumLevel"] = "Warning",
            ["Rubidium:Logging:RollingInterval"] = "Hour",
            ["Rubidium:Logging:RetainedFileCount"] = "7",
            ["Rubidium:Logging:FileSizeLimitMB"] = "5",
            ["Rubidium:Schedules:0:Name"] = "a",
            ["Rubidium:Schedules:0:Cron"] = "0 2 * * *",
            ["Rubidium:Schedules:0:Url"] = "https://app.local/a",
            ["Rubidium:Schedules:0:TimeZone"] = "Europe/Tallinn",
            ["Rubidium:Schedules:1:Name"] = "b",
            ["Rubidium:Schedules:1:Enabled"] = "false",
        });

        Assert.Equal("UTC", options.DefaultTimeZone);
        Assert.Equal(@"C:\Logs\Rubidium", options.Logging.Directory);
        Assert.Equal(LogEventLevel.Warning, options.Logging.MinimumLevel);
        Assert.Equal(RollingInterval.Hour, options.Logging.RollingInterval);
        Assert.Equal(7, options.Logging.RetainedFileCount);
        Assert.Equal(5, options.Logging.FileSizeLimitMB);
        Assert.Equal("Europe/Tallinn", options.Schedules[0].TimeZone);
        Assert.False(options.Schedules[1].Enabled);
        Assert.Empty(Errors(options));
    }

    [Fact]
    public void Timeouts_default_to_30_seconds_and_bind()
    {
        var unset = Bind(OneSchedule());
        Assert.Equal(30, unset.DefaultTimeoutSeconds);
        Assert.Null(unset.Schedules[0].TimeoutSeconds);

        var values = OneSchedule();
        values["Rubidium:DefaultTimeoutSeconds"] = "45";
        values["Rubidium:Schedules:0:TimeoutSeconds"] = "300";
        var options = Bind(values);

        Assert.Equal(45, options.DefaultTimeoutSeconds);
        Assert.Equal(300, options.Schedules[0].TimeoutSeconds);
        Assert.Empty(Errors(options));
    }

    [Theory]
    [InlineData("10")]
    [InlineData("0")]
    [InlineData("3601")]
    public void Timeouts_outside_11_to_3600_seconds_fail(string seconds)
    {
        var values = OneSchedule();
        values["Rubidium:DefaultTimeoutSeconds"] = seconds;
        values["Rubidium:Schedules:0:TimeoutSeconds"] = seconds;

        Assert.Equal(
            [
                $"Rubidium:DefaultTimeoutSeconds {seconds} must be between 11 and 3600 seconds (more than the 10-second connect timeout).",
                $"Schedule 'ping': TimeoutSeconds {seconds} must be between 11 and 3600 seconds (more than the 10-second connect timeout).",
            ],
            Errors(Bind(values)));
    }

    [Fact]
    public void The_minimum_timeout_is_longer_than_the_connect_timeout()
    {
        Assert.True(TimeSpan.FromSeconds(Rubidium.Scheduling.Schedule.MinTimeoutSeconds) > Http.ActionInvoker.ConnectTimeout);
        Assert.Equal(11, Rubidium.Scheduling.Schedule.MinTimeoutSeconds);
    }

    [Theory]
    [InlineData("11")]
    [InlineData("3600")]
    public void Timeouts_at_the_limits_are_valid(string seconds)
    {
        var values = OneSchedule();
        values["Rubidium:DefaultTimeoutSeconds"] = seconds;
        values["Rubidium:Schedules:0:TimeoutSeconds"] = seconds;

        Assert.Empty(Errors(Bind(values)));
    }

    [Fact]
    public void No_schedules_is_valid()
    {
        Assert.Empty(Errors(Bind([])));
    }

    [Fact]
    public void Only_disabled_schedules_is_valid()
    {
        var values = OneSchedule();
        values["Rubidium:Schedules:0:Enabled"] = "false";

        Assert.Empty(Errors(Bind(values)));
    }

    [Fact]
    public void Every_problem_in_a_schedule_is_reported_with_its_name()
    {
        var values = OneSchedule(cron: "61 * * * *", url: "ftp://host/file");
        values["Rubidium:Schedules:0:TimeZone"] = "Mars/Olympus";

        var errors = Errors(Bind(values));

        Assert.Equal(3, errors.Count);
        Assert.All(errors, e => Assert.StartsWith("Schedule 'ping':", e));
        Assert.Contains(errors, e => e.Contains("Cron '61 * * * *'"));
        Assert.Contains(errors, e => e.Contains("ftp://host/file"));
        Assert.Contains(errors, e => e.Contains("Mars/Olympus"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/relative/path")]
    [InlineData("not a url")]
    public void Url_must_be_absolute_http(string url)
    {
        Assert.Single(Errors(Bind(OneSchedule(url: url))));
    }

    [Fact]
    public void Missing_name_is_reported_by_index()
    {
        var values = OneSchedule();
        values["Rubidium:Schedules:1:Cron"] = "* * * * *";
        values["Rubidium:Schedules:1:Url"] = "http://localhost/";

        Assert.Equal(["Rubidium:Schedules:1: Name is required."], Errors(Bind(values)));
    }

    [Fact]
    public void Duplicate_names_fail_ignoring_case()
    {
        var values = OneSchedule();
        values["Rubidium:Schedules:1:Name"] = "PING";
        values["Rubidium:Schedules:1:Cron"] = "* * * * *";
        values["Rubidium:Schedules:1:Url"] = "http://localhost/";

        Assert.Contains(Errors(Bind(values)), e => e.Contains("used more than once"));
    }

    [Fact]
    public void Disabled_schedule_only_needs_a_name()
    {
        var values = OneSchedule();
        values["Rubidium:Schedules:1:Name"] = "parked";
        values["Rubidium:Schedules:1:Cron"] = "not cron";
        values["Rubidium:Schedules:1:Enabled"] = "false";

        Assert.Empty(Errors(Bind(values)));
    }

    [Fact]
    public void Bad_defaults_and_logging_settings_fail()
    {
        var values = OneSchedule();
        values["Rubidium:DefaultTimeZone"] = "Nowhere";
        values["Rubidium:Logging:Directory"] = " ";
        values["Rubidium:Logging:RetainedFileCount"] = "0";
        values["Rubidium:Logging:FileSizeLimitMB"] = "0";

        var errors = Errors(Bind(values));

        Assert.Contains(errors, e => e.Contains("DefaultTimeZone"));
        Assert.Contains(errors, e => e.Contains("Logging:Directory"));
        Assert.Contains(errors, e => e.Contains("RetainedFileCount"));
        Assert.Contains(errors, e => e.Contains("FileSizeLimitMB"));
    }

    [Fact]
    public void Invalid_default_time_zone_is_reported_once_not_repeated_per_schedule()
    {
        var values = OneSchedule();
        values["Rubidium:DefaultTimeZone"] = "Nowhere";
        values["Rubidium:Schedules:1:Name"] = "second";
        values["Rubidium:Schedules:1:Cron"] = "*/5 * * * *";
        values["Rubidium:Schedules:1:Url"] = "http://localhost/second";

        Assert.Equal(["Rubidium:DefaultTimeZone 'Nowhere' is not a known time zone."], Errors(Bind(values)));
    }

    [Fact]
    public void Seed_is_required()
    {
        var values = OneSchedule();
        values["Rubidium:Seed"] = "";

        Assert.Equal(["Rubidium:Seed is required: 32 base32 characters (A-Z, 2-7)."], Errors(Bind(values)));
    }

    [Theory]
    [InlineData("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJ")]    // 31 characters
    [InlineData("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQA")]  // 33 characters
    [InlineData("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJ1")]   // 1 is not base32
    [InlineData("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJ=")]
    public void Seed_must_be_32_base32_characters_and_is_not_echoed(string seed)
    {
        var values = OneSchedule();
        values["Rubidium:Seed"] = seed;

        var error = Assert.Single(Errors(Bind(values)));
        Assert.StartsWith("Rubidium:Seed must be exactly 32 base32 characters", error);
        Assert.DoesNotContain("GEZDGNBV", error);
    }

    [Fact]
    public void Lowercase_seed_is_accepted()
    {
        var values = OneSchedule();
        values["Rubidium:Seed"] = TestSeed.Value.ToLowerInvariant();

        Assert.Empty(Errors(Bind(values)));
    }

    [Fact]
    public void Unknown_setting_throws_invalid_configuration()
    {
        var values = OneSchedule();
        values["Rubidium:Schedules:0:TimoutSeconds"] = "60";

        var ex = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() => Bind(values));
        Assert.Contains("TimoutSeconds", ex.Message);
    }

    [Fact]
    public void Shipped_appsettings_is_valid_and_runs_nothing()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        var options = new RubidiumOptions();
        new ConfigurationBuilder().AddJsonFile(path).Build().GetSection(RubidiumOptions.SectionName).Bind(options);

        // Valid as shipped: a seed and no schedules, so a fresh install starts and runs idle. Schedules belong in
        // the server settings file; any here would merge with those by position.
        Assert.Empty(Errors(options));
        Assert.Empty(options.Schedules);
    }
}
