# Architecture

## The shape

```
                    ┌──────────────────────────────────────────────┐
   appsettings ───▶ │  Worker: composition, settings, exit code    │
                    └───────────────────┬──────────────────────────┘
                                        │ builds
                    ┌───────────────────▼──────────────────────────┐
                    │  Core: CrawlerEngine + every policy          │
                    │  (robots, politeness, retry, budgets, urls)  │
                    └───────────────────┬──────────────────────────┘
        interfaces declared here        │ implemented there
   ┌──────────────┬─────────────────┬───┴────────────┬──────────────────┐
   ▼              ▼                 ▼                ▼                  ▼
Http          Web              Storage             Tests            (future)
HttpClient-   AngleSharp       SQLite/Dapper       fakes: fixed
Transport     extractor        frontier,items,     clock, canned
+ encoding                     log,run,export      transport
```

`Core` has no package reference to AngleSharp, HttpClient or SQLite. That is not purity for
its own sake: the three behaviours most likely to be wrong — the robots rule precedence, the
backoff schedule, the frontier's dedup — are pure functions of small values, and being able
to call them without a socket or a file is what makes them testable in milliseconds.

## The crawl loop

`CrawlerEngine.RunAsync` is a single-threaded loop over the persisted frontier:

1. **Take work.** `IFrontier.DequeueAsync(now)` flips one row to `inflight` in the same
   statement that reads it. A crash between "read" and "mark" is therefore impossible, and a
   second worker could be added later without both of them receiving the same URL.
2. **Wait if there is none.** `NextDueAsync()` says how long; the loop sleeps exactly that
   long instead of polling. This is where politeness becomes *scheduling* rather than
   `Task.Delay` sprinkled through the code.
3. **Judge the URL again.** `LinkScout` filtered on the way in, and robots is consulted now —
   after the wait, because a policy file cached an hour ago may have changed and the decision
   has to be the one that was true when the request was made.
4. **Fetch with retry.** `RetryDecider` turns a response into *store it*, *retry after X*, or
   *give up*; `BackoffPolicy` produces a jittered delay from a per-URL seed so 200 retries of
   one bad page do not line up on the same tick; the gate penalises the host so the next URL
   for that host waits longer.
5. **Extract once.** `IExtractor` returns rows *and* the links found on the page. Parsing twice
   would double the one cost a scrape cannot avoid.
6. **Store.** `IItemStore.UpsertAsync` answers the only question that makes a repeat crawl
   useful: new, or changed? The change lands in `item_change` with the value it replaced.
7. **Queue the next page.** `EnqueueLinksAsync` inserts against a unique `dedup_key` and stops
   at `MaxQueuedUrls`.
8. **Log the decision.** Every URL gets a `fetch_log` row — including the ones refused without
   a request, which are the rows a site owner actually wants to see.

Three seams make step 1–8 assertable: `IClock`, the injected `Delay` function on
`CrawlerSetup`, and the `IFrontier`/`IHttpTransport` interfaces. `EnginePolicyTests` advances a
`FixedClock` instead of sleeping, which is why a test for "429 with Retry-After: 5 is retried
five seconds later, not at the backoff's own number" runs in microseconds and asserts
`Entries[1].At - Entries[0].At == 5s`.

## Why SQLite rather than Redis or Postgres

The queue and the results are one file, in one process, on one host. SQLite gives:

- **Atomic persistence for free.** A crash leaves committed rows, not a half-flushed buffer.
  Redis would need AOF tuned, Postgres would need a server running to demo a crawl.
- **`INSERT … ON CONFLICT DO NOTHING`** as the dedup mechanism. The uniqueness constraint *is*
  the "never queue twice" guarantee; no read-modify-write race to reason about.
- **`UPDATE … RETURNING`** as the claim mechanism, so handing out work is one statement.
- **One file to ship to a client**, and one `sqlite3` command to audit it.

The cost is honest and stated in `SqliteDatabase`: one writer at a time, hence one connection.
WAL is what makes it livable — it is the difference between "the export query blocks the crawl"
and "the export runs while the crawl runs". Swapping in Postgres means changing
`Composition.cs` and writing one `IFrontier`/`IItemStore` pair; nothing in `Core` knows.

## Data identity

Two hashes, deliberately different:

- `stable_id` — identity, from the recipe's `keyField` (normalised: trimmed, lowercased, runs of
  whitespace collapsed). Two URLs, one book, one row.
- `content_hash` — state, from every field's *name and value* (nulls written as `<null>`).
  Names go in so that repointing a selector from price to review count is a change rather than
  a row that looks identical.

`StableId` falls back to the content hash when no key is configured, which is the classic way a
first scrape "works" and then lies: every price move becomes a new product. `docs/recipes.md` is
mostly about choosing the key for that reason.

## Timestamps

Every stored time is UTC ISO-8601 with the `"o"` format, so every value has the same shape and
**text order equals time order**. `ORDER BY available_at` is then a correct due-time sort, and a
run's rows can be ordered from a machine in another timezone without knowing what the writer's
local time was.

## Failure policy

Nothing in the loop throws at the caller except a bad recipe, which is refused before the first
request. Within a run:

| Failure | Response |
| --- | --- |
| `robots.txt` unreadable (404/500) | allow, cached for 5 minutes, re-asked soon |
| `robots.txt` 401/403 | treat as disallow-everything: a policy file behind auth is not an open invitation |
| unparseable HTML | `ExtractResult.Diagnostic`, run continues |
| regex timeout (1s) | that field is null, run continues |
| undecodable body | Latin-1 fallback, so the damage is visible instead of silent |
| killed process | `run` row keeps `finished_at IS NULL`, in-flight rows are re-queued at startup |
| any exception | logged, ledger closed with `stop_reason = "crashed"`, exit code 1 |
