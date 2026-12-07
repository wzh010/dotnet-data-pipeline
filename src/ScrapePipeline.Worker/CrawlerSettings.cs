namespace ScrapePipeline.Worker;

/// <summary>
/// Operator settings, from appsettings.json. Split from the site recipe on purpose:
/// the recipe says what a page means, this says how hard we are allowed to hit the
/// server and how long we are allowed to run. Those two change for different reasons
/// and should not live in the same file.
/// </summary>
public sealed class CrawlerSettings
{
    public const string Section = "crawler";

    /// <summary>Recipe file name inside <see cref="ProfilesDirectory"/>.</summary>
    public string Profile { get; set; } = "books.toscrape.com.json";

    public string ProfilesDirectory { get; set; } = "samples";

    public string Database { get; set; } = "data/scrape.db";

    /// <summary>Null or empty skips the export. Files are written after the crawl, not during.</summary>
    public string? ExportCsv { get; set; } = "out/books.csv";

    public string? ExportJson { get; set; } = "out/books.json";

    public string UserAgent { get; set; } =
        "scrapepipeline-demo/1.0 (+https://github.com/wangzhihong/dotnet-data-pipeline)";

    // ---- politeness -----------------------------------------------------------

    public double RequestsPerSecond { get; set; } = 0.5;

    public int MinIntervalMs { get; set; } = 2000;

    public double BurstCapacity { get; set; } = 1;

    public int MaxPenaltySeconds { get; set; } = 600;

    /// <summary>
    /// Turning robots.txt off is not a setting, it is a decision with consequences, so
    /// it asks for a sentence confirming it. Anything else and a copy-pasted config
    /// quietly turns a polite crawler into the thing site owners block.
    /// </summary>
    public bool IgnoreRobots { get; set; }

    public string? IgnoreRobotsConfirmation { get; set; }

    // ---- budgets --------------------------------------------------------------

    public int MaxPages { get; set; } = 60;

    public int MaxRequests { get; set; } = 120;

    public int MaxRuntimeSeconds { get; set; } = 600;

    public int MaxQueuedUrls { get; set; } = 2000;

    public int MaxRetryDelaySeconds { get; set; } = 120;

    // ---- retry ----------------------------------------------------------------

    public int MaxAttempts { get; set; } = 4;

    public int BaseDelayMs { get; set; } = 500;

    public int BackoffCapMs { get; set; } = 30000;

    // ---- robots ----------------------------------------------------------------

    public int RobotsCacheHours { get; set; } = 24;

    public int RequestTimeoutSeconds { get; set; } = 30;

    public int MaxBodyBytes { get; set; } = 1_500_000;

    /// <summary>Validate at startup, so a bad number fails the run rather than the site.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (RequestsPerSecond is <= 0 or > 20)
            errors.Add($"crawler.requestsPerSecond must be in (0, 20], got {RequestsPerSecond}");

        if (MinIntervalMs < 0)
            errors.Add("crawler.minIntervalMs cannot be negative");

        if (MaxPages < 1)
            errors.Add("crawler.maxPages must be at least 1");

        if (MaxRequests < MaxPages)
            errors.Add("crawler.maxRequests must be at least maxPages: retries and robots fetches are requests too");

        if (MaxRuntimeSeconds < 1)
            errors.Add("crawler.maxRuntimeSeconds must be at least 1");

        if (MaxAttempts < 1)
            errors.Add("crawler.maxAttempts must be at least 1");

        if (string.IsNullOrWhiteSpace(Profile))
            errors.Add("crawler.profile is required");

        if (IgnoreRobots && string.IsNullOrWhiteSpace(IgnoreRobotsConfirmation))
        {
            errors.Add(
                "crawler.ignoreRobots is true without crawler.ignoreRobotsConfirmation. " +
                "Set the confirmation to a sentence saying why you are allowed to ignore this site's robots.txt.");
        }

        return errors;
    }
}
