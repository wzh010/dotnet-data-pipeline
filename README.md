# dotnet-data-pipeline

A resumable, polite scraping pipeline in .NET 8: robots.txt obeyed, per-host rate limits,
backoff that honours `Retry-After`, URL canonicalisation so a site cannot queue itself
forever, SQLite as the work queue and the warehouse, and CSV/JSON output that a client can
open in Excel without it executing a formula off a scraped product name.

It is written for the two sandbox sites that exist for this purpose
([books.toscrape.com](https://books.toscrape.com),
[quotes.toscrape.com](https://quotes.toscrape.com)), so every command in this README can be
run against a live server without asking anyone's permission.

```bash
git clone https://github.com/wangzhihong/dotnet-data-pipeline
cd dotnet-data-pipeline
dotnet run --project src/ScrapePipeline.Worker
```

A run looks like this:

```
info: profile books.toscrape.com | seeds 1 | budget 40 pages / 80 requests / 00:07:00
info: queued 1 new seed(s) of 1
info: GET https://books.toscrape.com/ 200 → 20 rows, 12 links queued
warn: 429 https://books.toscrape.com/catalogue/page-3.html — Retry-After 5s, attempt 1
info: run drained in 164.2s — 40 pages, 780 new rows, 0 changed, 2 retries, 6 refused by robots, 0 failed
info: wrote 780 rows to out/books.csv
```

## Why each piece is there

| Piece | The failure it exists to prevent |
| --- | --- |
| `robots.txt` parser (RFC 9309) | Being the crawler that a site owner adds to a WAF blocklist at 3am. |
| Per-host token bucket + min interval | One 50-page burst that a small shop's server feels as an attack. |
| `Retry-After` + jittered exponential backoff | Hammering a server that just said "come back in 30 seconds", and 200 workers waking at the same instant. |
| URL canonicalisation + SHA-256 dedup key | A site with `?utm_source=` links and self-referential canonicals producing an infinite queue. |
| Persisted frontier | Losing 4,000 pages of work because the container was evicted at page 3,412. |
| `stable_id` + `content_hash` | A price-monitoring job that reports the same book as three new products. |
| Encoding detection (header → BOM → meta → strict UTF-8 → Latin-1) | `Ã©` in a client's spreadsheet, forever, with nothing logged. |
| Regex match timeout | One catastrophic `(a+)+$` hanging the run at page 3,412. |
| CSV formula guard | A product name of `=HYPERLINK(...)` becoming a click-away when the client opens the file. |
| Recipe validation at startup | Nine minutes of crawling, then an empty table because a selector had one unmatched bracket. |

## Layout

```
src/
  ScrapePipeline.Core      the crawl loop and every policy in it. No HttpClient, no AngleSharp, no SQLite.
  ScrapePipeline.Http      HttpClientTransport, encoding detection, body caps
  ScrapePipeline.Web       AngleSharp extractor + the JSON site recipes
  ScrapePipeline.Storage   SQLite (Dapper): frontier, items, robots cache, page log, run ledger, exporters
  ScrapePipeline.Worker    composition root, settings, the hosted service
tests/
  ScrapePipeline.Tests     148 facts + 23 theories against canned transports, fixed clocks and temp files
samples/                   the shipped recipes (listing, multi-value, detail page), load-tested in CI
docs/                      architecture, recipes, etiquette, how to run
```

The dependency arrows all point at `Core`, and `Core` declares its dependencies as
interfaces (`IHttpTransport`, `IExtractor`, `IFrontier`, `IRobotsPolicySource`, `IClock`).
That is what lets the retry, politeness and robots behaviour be tested as arithmetic on a
fake clock instead of as a sleep in a test that takes four minutes.

## Reading order

- [docs/architecture.md](docs/architecture.md) — the loop step by step, why SQLite is both the
  queue and the warehouse, and what the two hashes are each for.
- [docs/recipes.md](docs/recipes.md) — the JSON reference, and why `keyField` decides whether the
  second run is useful at all.
- [docs/etiquette.md](docs/etiquette.md) — what is promised to a site owner, and which line of code
  keeps each promise.
- [docs/how-to-run.md](docs/how-to-run.md) — running it, resuming after a crash, replaying only the
  failures, container mounts, CI.

## What is stored

One SQLite file, WAL mode, six tables:

| Table | Holds |
| --- | --- |
| `url` | the frontier: one row per URL ever seen, `dedup_key` unique, `state` pending/inflight/done/failed/skipped |
| `fetch_log` | one row per decision, including the ones that sent no request — the evidence robots was obeyed |
| `item` | one row per thing, keyed by `stable_id`, with `first_seen_at`, `changed_at`, `times_seen` |
| `item_change` | the superseded value each time a row's content hash moved |
| `robots` | fetched `robots.txt` bodies with `stored_at`/`expires_at` |
| `run` | one row per process, opened before the work starts so a killed run is findable |

```bash
# the first two columns of the books recipe are title and price
sqlite3 data/scrape.db "select json_extract(values_json,'$[0].value'),
                              json_extract(values_json,'$[1].value') from item limit 5"
sqlite3 data/scrape.db "select url, status_code, stored_at from robots order by stored_at desc"
sqlite3 data/scrape.db "select outcome, count(*) from fetch_log group by outcome"
```

## Configuration

Everything under `crawler` in `appsettings.json`, overridable from the environment
(`crawler__MaxPages=5`) or the command line (`--crawler:maxPages 5`). The defaults are set
for a sandbox site, not for a client's shop; the numbers worth understanding before a real
run are in [docs/etiquette.md](docs/etiquette.md).

`ignoreRobots` exists and is `false`, and setting it to `true` requires a sentence in
`ignoreRobotsConfirmation` saying why you are allowed — because a copy-pasted config that
quietly turns a polite crawler into an abusive one is the most common way a scraper gets a
company's IP range blocked.

## Exit codes

`0` the queue drained or a budget stopped it cleanly; `1` the run failed or did not finish;
`64` the recipe is invalid (its problems are printed, all of them, at once). A scheduled job
that always exits 0 is worse than one that fails loudly: the failure it hides is the run that
produced an empty file.

## Docker

```bash
docker build -t scrape-pipeline .
docker run --rm -v "$PWD/data:/app/data" -v "$PWD/out:/app/out" \
  -e crawler__Profile=quotes.toscrape.com.json scrape-pipeline
```

Paths resolve against the binary's directory, so the mounts above are `/app/data` and
`/app/out`, not the host working directory.

## Tests and CI

`dotnet test` runs 148 facts plus 23 theories (130 cases) with no network access. The
interesting ones are the ones that assert absence:

- a URL robots.txt disallows never reaches the transport at all;
- a URL already seen is never fetched twice, across a restart;
- a 429 with `Retry-After: 5` is retried at five seconds, not at the backoff's own number;
- a page out of extract scope still contributes its links, or the crawl ends on page one;
- a recipe that cannot work is refused before the first request.

[.github/workflows/ci.yml](.github/workflows/ci.yml) builds, tests and runs
`dotnet run -- --crawler:MaxPages=2` against books.toscrape.com, then fails if the CSV is
missing or contains an unguarded leading `=`.

## Honest limits

- One thread per host. The politeness model is "one client, one site, slowly"; a
  distributed crawler is a different problem and this does not pretend to be it.
- No JavaScript. AngleSharp parses what the server sent. A page rendered by a framework
  needs a browser driver behind the same `IHttpTransport` seam.
- `stable_id` comes from a recipe's `keyField`. Choose it badly and history splits into two
  rows; that judgement is the operator's, and it is the reason `docs/recipes.md` spends more
  time on keys than on selectors.
- This is a portfolio reimplementation, not a fork of anything in production.

## License

MIT — see [LICENSE](LICENSE).
