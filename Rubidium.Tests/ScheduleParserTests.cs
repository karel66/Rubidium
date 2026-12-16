using Rubidium.Options;
using Rubidium.Scheduling;

namespace Rubidium.Tests;

public class ScheduleParserTests
{
    private static Schedule Parse(string cron, string? timeZone = "UTC", int? timeoutSeconds = null, RubidiumOptions? defaults = null)
    {
        var options = new ScheduleOptions { Name = " job ", Cron = cron, Url = "https://app.local/run?x=1", TimeZone = timeZone, TimeoutSeconds = timeoutSeconds };
        Assert.True(ScheduleParser.TryParse(options, defaults ?? new RubidiumOptions(), out var schedule, out var errors), string.Join(" ", errors));
        return schedule;
    }

    [Fact]
    public void Five_fields_have_minute_precision()
    {
        var schedule = Parse("0 2 * * *");

        Assert.Equal(new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero),
            schedule.GetNextOccurrence(new DateTimeOffset(2026, 12, 8, 14, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void Six_fields_start_with_seconds()
    {
        var schedule = Parse("*/30  *  * * * *");

        Assert.Equal(new DateTimeOffset(2026, 12, 8, 12, 0, 30, TimeSpan.Zero),
            schedule.GetNextOccurrence(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void Macros_are_accepted()
    {
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero),
            Parse("@daily").GetNextOccurrence(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void Occurrences_follow_the_schedule_time_zone_across_daylight_saving()
    {
        // Tallinn is UTC+2 in winter and UTC+3 in summer; 02:00 local stays 02:00 local.
        var schedule = Parse("0 2 * * *", timeZone: "Europe/Tallinn");

        Assert.Equal(TimeSpan.FromHours(2), schedule.GetNextOccurrence(new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero))!.Value.Offset);
        Assert.Equal(TimeSpan.FromHours(3), schedule.GetNextOccurrence(new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero))!.Value.Offset);
    }

    [Fact]
    public void A_time_skipped_by_the_spring_change_runs_right_after_it()
    {
        // Tallinn, 29 March 2026: clocks go from 03:00 to 04:00, so 03:30 doesn't exist that day.
        var schedule = Parse("30 3 * * *", timeZone: "Europe/Tallinn");

        Assert.Equal(new DateTimeOffset(2026, 3, 29, 4, 0, 0, TimeSpan.FromHours(3)),
            schedule.GetNextOccurrence(new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void A_time_repeated_by_the_autumn_change_runs_once_and_intervals_keep_going()
    {
        // Tallinn, 25 October 2026: clocks go from 04:00 back to 03:00, so 03:00-03:59 happens twice.
        var from = new DateTimeOffset(2026, 10, 24, 23, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 10, 25, 2, 0, 0, TimeSpan.Zero); // 3 real hours: 02:00, 03:xx twice

        var fixedTime = Parse("30 3 * * *", timeZone: "Europe/Tallinn");
        var interval = Parse("*/30 * * * *", timeZone: "Europe/Tallinn");

        Assert.Single(fixedTime.Cron.GetOccurrences(from, to, fixedTime.TimeZone));
        Assert.Equal(6, interval.Cron.GetOccurrences(from, to, interval.TimeZone).Count());
    }

    [Fact]
    public void Defaults_fill_in_time_zone_and_timeout()
    {
        var schedule = Parse("* * * * *", timeZone: null, defaults: new RubidiumOptions { DefaultTimeZone = "UTC", DefaultTimeoutSeconds = 42 });

        Assert.Equal(TimeZoneInfo.Utc, schedule.TimeZone);
        Assert.Equal(TimeSpan.FromSeconds(42), schedule.Timeout);
        Assert.Equal("job", schedule.Name);
        Assert.Equal(new Uri("https://app.local/run?x=1"), schedule.Url);
    }

    [Fact]
    public void Schedule_values_override_defaults()
    {
        var schedule = Parse("* * * * *", timeZone: "FLE Standard Time", timeoutSeconds: 15);

        Assert.NotEqual(TimeZoneInfo.Utc, schedule.TimeZone);
        Assert.Equal(TimeSpan.FromSeconds(15), schedule.Timeout);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("local")]
    public void Empty_or_local_time_zone_is_server_local(string? id)
    {
        Assert.True(Schedule.TryParseTimeZone(id, out var zone));
        Assert.Equal(TimeZoneInfo.Local, zone);
    }

    [Fact]
    public void ParseAll_returns_enabled_schedules_and_counts_disabled()
    {
        var options = new RubidiumOptions
        {
            Schedules =
            [
                new() { Name = "a", Cron = "* * * * *", Url = "http://localhost/a" },
                new() { Name = "off", Enabled = false },
                new() { Name = "b", Cron = "* * * * *", Url = "http://localhost/b" },
            ],
        };

        var result = ScheduleParser.ParseAll(options);

        Assert.Equal(["a", "b"], result.Schedules.Enabled.Select(s => s.Name));
        Assert.Equal(1, result.Schedules.DisabledCount);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void ParseAll_reports_errors_in_configuration_order()
    {
        var options = new RubidiumOptions
        {
            Schedules =
            [
                new() { Cron = "* * * * *", Url = "http://localhost/" },
                new() { Name = "x", Cron = "bad", Url = "http://localhost/x" },
                new() { Name = "y", Enabled = false },
                new() { Name = "X", Cron = "* * * * *", Url = "http://a/" },
            ],
        };
        Assert.False(Schedule.TryParseCron("bad", out _, out var cronError));

        Assert.Equal(
            ["Rubidium:Schedules:0: Name is required.", $"Schedule 'x': {cronError}", "Schedule name 'x' is used more than once."],
            ScheduleParser.ParseAll(options).Errors);
    }

    [Theory]
    [InlineData("Mars/Base", 30, "Rubidium:DefaultTimeZone 'Mars/Base' is not a known time zone.")]
    [InlineData("UTC", 5, "Rubidium:DefaultTimeoutSeconds 5 must be between 11 and 3600 seconds (more than the 10-second connect timeout).")]
    public void ParseAll_reports_an_invalid_default_instead_of_silently_dropping_schedules(string zone, int timeout, string expected)
    {
        var options = new RubidiumOptions
        {
            DefaultTimeZone = zone,
            DefaultTimeoutSeconds = timeout,
            Schedules = [new() { Name = "a", Cron = "* * * * *", Url = "http://localhost/a" }],
        };

        var result = ScheduleParser.ParseAll(options);

        Assert.Empty(result.Schedules.Enabled);
        Assert.Equal([expected], result.Errors);
    }
}
