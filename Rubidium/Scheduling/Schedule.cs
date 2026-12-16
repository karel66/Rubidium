using System.Diagnostics.CodeAnalysis;
using Cronos;
using Rubidium.Http;

namespace Rubidium.Scheduling;

/// <summary>A schedule from configuration, parsed and with defaults applied.</summary>
public sealed record Schedule
{
    private readonly string _name = "";
    private readonly string _cronText = "";
    private readonly CronExpression _cron = null!;
    private readonly Uri _url = null!;
    private readonly TimeZoneInfo _timeZone = null!;
    private readonly TimeSpan _timeout;

    public Schedule(string Name, string CronText, CronExpression Cron, Uri Url, TimeZoneInfo TimeZone, TimeSpan Timeout)
    {
        this.Name = Name;
        this.CronText = CronText;
        this.Cron = Cron;
        this.Url = Url;
        this.TimeZone = TimeZone;
        this.Timeout = Timeout;
    }

    public string Name
    {
        get => _name;
        init => _name = !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException("Schedule name is required.", nameof(Name));
    }

    // The checks live in the setters, not the constructor, so a `with` copy can't skip them.
    public string CronText
    {
        get => _cronText;
        init => _cronText = value ?? throw new ArgumentNullException(nameof(CronText));
    }

    public CronExpression Cron
    {
        get => _cron;
        init => _cron = value ?? throw new ArgumentNullException(nameof(Cron));
    }

    public Uri Url
    {
        get => _url;
        init => _url = IsHttpUrl(value)
            ? value
            : throw new ArgumentException("Schedule URL must be an absolute http or https URL.", nameof(Url));
    }

    public TimeZoneInfo TimeZone
    {
        get => _timeZone;
        init => _timeZone = value ?? throw new ArgumentNullException(nameof(TimeZone));
    }

    /// <summary>
    /// One second more than <see cref="ActionInvoker.ConnectTimeout"/>: otherwise a slow connect would end as a timeout, which
    /// isn't retried, instead of as a connection error, which is.
    /// </summary>
    public static readonly int MinTimeoutSeconds = (int)Math.Ceiling(ActionInvoker.ConnectTimeout.TotalSeconds) + 1;

    public const int MaxTimeoutSeconds = 3600;

    public static bool IsValidTimeout(int seconds) =>
        seconds >= MinTimeoutSeconds && seconds <= MaxTimeoutSeconds;

    /// <summary>Error text for a timeout outside the allowed range, after the setting's name.</summary>
    public static string TimeoutRule =>
        $"must be between {MinTimeoutSeconds} and {MaxTimeoutSeconds} seconds "
        + $"(more than the {ActionInvoker.ConnectTimeout.TotalSeconds:0}-second connect timeout).";

    /// <summary>How long a call may take to return its response headers: whole seconds, see <see cref="TimeoutRule"/>.</summary>
    public TimeSpan Timeout
    {
        get => _timeout;
        init => _timeout = value >= TimeSpan.FromSeconds(MinTimeoutSeconds) && value <= TimeSpan.FromSeconds(MaxTimeoutSeconds)
            ? value
            : throw new ArgumentException($"Schedule timeout {value.TotalSeconds:0.###} s {TimeoutRule}", nameof(Timeout));
    }

    /// <summary>The URL as written to logs: no user info or fragment, query values masked. See <see cref="Redact"/>.</summary>
    public string LogUrl => Redact(Url); // computed, not stored: a `with` copy that changes Url must not keep the old value

    /// <summary>First occurrence strictly after <paramref name="after"/>, or null if the expression never fires again.</summary>
    public DateTimeOffset? GetNextOccurrence(DateTimeOffset after) => Cron.GetNextOccurrence(after, TimeZone);

    public static bool IsHttpUrl([NotNullWhen(true)] Uri? url) =>
        url is { IsAbsoluteUri: true } && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);

    /// <summary>"Local" (or empty) and "UTC" are shortcuts; anything else is a Windows or IANA time zone id.</summary>
    public static bool TryParseTimeZone(string? id, [NotNullWhen(true)] out TimeZoneInfo? timeZone)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Trim().Equals("Local", StringComparison.OrdinalIgnoreCase))
        {
            timeZone = TimeZoneInfo.Local;
            return true;
        }
        if (id.Trim().Equals("UTC", StringComparison.OrdinalIgnoreCase))
        {
            timeZone = TimeZoneInfo.Utc;
            return true;
        }
        return TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out timeZone);
    }

    /// <summary>6 fields means the first one is seconds; otherwise the standard 5-field format (or a macro like @daily).</summary>
    public static bool TryParseCron(string? text, [NotNullWhen(true)] out CronExpression? cron, [NotNullWhen(false)] out string? error)
    {
        cron = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Cron is required.";
            return false;
        }

        var fields = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var format = fields.Length == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard;
        try
        {
            cron = CronExpression.Parse(string.Join(' ', fields), format);
            error = null;
            return true;
        }
        catch (CronFormatException ex)
        {
            error = $"Cron '{text}' is invalid: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Removes what may hold secrets before a URL goes into a log file: the <c>user:password@</c> part is dropped
    /// and each query value is replaced with <c>***</c> (parameter names are kept so the line is still useful;
    /// a query part without <c>=</c> is masked whole).
    /// </summary>
    public static string Redact(Uri url)
    {
        var query = url.Query.TrimStart('?');
        if (query.Length > 0)
        {
            var parameters = query.Split('&').Select(p =>
            {
                var equals = p.IndexOf('=');
                return equals < 0 ? "***" : p[..(equals + 1)] + "***"; // a bare value may itself be a token
            });
            query = "?" + string.Join('&', parameters);
        }
        return $"{url.Scheme}://{url.Authority}{url.AbsolutePath}{query}";
    }

    public override string ToString() => $"{Name} ({CronText} -> {LogUrl})";
}
