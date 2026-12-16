using System.Net;
using Microsoft.Extensions.Time.Testing;
using Rubidium.Authentication;
using Rubidium.Http;
using Rubidium.Tests.Support;

namespace Rubidium.Tests;

public class ActionInvokerTests
{
    private static readonly Uri Url = new("http://app.local/run");
    private static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(20);

    private readonly FakeTimeProvider _time = new();

    private IActionInvoker Invoker(StubHandler handler)
    {
        Assert.True(Totp.TryCreate(TestSeed.Value, _time, out var totp, out _));
        return new ActionInvoker(new StubFactory(handler), _time, totp!);
    }

    [Fact]
    public async Task Sends_a_totp_code_for_the_current_second_in_the_authorization_header()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK));
        var invoker = Invoker(handler);
        var key = Base32.Decode(TestSeed.Value);

        await invoker.InvokeAsync(Url, JobTimeout, ct);
        _time.Advance(TimeSpan.FromSeconds(1));
        await invoker.InvokeAsync(Url, JobTimeout, ct);

        var seconds = _time.GetUtcNow().ToUnixTimeSeconds();
        Assert.Collection(handler.Requests,
            r => AssertAuthorization(r, Totp.Compute(key, seconds - 1)),
            r => AssertAuthorization(r, Totp.Compute(key, seconds)));

        static void AssertAuthorization(HttpRequestMessage request, string code)
        {
            Assert.Equal("TOTP", request.Headers.Authorization?.Scheme);
            Assert.Equal(code, request.Headers.Authorization?.Parameter);
        }
    }

    [Fact]
    public async Task Sends_get_to_the_action_url()
    {
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await Invoker(handler).InvokeAsync(Url, JobTimeout, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Null(result.Error);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(Url, request.RequestUri);
    }

    [Fact]
    public async Task Duration_is_measured()
    {
        var handler = new StubHandler((_, _) =>
        {
            _time.Advance(TimeSpan.FromMilliseconds(250));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        var result = await Invoker(handler).InvokeAsync(Url, JobTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(TimeSpan.FromMilliseconds(250), result.Duration);
    }

    [Fact]
    public async Task Non_success_status_is_a_failure()
    {
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var result = await Invoker(handler).InvokeAsync(Url, JobTimeout, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Equal(HttpStatusCode.InternalServerError, result.StatusCode);
        Assert.Equal("HTTP 500 Internal Server Error", result.Error);
    }

    [Fact]
    public async Task Connect_timeout_is_an_ordinary_failure_not_a_timeout()
    {
        // What SocketsHttpHandler throws when ConnectTimeout elapses.
        var handler = new StubHandler((_, _) =>
            throw new TaskCanceledException("The operation was canceled.", new TimeoutException("A connection could not be established within the configured ConnectTimeout.")));

        var result = await Invoker(handler).InvokeAsync(Url, JobTimeout, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.False(result.TimedOut); // the request was never sent, so it is retried
        Assert.Equal("Could not connect within 10 s", result.Error);
    }

    [Fact]
    public async Task Transport_cancellation_other_than_stopping_or_timeout_is_a_retriable_failure()
    {
        var handler = new StubHandler((_, _) => throw new TaskCanceledException("Connection aborted."));

        var result = await Invoker(handler).InvokeAsync(Url, JobTimeout, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.False(result.TimedOut);
        Assert.Equal("Connection aborted.", result.Error);
    }

    [Fact]
    public async Task Non_http_exception_propagates_to_the_caller()
    {
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("bug"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Invoker(handler).InvokeAsync(Url, JobTimeout, CancellationToken.None));
    }

    [Fact]
    public void The_client_handler_has_the_connect_timeout()
    {
        using var handler = ActionInvoker.CreatePrimaryHandler();
        Assert.Equal(ActionInvoker.ConnectTimeout, handler.ConnectTimeout);
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task Connection_error_is_a_failure()
    {
        var handler = new StubHandler((_, _) => throw new HttpRequestException("No connection could be made."));

        var result = await Invoker(handler).InvokeAsync(Url, JobTimeout, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Null(result.StatusCode);
        Assert.Equal("No connection could be made.", result.Error);
    }

    [Fact]
    public async Task Timeout_is_a_failure()
    {
        using var started = new ManualResetEventSlim();
        var handler = new StubHandler((_, token) =>
        {
            started.Set();
            token.WaitHandle.WaitOne();
            token.ThrowIfCancellationRequested();
            return null!;
        });

        var invocation = Task.Run(() => Invoker(handler).InvokeAsync(Url, JobTimeout, CancellationToken.None), TestContext.Current.CancellationToken);
        Assert.True(started.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        _time.Advance(TimeSpan.FromSeconds(19));
        Assert.False(invocation.IsCompleted); // still waiting just before the schedule's 20-second timeout
        _time.Advance(TimeSpan.FromSeconds(1));
        var result = await invocation.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Null(result.StatusCode);
        Assert.Equal("Timed out after 20 s", result.Error);
        Assert.True(result.TimedOut);
    }

    [Fact]
    public async Task Stopping_cancels_the_request_and_throws()
    {
        using var started = new ManualResetEventSlim();
        using var stopping = new CancellationTokenSource();
        var handler = new StubHandler((_, token) =>
        {
            started.Set();
            token.WaitHandle.WaitOne();
            token.ThrowIfCancellationRequested();
            return null!;
        });

        var invocation = Task.Run(() => Invoker(handler).InvokeAsync(Url, JobTimeout, stopping.Token), TestContext.Current.CancellationToken);
        Assert.True(started.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await stopping.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.Run(() => respond(request, cancellationToken), CancellationToken.None);
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(ActionInvoker.HttpClientName, name);
            return new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }
}
