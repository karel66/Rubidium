using System.Diagnostics.CodeAnalysis;
using Rubidium.Http;
using Rubidium.Scheduling;

namespace Rubidium.Options;

/// <param name="Schedules">The enabled schedules that parsed; meaningful only when <paramref name="Errors"/> is empty.</param>
/// <param name="Errors">Every problem in the schedules, in configuration order, ready for the startup error list.</param>
public sealed record ScheduleParseResult(ScheduleSet Schedules, IReadOnlyList<string> Errors);

public static class ScheduleParser
{
    /// <summary>
    /// Parses one schedule. An invalid default time zone or timeout makes a schedule that relies on it fail without
    /// an error of its own: <see cref="ParseAll"/> reports the default once instead.
    /// </summary>
    public static bool TryParse(ScheduleOptions options, RubidiumOptions defaults,
        [NotNullWhen(true)] out Schedule? schedule, out List<string> errors)
    {
        schedule = null;
        errors = [];

        if (string.IsNullOrWhiteSpace(options.Name))
            errors.Add("Name is required.");

        if (!Schedule.TryParseCron(options.Cron, out var cron, out var cronError))
            errors.Add(cronError);

        Uri? parsedUrl = null;
        if (string.IsNullOrWhiteSpace(options.Url))
            errors.Add("Url is required.");
        else if (!Uri.TryCreate(options.Url.Trim(), UriKind.Absolute, out parsedUrl) || !Schedule.IsHttpUrl(parsedUrl))
            errors.Add($"Url '{options.Url}' must be an absolute http or https URL.");

        // Invalid defaults are reported once at Rubidium:DefaultTimeZone / Rubidium:DefaultTimeoutSeconds, not repeated per schedule.
        TimeZoneInfo? timeZone;
        if (!string.IsNullOrWhiteSpace(options.TimeZone))
        {
            if (!Schedule.TryParseTimeZone(options.TimeZone, out timeZone))
                errors.Add($"TimeZone '{options.TimeZone}' is not a known time zone.");
        }
        else
        {
            Schedule.TryParseTimeZone(defaults.DefaultTimeZone, out timeZone);
        }

        if (options.TimeoutSeconds is { } explicitTimeout && !ActionInvoker.IsValidTimeout(explicitTimeout))
            errors.Add($"TimeoutSeconds {explicitTimeout} {ActionInvoker.TimeoutRule}");

        var effectiveTimeout = options.TimeoutSeconds ?? defaults.DefaultTimeoutSeconds;
        if (errors.Count > 0 || timeZone is null || !ActionInvoker.IsValidTimeout(effectiveTimeout))
            return false;

        schedule = new Schedule(options.Name.Trim(), options.Cron.Trim(), cron!, parsedUrl!, timeZone,
            TimeSpan.FromSeconds(effectiveTimeout));
        return true;
    }

    /// <summary>
    /// Parses every schedule once, for both validation and running: the enabled ones that are valid, plus every
    /// error (a missing name, an invalid enabled schedule, a name used twice). A disabled schedule only needs a name.
    /// No schedules, or none enabled, is allowed: the service then runs idle (SchedulerService logs a warning).
    /// </summary>
    public static ScheduleParseResult ParseAll(RubidiumOptions options)
    {
        var enabled = new List<Schedule>();
        var errors = new List<string>();

        // Reported once here, not for every schedule; TryParse then rejects the schedules that rely on them.
        if (!Schedule.TryParseTimeZone(options.DefaultTimeZone, out _))
            errors.Add($"Rubidium:DefaultTimeZone '{options.DefaultTimeZone}' is not a known time zone.");
        if (!ActionInvoker.IsValidTimeout(options.DefaultTimeoutSeconds))
            errors.Add($"Rubidium:DefaultTimeoutSeconds {options.DefaultTimeoutSeconds} {ActionInvoker.TimeoutRule}");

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
