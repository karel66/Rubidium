using System.Net;
using Microsoft.Extensions.Time.Testing;
using Rubidium.Authentication;
using Rubidium.Tests.Support;

namespace Rubidium.Tests;

public class TotpAuthorizationHandlerTests
{
    [Fact]
    public async Task Each_request_gets_the_code_for_the_moment_it_is_sent()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        Assert.True(Totp.TryCreate(TestSeed.Value, time, out var totp, out _));
        var sent = new List<HttpRequestMessage>();
        using var invoker = new HttpMessageInvoker(new TotpAuthorizationHandler(totp) { InnerHandler = new Recorder(sent) });
        var key = Base32.Decode(TestSeed.Value);

        using (await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://app.local/run"), ct)) { }
        time.Advance(TimeSpan.FromSeconds(1));
        using (await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://app.local/run"), ct)) { }

        var seconds = time.GetUtcNow().ToUnixTimeSeconds();
        Assert.Collection(sent,
            r => AssertAuthorization(r, Totp.Compute(key, seconds - 1)),
            r => AssertAuthorization(r, Totp.Compute(key, seconds)));

        static void AssertAuthorization(HttpRequestMessage request, string code)
        {
            Assert.Equal("TOTP", request.Headers.Authorization?.Scheme);
            Assert.Equal(code, request.Headers.Authorization?.Parameter);
        }
    }

    private sealed class Recorder(List<HttpRequestMessage> sent) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
