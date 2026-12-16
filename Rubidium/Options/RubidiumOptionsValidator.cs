using Microsoft.Extensions.Options;
using Rubidium.Authentication;
using Rubidium.Scheduling;

namespace Rubidium.Options;

/// <summary>Fails startup with every configuration problem listed, not just the first one.</summary>
public sealed class RubidiumOptionsValidator : IValidateOptions<RubidiumOptions>
{
    public ValidateOptionsResult Validate(string? name, RubidiumOptions options)
    {
        var errors = new List<string>(options.Logging.Validate());

        // The message never includes the value: it is a secret.
        if (string.IsNullOrWhiteSpace(options.Seed))
            errors.Add($"Rubidium:Seed is required: {RubidiumOptions.SeedLength} base32 characters (A-Z, 2-7).");
        else if (options.Seed.Length != RubidiumOptions.SeedLength || !Base32.IsValid(options.Seed))
            errors.Add($"Rubidium:Seed must be exactly {RubidiumOptions.SeedLength} base32 characters (A-Z, 2-7), without spaces or '='.");

        if (!ScheduleParser.TryParseTimeZone(options.DefaultTimeZone, out _))
            errors.Add($"Rubidium:DefaultTimeZone '{options.DefaultTimeZone}' is not a known time zone.");
        if (!ScheduleParser.IsValidTimeout(options.DefaultTimeoutSeconds))
            errors.Add($"Rubidium:DefaultTimeoutSeconds {options.DefaultTimeoutSeconds} {ScheduleParser.TimeoutRule}");

        // No schedules, or none enabled, is allowed: the service then runs idle (SchedulerService logs a warning).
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
