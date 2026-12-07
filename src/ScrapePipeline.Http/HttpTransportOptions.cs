namespace ScrapePipeline.Http;

/// <summary>
/// Everything about a request that a client would otherwise hard-code. The
/// defaults here are the ones that keep a crawl from being indistinguishable
/// from an attack: a real identifying User-Agent, a short timeout, a bounded
/// body, and no automatic redirect loop.
/// </summary>
public sealed class HttpTransportOptions
{
    /// <summary>
    /// A crawl should be attributable. "Mozilla/5.0" with no contact is what a
    /// scraper that expects to be blocked sends; a site owner who cannot tell who
    /// is asking has one useful response left, which is a 403 for everything.
    /// </summary>
    public string UserAgent { get; init; } =
        "scrapepipeline-demo/1.0 (+https://github.com/wangzhihong/dotnet-data-pipeline)";

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Whole-request deadline. A stalled socket must not stall the crawl.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Text pages beyond this are not pages anybody wrote for a human. Cap it, or
    /// one accidentally-fetched sitemap index or infinite-scroll JSON will
    /// materialise a hundred megabytes of string in a worker with 512 MB of RAM.
    /// </summary>
    public int MaxBodyBytes { get; init; } = 1_500_000;

    /// <summary>robots.txt is small by convention; a megabyte of it is an attack surface.</summary>
    public int MaxRobotsBytes { get; init; } = 65_536;

    public int MaxRedirects { get; init; } = 5;

    /// <summary>
    /// Only bodies whose media type is on this list are decoded. Everything else
    /// is reported as unsupported rather than turned into mojibake and stored as
    /// if it were HTML.
    /// </summary>
    public IReadOnlyList<string> AcceptableMediaTypes { get; init; } =
    [
        "text/html", "application/xhtml+xml", "text/plain", "application/json", "text/xml",
        "application/xml",
    ];

    public string Accept { get; init; } =
        "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

    public string AcceptLanguage { get; init; } = "en-US,en;q=0.9";
}
