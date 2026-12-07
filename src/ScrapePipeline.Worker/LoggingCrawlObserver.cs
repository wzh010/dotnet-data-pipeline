using Microsoft.Extensions.Logging;
using ScrapePipeline.Core;
using ScrapePipeline.Core.Engine;

namespace ScrapePipeline.Worker;

/// <summary>
/// The one place a crawl event becomes a log line. Level is chosen by what the
/// outcome means operationally, not by whether it looks like an error: a page robots
/// refused is Information (the policy worked), a 429 that we will retry is Warning
/// (somebody is noticing us), and an exhausted URL is Warning with the reason rather
/// than an exception nobody reads.
/// </summary>
public sealed class LoggingCrawlObserver : CrawlObserver
{
    private readonly ILogger _logger;

    public LoggingCrawlObserver(ILogger<LoggingCrawlObserver> logger) => _logger = logger;

    public override void Page(PageEvent page)
    {
        switch (page.Outcome)
        {
            case PageOutcome.Stored:
                _logger.LogInformation(
                    "stored {Url} depth={Depth} items={Items} in {Elapsed}ms ({Status})",
                    page.Url, page.Depth, page.ItemsFound, (int)page.Elapsed.TotalMilliseconds, page.StatusCode);
                break;

            case PageOutcome.BlockedByRobots:
                _logger.LogInformation("refused {Url}: {Note}", page.Url, page.Note);
                break;

            case PageOutcome.SkippedByRules:
                _logger.LogDebug("skipped {Url}: {Note}", page.Url, page.Note);
                break;

            case PageOutcome.Empty:
                _logger.LogWarning(
                    "no rows from {Url} depth={Depth} — {Note}", page.Url, page.Depth, page.Note ?? "selector matched nothing");
                break;

            case PageOutcome.ServerError:
                _logger.LogWarning(
                    "retrying {Url} (attempt {Attempt}) — {Status} {Note}",
                    page.Url, page.Attempt + 1, page.StatusCode, page.Note);
                break;

            default:
                _logger.LogWarning(
                    "{Outcome} {Url} — {Status} {Note}",
                    page.Outcome, page.Url, page.StatusCode, page.Note);
                break;
        }
    }

    public override void Note(string message) => _logger.LogInformation("{Message}", message);
}
