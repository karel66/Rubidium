using Microsoft.Extensions.Options;
using Rubidium.Scheduling;

namespace Rubidium.Options;

/// <summary>Fails startup with every configuration problem listed, not just the first one.</summary>
public sealed class RubidiumOptionsValidator : IValidateOptions<RubidiumOptions>
{
    public ValidateOptionsResult Validate(string? name, RubidiumOptions options)
    {
        var errors = new List<string>(options.Logging.Validate());

        if (!ScheduleParser.TryParseTimeZone(options.DefaultTimeZone, out _))
            errors.Add($"Rubidium:DefaultTimeZone '{options.DefaultTimeZone}' is not a known time zone.");
        if (options.DefaultTimeoutSeconds < 1)
            errors.Add("Rubidium:DefaultTimeoutSeconds must be at least 1.");

        if (options.Schedules.Count == 0)
            errors.Add("Rubidium:Schedules must contain at least one schedule.");
        else if (!options.Schedules.Any(s => s.Enabled))
            errors.Add("Rubidium:Schedules has no enabled schedule.");

        for (var i = 0; i < options.Schedules.Count; i++)
        {
            var schedule = options.Schedules[i];
            if (string.IsNullOrWhiteSpace(schedule.Name))
            {
                errors.Add($"Rubidium:Schedules:{i}: Name is required.");
                continue;
            }
            if (schedule.Enabled && !ScheduleParser.TryParse(schedule, options, out _, out var scheduleErrors))
                errors.AddRange(scheduleErrors.Select(e => $"Schedule '{schedule.Name}': {e}"));
        }

        var duplicates = options.Schedules
            .Where(s => !string.IsNullOrWhiteSpace(s.Name))
            .GroupBy(s => s.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key);
        errors.AddRange(duplicates.Select(d => $"Schedule name '{d}' is used more than once."));

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
