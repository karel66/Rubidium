using Cronos;
using Rubidium.Scheduling;

namespace Rubidium.Tests;

public class ScheduleTests
{
    [Theory]
    [InlineData("http://app.local/run", "http://app.local/run")]
    [InlineData("https://app.local:8443/jobs/sync", "https://app.local:8443/jobs/sync")]
    [InlineData("https://user:secret@app.local/run", "https://app.local/run")]
    [InlineData("https://app.local/run?apiKey=abc123", "https://app.local/run?apiKey=***")]
    [InlineData("https://app.local/run?a=1&b=&c", "https://app.local/run?a=***&b=***&***")]
    [InlineData("https://app.local/run?abc123token", "https://app.local/run?***")]
    [InlineData("https://app.local/run#section", "https://app.local/run")]
    public void Redact_removes_what_may_hold_secrets(string url, string expected)
    {
        Assert.Equal(expected, Schedule.Redact(new Uri(url)));
    }

    [Fact]
    public void Constructor_enforces_schedule_invariants()
    {
        var cron = CronExpression.Parse("* * * * *");
        var url = new Uri("https://app.local/run");
        var timeout = TimeSpan.FromSeconds(30);

        Assert.Throws<ArgumentException>(() => new Schedule(" ", "* * * * *", cron, url, TimeZoneInfo.Utc, timeout));
        Assert.Throws<ArgumentException>(() => new Schedule("job", "* * * * *", cron, new Uri("/relative", UriKind.Relative), TimeZoneInfo.Utc, timeout));
        Assert.Throws<ArgumentException>(() => new Schedule("job", "* * * * *", cron, new Uri("ftp://app.local/file"), TimeZoneInfo.Utc, timeout));
        Assert.Throws<ArgumentException>(() => new Schedule("job", "* * * * *", cron, url, TimeZoneInfo.Utc, TimeSpan.Zero));
    }

    [Fact]
    public void A_with_copy_cannot_remove_the_cron_text_or_time_zone()
    {
        var schedule = new Schedule("job", "* * * * *", CronExpression.Parse("* * * * *"), new Uri("https://app.local/run"),
            TimeZoneInfo.Utc, TimeSpan.FromSeconds(30));

        Assert.Throws<ArgumentNullException>(() => schedule with { CronText = null! });
        Assert.Throws<ArgumentNullException>(() => schedule with { Cron = null! });
        Assert.Throws<ArgumentNullException>(() => schedule with { TimeZone = null! });
    }

    [Fact]
    public void Timeout_must_be_within_the_allowed_range()
    {
        var cron = CronExpression.Parse("* * * * *");
        var url = new Uri("https://app.local/run");
        Schedule Make(int seconds) => new("job", "* * * * *", cron, url, TimeZoneInfo.Utc, TimeSpan.FromSeconds(seconds));

        Assert.Throws<ArgumentException>(() => Make(10));
        Assert.Throws<ArgumentException>(() => Make(3601));
        Assert.Throws<ArgumentException>(() => Make(30) with { Timeout = TimeSpan.FromSeconds(10) });
        Assert.Throws<ArgumentException>(() => Make(30) with { Timeout = TimeSpan.FromSeconds(3601) });
        Assert.Equal(TimeSpan.FromSeconds(11), Make(11).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(3600), Make(3600).Timeout);
    }
}
