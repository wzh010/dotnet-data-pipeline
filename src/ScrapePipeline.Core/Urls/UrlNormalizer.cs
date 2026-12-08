using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ScrapePipeline.Core.Urls;

/// <summary>
/// Conservative URL canonicalisation. Two jobs: decide whether two spellings are
/// the same page (so the frontier does not fetch it twice), and produce a stable
/// key for the queue index.
///
/// What is deliberately *not* done, because each one breaks real sites:
///   - the path is not lowercased (case-sensitive on most servers);
///   - query parameters are not reordered or dropped (page=2 vs page=1 is data);
///   - trailing slashes are kept (a CMS treats /blog and /blog/ differently).
/// A crawler that "cleans" URLs is a crawler that silently misses half the site.
/// </summary>
public static class UrlNormalizer
{
    public static bool TryNormalize(string? href, Uri? baseUri, out Uri? normalized)
    {
        normalized = null;

        if (string.IsNullOrWhiteSpace(href))
            return false;

        // Written by hand as %20 rather than left for Uri to escape: a literal space in
        // an href is common ("My Page.html"), and dropping it into the parser is how a
        // crawler ends up requesting a path that never existed.
        var trimmed = href.Trim().Replace(" ", "%20");

        if (!Uri.TryCreate(trimmed, UriKind.RelativeOrAbsolute, out var raw))
            return false;

        Uri? absolute;
        if (!raw.IsAbsoluteUri)
        {
            if (baseUri is null)
                return false;

            if (!Uri.TryCreate(baseUri, raw, out absolute))
                return false;
        }
        else
        {
            absolute = raw;
        }

        var scheme = absolute.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https"))
            return false;

        var host = absolute.Host.ToLowerInvariant().TrimEnd('.');
        if (host.Length == 0)
            return false;

        // Credentials in a URL end up in logs, in the database, and in somebody's
        // screenshot. Reject rather than redact.
        if (!string.IsNullOrEmpty(absolute.UserInfo))
            return false;

        var port = absolute.Port;
        if ((scheme == "http" && port == 80) || (scheme == "https" && port == 443))
            port = -1;

        var path = string.IsNullOrEmpty(absolute.AbsolutePath) ? "/" : absolute.AbsolutePath;
        path = DecodeUnreserved(path);

        var query = absolute.Query;
        if (query == "?")
            query = string.Empty;

        var builder = new StringBuilder(64)
            .Append(scheme).Append("://").Append(host);

        if (port > 0)
            builder.Append(':').Append(port.ToString(CultureInfo.InvariantCulture));

        builder.Append(path).Append(query);

        normalized = new Uri(builder.ToString(), UriKind.Absolute);
        return true;
    }

    /// <summary>
    /// RFC 3986 §6.2.2.2: percent-encoded characters that are in the unreserved
    /// set are equivalent to their decoded form, so %7Efoo and ~foo are one page.
    /// Everything else stays escaped, because %2F in a path is not the same as /.
    /// </summary>
    private static string DecodeUnreserved(string path)
    {
        if (!path.Contains('%', StringComparison.Ordinal))
            return path;

        var builder = new StringBuilder(path.Length);
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] == '%' && i + 2 < path.Length
                && TryHex(path[i + 1], out var hi) && TryHex(path[i + 2], out var lo))
            {
                var code = (hi << 4) | lo;
                if (IsUnreserved((char)code))
                {
                    builder.Append((char)code);
                    i += 2;
                    continue;
                }
            }

            builder.Append(path[i]);
        }

        return builder.ToString();
    }

    private static bool IsUnreserved(char c) =>
        c is >= 'a' and <= 'z'
        or >= 'A' and <= 'Z'
        or >= '0' and <= '9'
        or '-' or '.' or '_' or '~';

    private static bool TryHex(char c, out int value)
    {
        value = c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => c - 'a' + 10,
            >= 'A' and <= 'F' => c - 'A' + 10,
            _ => -1,
        };

        return value >= 0;
    }

    /// <summary>
    /// SHA-256 of the canonical form: short, indexable, and collision-free enough for a
    /// queue key. Canonicalising here rather than trusting the caller is what makes
    /// <c>/a#top</c> and <c>/a</c> one row in the frontier, whoever handed them over.
    /// </summary>
    public static string DedupKey(Uri url)
    {
        var spelling = TryNormalize(url.AbsoluteUri, url, out var canonical) && canonical is not null
            ? canonical.AbsoluteUri
            : url.AbsoluteUri;

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(spelling));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static bool IsSameOrigin(Uri a, Uri b, bool treatWwwAsSame = false)
    {
        var left = Host(a);
        var right = Host(b);

        return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && a.Port == b.Port
            && (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
                || (treatWwwAsSame && Strip(left) == Strip(right)));

        static string Host(Uri uri) => uri.Host.ToLowerInvariant();
        static string Strip(string host) =>
            host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }
}
