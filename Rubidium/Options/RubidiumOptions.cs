using Rubidium.Logging;

namespace Rubidium.Options;

public sealed class RubidiumOptions
{
    public const string SectionName = "Rubidium";

    /// <summary>Time zone for schedules that don't set their own: "Local", "UTC", or a Windows or IANA id.</summary>
    public string DefaultTimeZone { get; set; } = "Local";

    /// <summary>
    /// How long a call may take to return its response headers, for schedules that don't set their own.
    /// Between <see cref="MinTimeoutSeconds"/> and <see cref="MaxTimeoutSeconds"/>.
    /// </summary>
    public int DefaultTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// One second more than <see cref="Http.ActionInvoker.ConnectTimeout"/>: otherwise a slow connect would end as a
    /// timeout, which isn't retried, instead of as a connection error, which is.
    /// </summary>
    public static readonly int MinTimeoutSeconds = (int)Math.Ceiling(Http.ActionInvoker.ConnectTimeout.TotalSeconds) + 1;

    public const int MaxTimeoutSeconds = 3600;

    /// <summary>
    /// TOTP secret: <see cref="SeedLength"/> base32 characters (A-Z, 2-7). Every call carries
    /// "Authorization: TOTP &lt;8-digit code&gt;" generated from it. Never logged.
    /// </summary>
    public string Seed { get; set; } = "";

    public const int SeedLength = 32;

    public FileLoggingOptions Logging { get; set; } = new();

    public List<ScheduleOptions> Schedules { get; set; } = [];
}
