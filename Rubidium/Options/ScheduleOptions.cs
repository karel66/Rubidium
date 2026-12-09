namespace Rubidium.Options;

public sealed class ScheduleOptions
{
    /// <summary>Unique name, used in log lines and as the thread name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Crontab expression: 5 fields (minute precision) or 6 fields (first field is seconds).</summary>
    public string Cron { get; set; } = "";

    /// <summary>Absolute http or https URL that is called with GET.</summary>
    public string Url { get; set; } = "";

    /// <summary>Overrides <see cref="RubidiumOptions.DefaultTimeZone"/>.</summary>
    public string? TimeZone { get; set; }

    /// <summary>Overrides <see cref="RubidiumOptions.DefaultTimeoutSeconds"/>.</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>Disabled schedules are not started and only need a Name.</summary>
    public bool Enabled { get; set; } = true;
}
