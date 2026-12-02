using System.Net;

namespace ModelArtifacts;

internal static class ArtifactHttp
{
    internal static HttpClient CreateClient() => new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static void ValidateUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArtifactSourceException("Artifact HTTP URLs must use HTTP or HTTPS and must not contain credentials.");
    }

    internal static string Origin(Uri uri)
    {
        ValidateUri(uri);
        return uri.GetLeftPart(UriPartial.Authority);
    }

    internal static async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri uri, Action<HttpRequestMessage> headers, CancellationToken cancellationToken)
    {
        ValidateUri(uri);
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            headers(request);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;
            try
            {
                if (hop >= 10 || response.Headers.Location is null)
                    throw new ArtifactSourceException("Artifact HTTP redirect is missing a target or exceeds ten hops.");
                var next = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(uri, response.Headers.Location);
                ValidateUri(next);
                if (uri.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                    throw new ArtifactSourceException("Artifact HTTP redirects must not downgrade HTTPS to HTTP.");
                uri = next;
            }
            finally { response.Dispose(); }
        }
    }
}
