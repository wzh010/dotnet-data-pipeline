namespace ScrapePipeline.Core.Urls;

/// <summary>
/// Which links found on a page are worth a request. Every field here exists
/// because a real crawl wasted money without it.
/// </summary>
public sealed class FollowRules
{
    public bool SameOriginOnly { get; init; } = true;

    public bool TreatWwwAsSameOrigin { get; init; } = true;

    public int MaxDepth { get; init; } = 2;

    /// <summary>Empty means "any path robots.txt allows". Otherwise the path must start with one of these.</summary>
    public IReadOnlyList<string> AllowPathPrefixes { get; init; } = [];

    /// <summary>Glob patterns matched against the path, case-insensitive: "/cart/*", "*/print".</summary>
    public IReadOnlyList<string> DenyPathPatterns { get; init; } = [];

    /// <summary>Extensions that are files, not pages. Fetching these is how a crawl dies.</summary>
    public IReadOnlyList<string> SkipExtensions { get; init; } =
    [
        ".pdf", ".jpg", ".jpeg", ".png", ".gif", ".webp", ".svg", ".ico",
        ".zip", ".gz", ".csv", ".xls", ".xlsx", ".doc", ".docx", ".mp4", ".js", ".css",
    ];

    /// <summary>A page with 4,000 links is usually a calendar or a login loop, not a listing.</summary>
    public int MaxLinksPerPage { get; init; } = 200;
}

public readonly record struct DiscoveredLink(Uri Url, int Depth);

/// <summary>
/// The link filter, written as a pure function over href strings so it can be
/// tested without HTML and reasoned about without a running crawl.
/// </summary>
public static class LinkScout
{
    public static IReadOnlyList<DiscoveredLink> Discover(
        Uri pageUrl,
        int depth,
        IEnumerable<string> hrefs,
        FollowRules rules)
    {
        var found = new List<DiscoveredLink>();
        var seenOnThisPage = new HashSet<string>(StringComparer.Ordinal);

        if (depth + 1 > rules.MaxDepth)
            return found;

        foreach (var href in hrefs)
        {
            if (!UrlNormalizer.TryNormalize(href, pageUrl, out var candidate) || candidate is null)
                continue;

            if (!Allows(candidate, pageUrl, depth + 1, rules))
                continue;

            // A page that links the same URL twice is normal; queueing it twice is not.
            if (!seenOnThisPage.Add(candidate.AbsoluteUri))
                continue;

            found.Add(new DiscoveredLink(candidate, depth + 1));

            if (found.Count >= rules.MaxLinksPerPage)
                break;
        }

        return found;
    }

    /// <summary>
    /// The same predicate <see cref="Discover"/> applies to an anchor, exposed for the
    /// URLs that arrive from a config file instead: a seed has no parent page to be
    /// same-origin with, so it is compared against itself, which is what makes it
    /// fetchable by definition.
    /// </summary>
    public static bool Allows(Uri url, Uri origin, int depth, FollowRules rules)
    {
        if (depth > rules.MaxDepth)
            return false;

        if (!url.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !url.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (rules.SameOriginOnly && !UrlNormalizer.IsSameOrigin(origin, url, rules.TreatWwwAsSameOrigin))
            return false;

        var path = url.AbsolutePath;

        return AllowedByPrefix(path, rules.AllowPathPrefixes)
            && !HasSkippedExtension(path, rules.SkipExtensions)
            && !MatchesAny(path, rules.DenyPathPatterns);
    }

    private static bool AllowedByPrefix(string path, IReadOnlyList<string> prefixes)
    {
        if (prefixes.Count == 0)
            return true;

        foreach (var prefix in prefixes)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool HasSkippedExtension(string path, IReadOnlyList<string> extensions)
    {
        var dot = path.LastIndexOf('.');
        if (dot < 0 || dot == path.Length - 1)
            return false;

        var extension = path[dot..];
        foreach (var candidate in extensions)
        {
            if (string.Equals(extension, candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool MatchesAny(string path, IReadOnlyList<string> patterns)
    {
        foreach (var pattern in patterns)
        {
            if (Glob.IsMatch(pattern, path))
                return true;
        }

        return false;
    }
}

/// <summary>
/// A bounded glob: <c>*</c> matches anything, <c>?</c> matches one character, and a
/// pattern with no wildcard is a substring test. Enough for deny lists, and unlike
/// a regex handed in by a config file it cannot hang on a long path.
/// </summary>
public static class Glob
{
    public static bool IsMatch(string pattern, string input, bool ignoreCase = true)
    {
        if (string.IsNullOrEmpty(pattern))
            return false;

        if (!pattern.Contains('*') && !pattern.Contains('?'))
        {
            return input.Contains(
                pattern,
                ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        var p = 0;
        var i = 0;
        var star = -1;
        var mark = 0;

        while (i < input.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || CharEqual(pattern[p], input[i], ignoreCase)))
            {
                p++;
                i++;
                continue;
            }

            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p;
                mark = i;
                p++;
                continue;
            }

            if (star >= 0)
            {
                // Rewind to just past the last star and let it swallow one more character.
                p = star + 1;
                i = ++mark;
                continue;
            }

            return false;
        }

        while (p < pattern.Length && pattern[p] == '*')
            p++;

        return p == pattern.Length;
    }

    private static bool CharEqual(char a, char b, bool ignoreCase) =>
        a == b || (ignoreCase && char.ToUpperInvariant(a) == char.ToUpperInvariant(b));
}
