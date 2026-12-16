using Microsoft.Extensions.Options;
using Rubidium.Authentication;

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

        errors.AddRange(ScheduleParser.ParseAll(options).Errors);

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
