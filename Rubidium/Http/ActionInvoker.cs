using System.Net.Http.Headers;
using Rubidium.Scheduling;

namespace Rubidium.Http;

/// <summary>
/// Calls a schedule's action URL with GET, synchronously, on the calling thread (each schedule has its own).
/// A 2xx status is success; anything else, a timeout or a connection error is a failure. Never throws for
/// HTTP problems; throws <see cref="OperationCanceledException"/> only when <c>stopping</c> is cancelled.
/// Each request carries "Authorization: TOTP &lt;code&gt;", generated just before it is sent.
/// </summary>
public sealed class ActionInvoker(IHttpClientFactory httpClientFactory, TimeProvider timeProvider, Totp totp)
{
    public const string HttpClientName = "Rubidium";
    public const string AuthorizationScheme = "TOTP";

    /// <summary>How long a call may take to return its response headers. Fixed for every schedule.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long connecting (DNS lookup, TCP and TLS) may take, within <see cref="Timeout"/>. A call that fails here
    /// never reached the server, so unlike a timeout it is safe to retry. Set on the handler in Startup.
    /// </summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    public InvocationResult Invoke(Schedule schedule, CancellationToken stopping)
    {
        var started = timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(Timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, timeout.Token);

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, schedule.Url);
            // A code is valid for one second only, so it is made as late as possible.
            request.Headers.Authorization = new AuthenticationHeaderValue(AuthorizationScheme, totp.Current());
            // Only the status matters, so the body is never read.
            using var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);

            var elapsed = timeProvider.GetElapsedTime(started);
            return response.IsSuccessStatusCode
                ? new InvocationResult(true, response.StatusCode, elapsed, null)
                : new InvocationResult(false, response.StatusCode, elapsed, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd());
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return new InvocationResult(false, null, timeProvider.GetElapsedTime(started),
                $"Timed out after {Timeout.TotalSeconds:0.#} s", TimedOut: true);
        }
        catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            // SocketsHttpHandler's ConnectTimeout: the request was never sent, so this is an ordinary failure.
            return new InvocationResult(false, null, timeProvider.GetElapsedTime(started),
                $"Could not connect within {ConnectTimeout.TotalSeconds:0.#} s");
        }
        catch (HttpRequestException ex)
        {
            return new InvocationResult(false, null, timeProvider.GetElapsedTime(started), ex.Message);
        }
    }
}
