using Rubidium.Http;

namespace Rubidium.Scheduling;

/// <summary>
/// When to retry a failed call: every <see cref="Interval"/> until it succeeds, as long as the retry can finish
/// (time out at the latest) before the next scheduled run, which otherwise takes over. A timed-out call isn't
/// retried: the target may still be working on it.
/// </summary>
public static class RetryPolicy
{
    /// <summary>Wait between a failed call and its retry.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Extra room a retry must leave before the next run, beyond the call's timeout: the retry can start a little
    /// late and a timeout can arrive a little late.
    /// </summary>
    public static readonly TimeSpan Margin = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The time to retry at, or null for no retry (success, timeout, or no room before <paramref name="next"/>).
    /// </summary>
    /// <param name="result">The call's result; null if it threw an unexpected exception, which counts as a failure.</param>
    /// <param name="now">When the call ended.</param>
    /// <param name="next">The next scheduled run; null if there is none.</param>
    /// <param name="timeout">How long the retry may take.</param>
    public static DateTimeOffset? RetryAt(InvocationResult? result, DateTimeOffset now, DateTimeOffset? next, TimeSpan timeout)
    {
        if (result is { IsSuccess: true } or { TimedOut: true })
            return null;

        var retryAt = now + Interval;
        return next is null || retryAt + timeout + Margin <= next ? retryAt : null;
    }
}
