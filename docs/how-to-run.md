# Running it

## Locally

```bash
dotnet restore
dotnet build
dotnet test
dotnet run --project src/ScrapePipeline.Worker
```

The default recipe is `samples/books.toscrape.com.json` and the default budget is 40 pages at one
request every two seconds, so a full run takes a few minutes and sends about eighty requests to a
site whose purpose is receiving them.

Artifacts land relative to the **binary's directory** (`AppContext.BaseDirectory`), not your shell:

```
src/ScrapePipeline.Worker/bin/Debug/net8.0/data/scrape.db
src/ScrapePipeline.Worker/bin/Debug/net8.0/out/books.csv
src/ScrapePipeline.Worker/bin/Debug/net8.0/out/books.json
```

Absolute paths in the config bypass that. Inside a container the same rule gives `/app/data` and
`/app/out`, which is why the `docker run` mounts in the README look odd and are correct.

## Choosing a target

```bash
dotnet run --project src/ScrapePipeline.Worker -- --crawler:Profile quotes.toscrape.com.json
```

or from the environment:

```bash
crawler__Profile=quotes.toscrape.com.json \
crawler__MaxPages=5 \
crawler__ExportCsv=out/quotes.csv \
dotnet run --project src/ScrapePipeline.Worker
```

A recipe that will not work fails in the first second with every problem listed, and exit code
`64`:

```
books.json: 2 problem(s)
  - extract.key "sku" is not one of the declared fields
  - field "cover": "div.item img[" — Unexpected character '[' in selector
```

## Settings that change the cost of a run

| Key | Default | Effect |
| --- | --- | --- |
| `profile` | books.toscrape.com.json | file name inside `profilesDirectory`, or an absolute path |
| `database` | data/scrape.db | one SQLite file: queue, rows, logs |
| `exportCsv` / `exportJson` | out/books.* | null or empty skips that export |
| `requestsPerSecond` | 0.5 | token bucket per host |
| `minIntervalMs` | 2000 | floor between two requests to one host |
| `maxPages` / `maxRequests` | 40 / 80 | the two budgets a run stops on |
| `maxRuntimeSeconds` | 420 | wall clock; the loop stops between pages |
| `maxAttempts` | 4 | total requests per URL, not retries per URL |
| `robotsCacheHours` | 24 | how often one origin is asked again |
| `userAgent` | scrapepipeline-demo/1.0 (+url) | sent on every request, robots included |

## Resume, and what a crash leaves behind

Nothing to do: run the same command again. The frontier is the same file.

```bash
dotnet run --project src/ScrapePipeline.Worker   # killed at page 3,412
dotnet run --project src/ScrapePipeline.Worker   # picks up where it stopped
```

On start the worker counts rows left in `inflight` (dequeued by a process that no longer exists),
re-queues them, and logs it:

```
warn: shutdown requested; the frontier stays on disk and the next run resumes
info: requeued 1 URL(s) left in flight by the last run
```

Already-stored rows are not re-extracted as new: `stable_id` is unique, so a refetched page updates
`last_seen_at` and `times_seen` instead of duplicating.

To see what a run did before deciding to resume:

```bash
sqlite3 data/scrape.db "select profile, started_at, completed, pages_fetched from run order by id desc limit 5"
sqlite3 data/scrape.db "select outcome, count(*) from fetch_log group by outcome order by 2 desc"
sqlite3 data/scrape.db "select url from fetch_log where outcome in ('blockedbyrobots','skippedbyrules') limit 20"
```

## Replaying the failures only

`url.state = 'failed'` rows are the URLs that exhausted their retry budget. They can never be
re-queued by the crawler itself — `dedup_key` is unique — so a replay is one statement:

```bash
sqlite3 data/scrape.db "update url set state='pending', available_at=strftime('%Y-%m-%dT%H:%M:%S.0000000+00:00','now') where state='failed'"
dotnet run --project src/ScrapePipeline.Worker -- --crawler:MaxPages=20
```

The same trick with `state = 'done'` re-crawls everything the run already finished, which is how a
price monitor becomes a scheduled job: one command nightly, the second run's `item_change` rows are
the report.

## What the exports look like

`out/books.csv` is UTF-8 **with a BOM** (Excel reads `£` correctly), CRLF line endings, RFC 4180
quoting, and every cell whose text begins with `=`, `+`, `-` or `@` prefixed with an apostrophe so
a scraped product name cannot become a formula when the file is double-clicked:

```csv
title,price,currency,rating,availability,detailUrl,imageUrl,_source_url,_depth,_first_seen_utc,_last_seen_utc,_changed_utc,_times_seen
"A Light in the Attic",51.77,£,Three,"In stock (22 available)",https://books.toscrape.com/catalogue/a-light-in-the-attic_1000/index.html,https://books.toscrape.com/media/cache/fe/72/fe72f053241324b9cbee1a819eed7530.jpg,https://books.toscrape.com/catalogue/category/books/travel_2/index.html,1,2026-05-01T12:00:00.0000000+00:00,2026-05-01T12:00:00.0000000+00:00,,1
```

The `_`-prefixed columns are the pipeline's own, so a client can see which page a row came from and
whether it changed. `out/books.json` is the same rows as an array of objects, with blank values
absent rather than null.

## Docker

```bash
docker build -t scrape-pipeline .
docker run --rm \
  -v "$PWD/data:/app/data" \
  -v "$PWD/out:/app/out" \
  -e crawler__Profile=quotes.toscrape.com.json \
  -e crawler__MaxPages=10 \
  scrape-pipeline
```

The image is the ASP.NET 8 runtime layer, non-root, with `data/` and `out/` declared as volumes.
The SQLite file lives on the mount, so a container restart resumes instead of starting over.

```bash
# recipes are baked into the image; mount your own to add a site
docker run --rm -v "$PWD/sites:/app/samples:ro" -e crawler__Profile=client-shop.json scrape-pipeline
```

## Scheduled runs

```
15 3 * * *  cd /srv/scrape && /usr/local/bin/scrape-pipeline >> /var/log/scrape.log 2>&1
```

Exit code `0` means the queue drained or a budget stopped it cleanly; `1` means the run did not
finish. `Completed` in the `run` table is the same fact, queryable without the log:

```bash
sqlite3 data/scrape.db "select profile, started_at, completed from run order by id desc limit 1"
```

A run that produced zero rows is a successful exit code and a wrong answer, which is why the log
line reports `0 pages, 0 new rows` and the diagnostics field carries
`no element matched "article.product_pod"` when a site changes its markup.

## CI

[.github/workflows/ci.yml](../.github/workflows/ci.yml) does three things on every push:

1. `dotnet build` and `dotnet test` (the suite makes no network calls).
2. `dotnet run` with a two-page budget against books.toscrape.com.
3. Asserts the CSV exists, has the metadata columns, and contains no unguarded leading `=` in an
   unquoted field.

Step 2 is the part worth keeping in a portfolio repo: it proves the whole graph — real HttpClient,
real TLS, real `robots.txt`, real AngleSharp, real SQLite — wires together, which is the class of
bug a fully mocked suite cannot see. It is also the step that will fail first when a sandbox site
changes its markup, and the diagnostic line in the log says which selector stopped matching.
