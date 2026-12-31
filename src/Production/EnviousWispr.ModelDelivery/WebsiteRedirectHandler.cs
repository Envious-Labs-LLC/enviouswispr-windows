using System.Net;
using EnviousWispr.Core.Distribution;

namespace EnviousWispr.ModelDelivery;

/// <summary>Follows the redirects of update.json and of Setup by hand, so each address is checked before it is asked. Ref: #42.</summary>
/// <remarks>
/// EVERY STEP IS A NEW REQUEST that carries the range headers and the name of the app again, so a resumed download
/// reaches the host that holds the file. The caller's own request is not changed: the note beside an unfinished file
/// names the offer's address, not the signed one a redirect led to.
///
/// AN ADDRESS THAT IS NOT ALLOWED, OR ONE REDIRECT TOO MANY, is never asked; it is answered here with a refusal.
/// </remarks>
internal sealed class WebsiteRedirectHandler(string? testHost, HttpMessageHandler innerHandler)
    : DelegatingHandler(innerHandler)
{
    private static readonly string[] CarriedHeaders = ["Range", "If-Range"];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var address = request.RequestUri;
        for (var redirects = 0; DirectUpdatePolicy.IsAllowedAddress(address, testHost); redirects++)
        {
            using var step = new HttpRequestMessage(request.Method, address);
            foreach (var name in CarriedHeaders)
            {
                if (request.Headers.NonValidated.TryGetValues(name, out var values))
                {
                    step.Headers.TryAddWithoutValidation(name, (IEnumerable<string>)values);
                }
            }

            step.Headers.TryAddWithoutValidation("User-Agent", DirectUpdatePolicy.UserAgent);
            var response = await base.SendAsync(step, cancellationToken).ConfigureAwait(false);
            if (!IsRedirect(response.StatusCode))
            {
                return response;
            }

            var location = response.Headers.Location;
            response.Dispose();
            if (redirects == DirectUpdatePolicy.MaximumRedirects ||
                location is null ||
                !Uri.TryCreate(address, location, out address))
            {
                break;
            }
        }

        return new HttpResponseMessage(HttpStatusCode.Forbidden) { RequestMessage = request };
    }

    private static bool IsRedirect(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;
}
