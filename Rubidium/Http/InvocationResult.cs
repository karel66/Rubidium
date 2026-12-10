using System.Net;

namespace Rubidium.Http;

/// <param name="StatusCode">Null when no response arrived (timeout, connection error).</param>
/// <param name="Error">Why the call failed; null on success.</param>
/// <param name="TimedOut">
/// The call failed because no response came in time. The target may still be working on it, so it isn't retried.
/// </param>
public sealed record InvocationResult(bool IsSuccess, HttpStatusCode? StatusCode, TimeSpan Duration, string? Error, bool TimedOut = false);
