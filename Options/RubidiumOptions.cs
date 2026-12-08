namespace Rubidium.Options;

public sealed class RubidiumOptions
{
    public const string SectionName = "Rubidium";

    /// <summary>Time zone for schedules that don't set their own: "Local", "UTC", or a Windows or IANA id.</summary>
    public string DefaultTimeZone { get; set; } = "Local";

    /// <summary>HTTP timeout for schedules that don't set their own.</summary>
    public int DefaultTimeoutSeconds { get; set; } = 100;

    public FileLoggingOptions Logging { get; set; } = new();

    public List<ScheduleOptions> Schedules { get; set; } = [];
}
