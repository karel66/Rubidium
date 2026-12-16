using System.Net.Http.Headers;

namespace Rubidium.Authentication;

/// <summary>
/// Adds "Authorization: TOTP &lt;code&gt;" to every request as it is sent. A code is valid for one second only, so it
/// is made here, as late as possible, and each retry gets a fresh one.
/// </summary>
public sealed class TotpAuthorizationHandler(Totp totp) : DelegatingHandler
{
    public const string Scheme = "TOTP";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue(Scheme, totp.Current());
        return base.SendAsync(request, cancellationToken);
    }
}
