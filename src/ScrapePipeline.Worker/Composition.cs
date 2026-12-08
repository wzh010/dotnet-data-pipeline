using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ScrapePipeline.Core;
using ScrapePipeline.Core.Engine;
using ScrapePipeline.Core.Politeness;
using ScrapePipeline.Core.Retry;
using ScrapePipeline.Core.Robots;
using ScrapePipeline.Http;
using ScrapePipeline.Storage;
using ScrapePipeline.Web;

namespace ScrapePipeline.Worker;

/// <summary>
/// The composition root. Read it as the dependency graph of the pipeline: the engine
/// depends on interfaces, and this file is the only place that knows the engine
/// reaches a network through <see cref="HttpClientTransport"/> and a disk through
/// <see cref="SqliteDatabase"/>. Swapping SQLite for Postgres, or HttpClient for
/// Playwright, is a change to this file and one new class.
/// </summary>
public static class Composition
{
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<IClock>(_ => SystemClock.Instance);

        // ---- storage ----------------------------------------------------------
        services.AddSingleton(sp => new SqliteDatabase(Resolve(Settings(sp).Database)));
        services.AddSingleton<SqliteFrontier>();
        services.AddSingleton<SqliteItemStore>();
        services.AddSingleton<SqliteRobotsCache>();
        services.AddSingleton<SqlitePageLog>();
        services.AddSingleton<SqliteRunStore>();
        services.AddSingleton<IFrontier>(sp => sp.GetRequiredService<SqliteFrontier>());

        // ---- transport --------------------------------------------------------
        // One HttpClientTransport, published under the two interfaces it implements.
        // Two instances would mean two connection pools and two User-Agents to keep
        // in sync, and robots.txt would be fetched by a client nobody rate-limits.
        services.AddSingleton(sp => new HttpClientTransport(
            new HttpTransportOptions
            {
                UserAgent = Settings(sp).UserAgent,
                RequestTimeout = TimeSpan.FromSeconds(Settings(sp).RequestTimeoutSeconds),
                MaxBodyBytes = Settings(sp).MaxBodyBytes,
            },
            logger: sp.GetService<ILogger<HttpClientTransport>>()));

        services.AddSingleton<IHttpTransport>(sp => sp.GetRequiredService<HttpClientTransport>());
        services.AddSingleton<IRobotsFetcher>(sp => sp.GetRequiredService<HttpClientTransport>());

        services.AddSingleton<IRobotsPolicySource>(sp => new CachedRobotsPolicySource(
            sp.GetRequiredService<IRobotsFetcher>(),
            sp.GetRequiredService<SqliteRobotsCache>(),
            sp.GetRequiredService<IClock>(),
            Settings(sp).UserAgent,
            TimeSpan.FromHours(Settings(sp).RobotsCacheHours)));

        // ---- policy -----------------------------------------------------------
        services.AddSingleton(sp => new PolitenessRules
        {
            RequestsPerSecond = Settings(sp).RequestsPerSecond,
            MinInterval = TimeSpan.FromMilliseconds(Settings(sp).MinIntervalMs),
            BurstCapacity = Settings(sp).BurstCapacity,
            MaxPenalty = TimeSpan.FromSeconds(Settings(sp).MaxPenaltySeconds),
        });

        services.AddSingleton<PolitenessGate>();

        services.AddSingleton(sp => new BackoffPolicy(
            Settings(sp).MaxAttempts,
            TimeSpan.FromMilliseconds(Settings(sp).BaseDelayMs),
            TimeSpan.FromMilliseconds(Settings(sp).BackoffCapMs)));

        // ---- recipe -----------------------------------------------------------
        services.AddSingleton(sp =>
        {
            var settings = Settings(sp);
            var path = Path.IsPathRooted(settings.Profile)
                ? settings.Profile
                : Resolve(Path.Combine(settings.ProfilesDirectory, settings.Profile));

            return ProfileLoader.LoadFile(path);
        });

        services.AddSingleton<IExtractor>(sp => new SelectorExtractor(sp.GetRequiredService<ScrapeProfile>()));
        services.AddSingleton<ICrawlObserver, LoggingCrawlObserver>();

        // ---- engine -----------------------------------------------------------
        services.AddSingleton(sp =>
        {
            var settings = Settings(sp);

            return new CrawlerSetup(
                sp.GetRequiredService<SqliteFrontier>(),
                sp.GetRequiredService<SqliteItemStore>(),
                sp.GetRequiredService<IHttpTransport>(),
                sp.GetRequiredService<IRobotsPolicySource>(),
                sp.GetRequiredService<IExtractor>(),
                sp.GetRequiredService<PolitenessGate>(),
                sp.GetRequiredService<BackoffPolicy>(),
                sp.GetRequiredService<ScrapeProfile>().Follow,
                sp.GetRequiredService<IClock>())
            {
                Log = sp.GetRequiredService<SqlitePageLog>(),
                Observer = sp.GetRequiredService<ICrawlObserver>(),
                Options = new EngineOptions
                {
                    MaxPages = settings.MaxPages,
                    MaxRequests = settings.MaxRequests,
                    MaxRuntime = TimeSpan.FromSeconds(settings.MaxRuntimeSeconds),
                    MaxQueuedUrls = settings.MaxQueuedUrls,
                    MaxRetryDelay = TimeSpan.FromSeconds(settings.MaxRetryDelaySeconds),
                    IgnoreRobots = settings.IgnoreRobots,
                },
            };
        });

        services.AddSingleton<CrawlerEngine>();
        services.AddSingleton<RunOutcome>();
        services.AddHostedService<CrawlWorker>();
    }

    private static CrawlerSettings Settings(IServiceProvider sp) =>
        sp.GetRequiredService<IOptions<CrawlerSettings>>().Value;

    /// <summary>
    /// Relative paths resolve against the directory the binary lives in, not whatever
    /// the working directory happens to be — which inside a container is rarely what
    /// the person who wrote the volume mount meant.
    /// </summary>
    private static string Resolve(string path) =>
        Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
}
