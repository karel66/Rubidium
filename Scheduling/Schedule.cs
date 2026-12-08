using Cronos;

namespace Rubidium.Scheduling;

/// <summary>A schedule from configuration, parsed and with defaults applied.</summary>
public sealed record Schedule(string Name, string CronText, CronExpression Cron, Uri Url, TimeZoneInfo TimeZone, TimeSpan Timeout)
{
    /// <summary>First occurrence strictly after <paramref name="after"/>, or null if the expression never fires again.</summary>
    public DateTimeOffset? GetNextOccurrence(DateTimeOffset after) => Cron.GetNextOccurrence(after, TimeZone);

    public override string ToString() => $"{Name} ({CronText} -> {Url})";
}
