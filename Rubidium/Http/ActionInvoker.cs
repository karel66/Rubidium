namespace Rubidium.Http;

/// <summary>
/// Calls an action URL with GET asynchronously.
/// A 2xx status is success; anything else (including 3xx redirects, which are never followed so Authorization is never
/// dropped), a timeout or a connection error is a failure. Never throws for HTTP/transport problems; throws
/// <see cref="OperationCanceledException"/> when <c>stopping</c> is cancelled, and lets unexpected non-HTTP bugs propagate.
/// Authentication is not its concern: the "Rubidium" client's handler pipeline signs each request (see Startup).
/// </summary>
public sealed class ActionInvoker(IHttpClientFactory httpClientFactory, TimeProvider timeProvider) : IActionInvoker
{
    public const string HttpClientName = "Rubidium";

    /// <summary>
    /// How long connecting (DNS lookup, TCP and TLS) may take, within the call's timeout (which validation keeps
    /// longer). A call that fails here never reached the server, so unlike a timeout it is safe to retry. Set on the
    /// handler by <see cref="CreatePrimaryHandler"/>.
    /// </summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The handler behind the "Rubidium" client. A short connect timeout makes an unreachable server a retried
    /// failure instead of a timeout, and disabling auto-redirect ensures the Authorization header is never silently stripped.
    /// </summary>
    public static SocketsHttpHandler CreatePrimaryHandler() =>
        new() { ConnectTimeout = ConnectTimeout, AllowAutoRedirect = false };

    /// <param name="url">The action URL.</param>
    /// <param name="timeout">How long the call may take to return its response headers.</param>
    /// <param name="stopping">Cancelled when the service stops.</param>
    public async Task<InvocationResult> InvokeAsync(Uri url, TimeSpan timeout, CancellationToken stopping)
    {
        var started = timeProvider.GetTimestamp();
        using var timeoutSource = new CancellationTokenSource(timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, timeoutSource.Token);

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            // Only the status matters, so the body is never read.
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .ConfigureAwait(false);

            var elapsed = timeProvider.GetElapsedTime(started);
            return response.IsSuccessStatusCode
                ? new InvocationResult(true, response.StatusCode, elapsed, null)
                : new InvocationResult(false, response.StatusCode, elapsed, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd());
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
            return new InvocationResult(false, null, timeProvider.GetElapsedTime(started),
                $"Timed out after {timeout.TotalSeconds:0.#} s", TimedOut: true);
        }
        catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            // SocketsHttpHandler's ConnectTimeout: the request was never sent, so this is an ordinary failure.
            return new InvocationResult(false, null, timeProvider.GetElapsedTime(started),
                $"Could not connect within {ConnectTimeout.TotalSeconds:0.#} s");
        }
        catch (OperationCanceledException ex)
        {
            return new InvocationResult(false, null, timeProvider.GetElapsedTime(started), ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return new InvocationResult(false, null, timeProvider.GetElapsedTime(started), ex.Message);
        }
    }
}
