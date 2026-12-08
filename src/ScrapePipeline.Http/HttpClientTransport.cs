using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ScrapePipeline.Core;

namespace ScrapePipeline.Http;

/// <summary>
/// The one place <c>HttpClient</c> appears. Everything above it sees
/// <see cref="TransportResponse"/>, which is why the crawl loop is testable
/// without a socket, a clock that sleeps, or a server that cooperates.
/// <para>
/// Two choices in here are worth defending:
/// </para>
/// <list type="number">
/// <item>
/// Redirects are followed by hand. <c>AllowAutoRedirect</c> hides the hop count,
/// lets a site escape to another origin without the politeness gate noticing, and
/// reports a 200 for a URL that is not the one we asked about. Following manually
/// keeps each hop observable, bounded by <see cref="HttpTransportOptions.MaxRedirects"/>,
/// and reported as <see cref="TransportResponse.RedirectTarget"/>.
/// </item>
/// <item>
/// There is no retry handler. Retrying is a policy question — what a 429 means, how
/// long to wait, whether the politeness gate should absorb it, when to give up — and
/// that policy lives in <c>Core.Retry</c>. Put a second retry layer in the handler
/// and the worst case becomes attempts × attempts, quietly.
/// </item>
/// </list>
/// </summary>
public sealed class HttpClientTransport : IHttpTransport, IRobotsFetcher, IDisposable
{
    private readonly HttpClient _client;
    private readonly HttpTransportOptions _options;
    private readonly ILogger _logger;
    private readonly bool _ownsClient;

    public HttpClientTransport(
        HttpTransportOptions options,
        HttpMessageHandler? handler = null,
        ILogger<HttpClientTransport>? logger = null)
    {
        _options = options;
        _logger = logger ?? NullLogger<HttpClientTransport>.Instance;
        _ownsClient = handler is null;
        _client = new HttpClient(handler ?? CreateHandler(options), disposeHandler: _ownsClient)
        {
            // The handler's ConnectTimeout bounds establishing a socket; this bounds
            // the whole exchange, including a server that sends headers and stalls.
            Timeout = options.RequestTimeout,
        };
    }

    private static HttpMessageHandler CreateHandler(HttpTransportOptions options) => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip
            | DecompressionMethods.Deflate
            | DecompressionMethods.Brotli,
        ConnectTimeout = options.ConnectTimeout,
    };

    public Task<TransportResponse> GetAsync(Uri url, CancellationToken ct = default) =>
        SendAsync(url, _options.MaxBodyBytes, _options.Accept, ct);

    /// <remarks>
    /// A smaller cap and a text Accept, because robots.txt is a few kilobytes of
    /// plain text by convention. A policy we cannot read is treated as "allow
    /// nothing" upstream, so a bloated or binary response here costs one request
    /// rather than a retry storm.
    /// </remarks>
    public Task<TransportResponse> FetchAsync(Uri robotsUrl, CancellationToken ct = default) =>
        SendAsync(robotsUrl, _options.MaxRobotsBytes, "text/plain, */*;q=0.5", ct);

    private async Task<TransportResponse> SendAsync(Uri url, int capBytes, string accept, CancellationToken ct)
    {
        if (!url.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !url.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            // file://, ftp:// and javascript: all reach here from user-supplied seeds.
            return Synthetic(
                url,
                TransportStatus.UnsupportedContent,
                [(TransportHeaders.Reason, "scheme"), (TransportHeaders.Error, url.Scheme)]);
        }

        var current = url;
        HttpResponseMessage? response = null;

        try
        {
            for (var hop = 0; ; hop++)
            {
                response = await SendOnceAsync(current, accept, ct);

                if (response is null)
                {
                    return Synthetic(url, TransportStatus.TransportFailure,
                        [(TransportHeaders.Reason, "transport"), (TransportHeaders.Error, current.AbsoluteUri)]);
                }

                if (!IsRedirect((int)response.StatusCode))
                    break;

                var target = ResolveRedirect(current, response);
                if (target is null)
                {
                    // A 3xx that does not say where to go is an answer about the
                    // server, not a detour. Hand it up with no RedirectTarget.
                    break;
                }

                if (target.Equals(current))
                {
                    return Synthetic(url, TransportStatus.TransportFailure,
                        [(TransportHeaders.Reason, "redirect-loop"), (TransportHeaders.Error, current.AbsoluteUri)]);
                }

                if (hop >= _options.MaxRedirects)
                {
                    return Synthetic(url, TransportStatus.TransportFailure,
                        [(TransportHeaders.Reason, "redirect-limit"), (TransportHeaders.Error, $"{hop}")]);
                }

                _logger.LogDebug("hop {Hop}: {From} -> {To}", hop + 1, current.AbsoluteUri, target.AbsoluteUri);

                response.Dispose();
                response = null;
                current = target;
            }

            return await BuildAsync(url, current, response, capBytes, ct);
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task<HttpResponseMessage?> SendOnceAsync(Uri url, string accept, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        request.Headers.TryAddWithoutValidation("Accept-Language", _options.AcceptLanguage);
        request.Headers.TryAddWithoutValidation("User-Agent", _options.UserAgent);

        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient.Timeout surfaces as a cancellation we did not cause. 408 is
            // the code the retry table already treats as temporary.
            _logger.LogWarning("no response within {Timeout}: {Url}", _options.RequestTimeout, url.AbsoluteUri);
            return null;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("request failed ({Error}): {Url}", ex.Message, url.AbsoluteUri);
            return null;
        }
    }

    private static bool IsRedirect(int status) => status is >= 300 and < 400;

    private static Uri? ResolveRedirect(Uri from, HttpResponseMessage response)
    {
        var location = response.Headers.Location;
        if (location is null)
            return null;

        try
        {
            return location.IsAbsoluteUri ? location : new Uri(from, location);
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private async Task<TransportResponse> BuildAsync(
        Uri requested,
        Uri final,
        HttpResponseMessage response,
        int capBytes,
        CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var headers = CollectHeaders(response);
        var media = response.Content.Headers.ContentType?.MediaType;
        headers[TransportHeaders.FinalUrl] = final.AbsoluteUri;

        // Only the first URL we asked for is reported as a redirect target; a page
        // that arrived here after two hops is still just a page.
        var moved = final.Equals(requested) ? null : final;

        if (IsRedirect(status) || status >= 400)
        {
            // Error bodies are pages nobody asked for. The status is the answer, and
            // reading 40 KB of a "403 Forbidden" HTML page into a string is a way to
            // fill a database with other people's error templates.
            return new TransportResponse(status, media, null, moved, headers);
        }

        if (!AcceptableMedia(media))
        {
            headers[TransportHeaders.Reason] = "media-type";
            headers[TransportHeaders.Error] = media ?? "missing";
            return new TransportResponse(TransportStatus.UnsupportedContent, media, null, moved, headers);
        }

        var (text, bytes, truncated) = await ReadBodyAsync(response, capBytes, ct);
        headers[TransportHeaders.Bytes] = bytes.ToString(CultureInfo.InvariantCulture);

        if (truncated)
        {
            headers[TransportHeaders.Truncated] = "true";
            headers[TransportHeaders.Reason] = "body-too-large";
            return new TransportResponse(TransportStatus.UnsupportedContent, media, null, moved, headers);
        }

        return new TransportResponse(status, media, text, moved, headers);
    }

    private bool AcceptableMedia(string? media)
    {
        if (string.IsNullOrWhiteSpace(media))
            return false;

        foreach (var allowed in _options.AcceptableMediaTypes)
        {
            if (string.Equals(media, allowed, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private async Task<(string? Text, int Bytes, bool Truncated)> ReadBodyAsync(
        HttpResponseMessage response,
        int capBytes,
        CancellationToken ct)
    {
        // When the server tells us it is too big, do not open the stream at all:
        // downloading a 900 MB file to throw it away is still paying for it.
        if (response.Content.Headers.ContentLength > capBytes)
            return (null, (int)Math.Min(response.Content.Headers.ContentLength!.Value, int.MaxValue), true);

        var stream = await response.Content.ReadAsStreamAsync(ct);
        try
        {
            var buffer = new byte[64 * 1024];
            using var body = new MemoryStream(Math.Min(capBytes, 128 * 1024));
            var total = 0;

            while (true)
            {
                var read = await stream.ReadAsync(buffer, ct);
                if (read == 0)
                    break;

                total += read;
                if (total > capBytes)
                    return (null, total, true);

                body.Write(buffer, 0, read);
            }

            var bytes = body.ToArray();
            return (EncodingDetection.Decode(bytes, response.Content.Headers.ContentType?.CharSet), bytes.Length, false);
        }
        finally
        {
            await stream.DisposeAsync();
        }
    }

    private static Dictionary<string, string> CollectHeaders(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Append(headers, response.Headers);
        Append(headers, response.Content.Headers);
        return headers;
    }

    private static void Append(Dictionary<string, string> target, HttpHeaders source)
    {
        foreach (var line in source)
            target[line.Key] = string.Join(", ", line.Value);
    }

    private TransportResponse Synthetic(
        Uri url,
        int status,
        IReadOnlyList<(string Name, string Value)> annotations)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [TransportHeaders.FinalUrl] = url.AbsoluteUri,
        };

        foreach (var (name, value) in annotations)
            headers[name] = value;

        return new TransportResponse(status, null, null, null, headers);
    }

    public void Dispose()
    {
        if (_ownsClient)
            _client.Dispose();
    }
}
