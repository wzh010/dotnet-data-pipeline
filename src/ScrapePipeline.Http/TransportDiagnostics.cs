namespace ScrapePipeline.Http;

/// <summary>
/// Status codes the transport invents for failures that never reached an HTTP
/// status line. They are real numbers rather than nulls so that the single retry
/// table in Core can decide what to do with them, which is the whole reason
/// <see cref="Core.TransportResponse"/> carries an int instead of a result type.
/// </summary>
public static class TransportStatus
{
    /// <summary>
    /// The request died before a response, or the deadline passed. Mapped to 408
    /// because that is what the retry table already treats as temporary.
    /// </summary>
    public const int TransportFailure = 408;

    /// <summary>A 2xx whose body we refused to decode (binary, oversized, disallowed type).</summary>
    public const int UnsupportedContent = 415;
}

/// <summary>
/// Diagnostic headers, carried in the response's header map so the crawl loop and
/// the log can explain a page without the transport returning a bespoke type.
/// Never sent on the wire; these are local annotations.
/// </summary>
public static class TransportHeaders
{
    public const string Error = "x-transport-error";
    public const string Reason = "x-transport-reason";
    public const string FinalUrl = "x-final-url";
    public const string Bytes = "x-body-bytes";
    public const string Truncated = "x-body-truncated";
    public const string RetryAfter = "Retry-After";
}
