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
}
