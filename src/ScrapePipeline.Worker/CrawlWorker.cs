using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ScrapePipeline.Core;
using ScrapePipeline.Core.Engine;
using ScrapePipeline.Storage;
using ScrapePipeline.Web;

namespace ScrapePipeline.Worker;

/// <summary>
/// One crawl, start to finish: open the file, seed, run, close the ledger, export.
/// In that order, because the export is a read of the rows the run just wrote and the
/// ledger row has to exist before the run can be said to have failed halfway.
/// </summary>
public sealed class CrawlWorker : BackgroundService
{
    private readonly CrawlerEngine _engine;
    private readonly ScrapeProfile _profile;
    private readonly SqliteDatabase _db;
    private readonly SqliteItemStore _items;
    private readonly SqliteRunStore _runs;
    private readonly IFrontier _frontier;
    private readonly CrawlerSettings _settings;
    private readonly IClock _clock;
    private readonly ILogger _logger;
    private readonly RunOutcome _outcome;

    public CrawlWorker(
        CrawlerEngine engine,
        ScrapeProfile profile,
        SqliteDatabase db,
        SqliteItemStore items,
        SqliteRunStore runs,
        IFrontier frontier,
        IOptions<CrawlerSettings> settings,
        IClock clock,
        ILogger<CrawlWorker> logger,
        RunOutcome outcome)
    {
        _engine = engine;
        _profile = profile;
        _db = db;
        _items = items;
        _runs = runs;
        _frontier = frontier;
        _settings = settings.Value;
        _clock = clock;
        _logger = logger;
        _outcome = outcome;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var problems = _settings.Validate();
        if (problems.Count > 0)
        {
            foreach (var problem in problems)
                _logger.LogError("setting: {Problem}", problem);

            _outcome.Report = new RunReport
            {
                StartedAt = _clock.UtcNow,
                FinishedAt = _clock.UtcNow,
                StopReason = "settings invalid",
            };

            return;
        }

        long runId = 0;
        var started = _clock.UtcNow;

        try
        {
            await _db.InitAsync(stoppingToken);

            var seeds = ParseSeeds();
            if (seeds.Count == 0)
            {
                _logger.LogError("profile \"{Profile}\" has no usable seedUrl", _profile.Name);
                return;
            }

            runId = await _runs.OpenAsync(_profile.Name, started, stoppingToken);
            _logger.LogInformation(
                "profile {Profile} | seeds {Seeds} | budget {Pages} pages / {Requests} requests / {Runtime}",
                _profile.Name, seeds.Count, _settings.MaxPages, _settings.MaxRequests,
                TimeSpan.FromSeconds(_settings.MaxRuntimeSeconds));

            var recovered = await _frontier.RecoverInFlightAsync(_clock.UtcNow, stoppingToken);
            if (recovered > 0)
                _logger.LogInformation("requeued {Count} URL(s) left in flight by the last run", recovered);

            var added = await _engine.SeedAsync(seeds, stoppingToken);
            _logger.LogInformation("queued {Added} new seed(s) of {Seeds}", added, seeds.Count);

            var report = await _engine.RunAsync(stoppingToken);
            _outcome.Report = report;

            await _runs.CloseAsync(runId, report, CancellationToken.None);
            await SummarizeAsync(report, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning("shutdown requested; the frontier stays on disk and the next run resumes");

            if (runId != 0)
                await _runs.CloseAsync(runId, _outcome.Report ?? Abandoned(started), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The one place an exception is worth catching: a crash mid-crawl should
            // still leave a closed run row and a logged reason, not a silent exit 0.
            _logger.LogCritical(ex, "crawl aborted");

            if (runId != 0)
                await _runs.CloseAsync(runId, Abandoned(started), CancellationToken.None);
        }
    }

    private RunReport Abandoned(DateTimeOffset started) => new()
    {
        StartedAt = started,
        FinishedAt = _clock.UtcNow,
        StopReason = "crashed",
    };

    private List<Uri> ParseSeeds()
    {
        var seeds = new List<Uri>();

        foreach (var raw in _profile.SeedUrls)
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                seeds.Add(uri);
            else
                _logger.LogError("ignoring seed \"{Raw}\": not an absolute http(s) URL", raw);
        }

        return seeds;
    }

    private async Task SummarizeAsync(RunReport report, CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "run {Reason} in {Seconds:N1}s — {Pages} pages, {Stored} new rows, {Changed} changed, " +
            "{Retries} retries, {Blocked} refused by robots, {Failed} failed",
            report.StopReason,
            (report.FinishedAt - report.StartedAt).TotalSeconds,
            report.PagesFetched, report.ItemsStored, report.ItemsChanged,
            report.Retries, report.BlockedByRobots, report.Failed);

        foreach (var note in report.Notes)
            _logger.LogInformation("note: {Note}", note);

        var pending = await _frontier.CountAsync(FrontierState.Pending, stoppingToken);
        var stranded = await _frontier.CountAsync(FrontierState.InFlight, stoppingToken);

        if (pending + stranded > 0)
        {
            _logger.LogInformation(
                "{Pending} URL(s) still queued, {Stranded} interrupted — run the same command again to resume",
                pending, stranded);
        }

        await ExportAsync(stoppingToken);
    }

    private async Task ExportAsync(CancellationToken ct)
    {
        var total = await _items.CountAsync(ct);
        if (total == 0)
        {
            _logger.LogInformation("nothing to export");
            return;
        }

        if (!string.IsNullOrWhiteSpace(_settings.ExportCsv))
        {
            var path = Resolve(_settings.ExportCsv);
            var rows = await Exporters.WriteCsvAsync(path, _items, ct);
            _logger.LogInformation("wrote {Rows} rows to {Path}", rows, path);
        }

        if (!string.IsNullOrWhiteSpace(_settings.ExportJson))
        {
            var path = Resolve(_settings.ExportJson);
            var rows = await Exporters.WriteJsonAsync(path, _items, ct);
            _logger.LogInformation("wrote {Rows} rows to {Path}", rows, path);
        }
    }

    private static string Resolve(string path)
    {
        var full = Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return full;
    }
}

/// <summary>
/// So the entry point can turn a crawl into an exit code. A scheduled job that always
/// reports success is worse than one that fails loudly, because the failure it hides is
/// the run that produced an empty file.
/// </summary>
public sealed class RunOutcome
{
    public RunReport? Report { get; set; }

    public int ExitCode => Report switch
    {
        null => 1,
        { Completed: true } => 0,
        _ => 1,
    };
}
