using Rubidium.Logging;

namespace Rubidium.Options;

public sealed class RubidiumOptions
{
    public const string SectionName = "Rubidium";

    /// <summary>Time zone for schedules that don't set their own: "Local", "UTC", or a Windows or IANA id.</summary>
    public string DefaultTimeZone { get; set; } = "Local";

    /// <summary>How long a call may take to return its response headers, for schedules that don't set their own.</summary>
    public int DefaultTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// TOTP secret: 32 base32 characters (A-Z, 2-7). Every call carries
    /// "Authorization: TOTP &lt;8-digit code&gt;" generated from it. Never logged.
    /// </summary>
    public string Seed { get; set; } = "";

    public FileLoggingOptions Logging { get; set; } = new();

    public List<ScheduleOptions> Schedules { get; set; } = [];
}
