using System.Diagnostics.CodeAnalysis;
using Cronos;
using Rubidium.Scheduling;

namespace Rubidium.Options;

/// <param name="Schedules">The enabled schedules that parsed; meaningful only when <paramref name="Errors"/> is empty.</param>
/// <param name="Errors">Every problem in the schedules, in configuration order, ready for the startup error list.</param>
public sealed record ScheduleParseResult(ScheduleSet Schedules, IReadOnlyList<string> Errors);

public static class ScheduleParser
{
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

    public static bool TryParse(ScheduleOptions options, RubidiumOptions defaults,
        [NotNullWhen(true)] out Schedule? schedule, out List<string> errors)
    {
        schedule = null;
        errors = [];

        if (string.IsNullOrWhiteSpace(options.Name))
            errors.Add("Name is required.");

        if (!TryParseCron(options.Cron, out var cron, out var cronError))
            errors.Add(cronError);

        if (string.IsNullOrWhiteSpace(options.Url))
            errors.Add("Url is required.");
        else if (!Uri.TryCreate(options.Url.Trim(), UriKind.Absolute, out var parsedUrl)
                 || (parsedUrl.Scheme != Uri.UriSchemeHttp && parsedUrl.Scheme != Uri.UriSchemeHttps))
            errors.Add($"Url '{options.Url}' must be an absolute http or https URL.");

        var zoneId = string.IsNullOrWhiteSpace(options.TimeZone) ? defaults.DefaultTimeZone : options.TimeZone;
        if (!TryParseTimeZone(zoneId, out var timeZone))
            errors.Add($"TimeZone '{zoneId}' is not a known time zone.");

        // An invalid default is reported once, as Rubidium:DefaultTimeoutSeconds, not again for every schedule.
        if (options.TimeoutSeconds is { } timeoutSeconds && !IsValidTimeout(timeoutSeconds))
            errors.Add($"TimeoutSeconds {timeoutSeconds} {TimeoutRule}");

        if (errors.Count > 0)
            return false;

        schedule = new Schedule(options.Name.Trim(), options.Cron.Trim(), cron!, new Uri(options.Url.Trim()), timeZone!,
            TimeSpan.FromSeconds(options.TimeoutSeconds ?? defaults.DefaultTimeoutSeconds));
        return true;
    }

    public static bool IsValidTimeout(int seconds) =>
        seconds >= RubidiumOptions.MinTimeoutSeconds && seconds <= RubidiumOptions.MaxTimeoutSeconds;

    /// <summary>Error text for a timeout outside the allowed range, after the setting's name.</summary>
    public static string TimeoutRule =>
        $"must be between {RubidiumOptions.MinTimeoutSeconds} and {RubidiumOptions.MaxTimeoutSeconds} seconds "
        + $"(more than the {Http.ActionInvoker.ConnectTimeout.TotalSeconds:0}-second connect timeout).";

    /// <summary>
    /// Parses every schedule once, for both validation and running: the enabled ones that are valid, plus every
    /// error (a missing name, an invalid enabled schedule, a name used twice). A disabled schedule only needs a name.
    /// No schedules, or none enabled, is allowed: the service then runs idle (SchedulerService logs a warning).
    /// </summary>
    public static ScheduleParseResult ParseAll(RubidiumOptions options)
    {
        var enabled = new List<Schedule>();
        var errors = new List<string>();
        for (var i = 0; i < options.Schedules.Count; i++)
        {
            var scheduleOptions = options.Schedules[i];
            if (string.IsNullOrWhiteSpace(scheduleOptions.Name))
            {
                errors.Add($"Rubidium:Schedules:{i}: Name is required.");
                continue;
            }
            if (!scheduleOptions.Enabled)
                continue;
            if (TryParse(scheduleOptions, options, out var schedule, out var scheduleErrors))
                enabled.Add(schedule);
            else
                errors.AddRange(scheduleErrors.Select(e => $"Schedule '{scheduleOptions.Name}': {e}"));
        }

        var duplicates = options.Schedules
            .Where(s => !string.IsNullOrWhiteSpace(s.Name))
            .GroupBy(s => s.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key);
        errors.AddRange(duplicates.Select(d => $"Schedule name '{d}' is used more than once."));

        var disabled = options.Schedules.Count(s => !s.Enabled);
        return new ScheduleParseResult(new ScheduleSet(enabled, disabled), errors);
    }
}
