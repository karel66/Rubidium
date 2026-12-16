using System.Runtime.CompilerServices;
using Rubidium.Authentication;
using Rubidium.Http;
using Rubidium.Scheduling;

namespace Rubidium.Options;

public sealed record ParsedRubidiumConfig(Totp? Totp, ScheduleSet Schedules, IReadOnlyList<string> Errors);

/// <summary>
/// Validates <see cref="RubidiumOptions"/> and constructs its domain objects (<see cref="Totp"/> and
/// <see cref="ScheduleSet"/>) once per options instance, shared between startup validation and DI resolution.
/// </summary>
public sealed class RubidiumConfigParser(TimeProvider timeProvider)
{
    private readonly ConditionalWeakTable<RubidiumOptions, ParsedRubidiumConfig> _cache = new();
    private int _parseCount;

    internal int ParseCount => Volatile.Read(ref _parseCount);

    public ParsedRubidiumConfig Parse(RubidiumOptions options) =>
        _cache.GetValue(options, Build);

    private ParsedRubidiumConfig Build(RubidiumOptions options)
    {
        Interlocked.Increment(ref _parseCount);
        var errors = new List<string>(options.Logging.Validate());

        if (!Totp.TryCreate(options.Seed, timeProvider, out var totp, out var seedError))
            errors.Add($"Rubidium:{seedError}");

        if (!Schedule.TryParseTimeZone(options.DefaultTimeZone, out _))
            errors.Add($"Rubidium:DefaultTimeZone '{options.DefaultTimeZone}' is not a known time zone.");
        if (!ActionInvoker.IsValidTimeout(options.DefaultTimeoutSeconds))
            errors.Add($"Rubidium:DefaultTimeoutSeconds {options.DefaultTimeoutSeconds} {ActionInvoker.TimeoutRule}");

        var scheduleResult = ScheduleParser.ParseAll(options);
        errors.AddRange(scheduleResult.Errors);

        return new ParsedRubidiumConfig(totp, scheduleResult.Schedules, errors);
    }
}
