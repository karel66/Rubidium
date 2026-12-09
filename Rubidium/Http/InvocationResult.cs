using System.Net;

namespace Rubidium.Http;

/// <param name="StatusCode">Null when no response arrived (timeout, connection error).</param>
/// <param name="Error">Why the call failed; null on success.</param>
public sealed record InvocationResult(bool IsSuccess, HttpStatusCode? StatusCode, TimeSpan Duration, string? Error);
