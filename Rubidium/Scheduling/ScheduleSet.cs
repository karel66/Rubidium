namespace Rubidium.Scheduling;

/// <summary>The schedules to run, parsed and validated, and how many were left out because they are disabled.</summary>
public sealed record ScheduleSet(IReadOnlyList<Schedule> Enabled, int DisabledCount);
