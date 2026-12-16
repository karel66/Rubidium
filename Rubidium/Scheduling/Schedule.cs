using Cronos;

namespace Rubidium.Scheduling;

/// <summary>A schedule from configuration, parsed and with defaults applied.</summary>
/// <param name="Timeout">How long a call may take to return its response headers.</param>
public sealed record Schedule(string Name, string CronText, CronExpression Cron, Uri Url, TimeZoneInfo TimeZone, TimeSpan Timeout)
{
    /// <summary>The URL as written to logs: no user info or fragment, query values masked. See <see cref="Redact"/>.</summary>
    public string LogUrl => Redact(Url); // computed, not stored: a `with` copy that changes Url must not keep the old value

    /// <summary>First occurrence strictly after <paramref name="after"/>, or null if the expression never fires again.</summary>
    public DateTimeOffset? GetNextOccurrence(DateTimeOffset after) => Cron.GetNextOccurrence(after, TimeZone);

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
