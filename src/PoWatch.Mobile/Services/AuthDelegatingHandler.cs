using System.Net.Http.Headers;

namespace PoWatch.Mobile.Services;

/// <summary>
/// Adds the Entra bearer token when signed in with Microsoft. A Debug guest sign-in rides on the
/// API's guest cookie instead (the HttpClientHandler's CookieContainer), exactly like the web.
/// </summary>
public sealed class AuthDelegatingHandler(SecureSessionStore sessionStore, MobileConfig config) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { } uri
            && Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var apiBase)
            && string.Equals(uri.Host, apiBase.Host, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) || uri.IsLoopback))
        {
            var token = await sessionStore.GetBearerTokenAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
