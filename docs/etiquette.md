# Etiquette

What this crawler promises a site owner, and where in the code each promise is kept. The
sandbox sites exist for practice, but the same defaults are what make the code usable against
something real.

## robots.txt

Implemented against [RFC 9309](https://www.rfc-editor.org/rfc/rfc9309) plus the conventions every
major crawler follows (`RobotsParser.cs`, `RobotsRuleSet.cs`):

- **The most specific `User-agent` block wins.** A block naming this bot's token beats the `*`
  block; matching is the case-insensitive substring RFC 9309 describes, so `User-agent: scrape`
  covers `scrapepipeline-demo/1.0`.
- **Longest matching path rule wins**, and an `Allow` and `Disallow` of equal length resolve in
  favour of `Allow` — the resolution Google, Bing and the RFC all describe.
- **`*` matches any run of characters and `$` anchors the end** (`/admin/*$` style patterns work).
- **An empty `Disallow:` allows everything** for that agent. Treating it as a block is the classic
  bug in a first robots parser; the test for it exists because that bug silences a whole crawl.
- **Consecutive agent lines share one rule block** (`User-agent: a` / `User-agent: b` / `Disallow:
  /x`), which many hand-written parsers get wrong.
- **A 401 or 403 on `/robots.txt` means disallow everything.** A policy file behind authentication
  is not an open invitation. A 404 or a 5xx means "no rules", and the answer is cached for five
  minutes rather than an hour, so a temporary outage does not become an unpolite hour.
- **Sitemap lines are collected, never turned into rules.**
- **The rules are applied every time a URL comes off the queue.** A page held back by politeness
  goes through the same judgement again when it becomes due, so a decision made an hour before the
  request is not the one the request is based on.

`robots.txt` is fetched once per origin per day (`robotsCacheHours`, default 24) and the body is
stored in the database with `stored_at`. `SqliteRobotsCache.AuditAsync` prints when each origin was
last asked — which is the difference between telling a site owner you obeyed them and showing them.

Blocked URLs are **never sent**. They get a `fetch_log` row with outcome `blockedbyrobots` and no
status code, and `RefusedAsync()` lists them. That table is the audit trail; a crawler that fetches
and then discards the body is not obeying anything.

## Rate limits

`PolitenessGate`, per host, decided before a request is made rather than slept after:

- **`requestsPerSecond` (default 0.5)** as a token bucket, so 2 requests per second is a ceiling and
  not a burst allowance.
- **`minIntervalMs` (default 2000)** between any two requests to the same host. One host is one
  server; `shop.example` and `cdn.shop.example` are the same shop even if the bucket is not.
- **`burstCapacity` (default 1)** deliberately small. A burst that is legal by average is still a
  burst.
- **Penalty.** A 429 or a 5xx pushes that host's next request later, exponentially, up to
  `maxPenaltySeconds` (600). Other hosts are unaffected — an unrelated site's outage is not this
  crawl's throttle.
- A wait that comes out negative is zero, not "ahead of schedule": the gate can delay work, it
  cannot bank it.

None of this is a `Thread.Sleep` in the fetch path. The loop asks `NextDueAsync()` how long to wait
and waits exactly that, which is what lets the behaviour be tested as arithmetic on a fake clock.

## Backoff and `Retry-After`

`RetryDecider` reads a response as *store*, *retry*, or *give up*:

| Response | Decision |
| --- | --- |
| 2xx, 3xx | not a retry |
| 404, 410 | permanent: the URL is marked, never retried again |
| 401, 403, 400, 405… | a refusal, not a hiccup: retrying an authorisation problem is a way to get blocked |
| 408, 429, 500, 502, 503, 504 | retry within budget |

- **A server's `Retry-After` beats the schedule.** Both forms work: seconds, and an HTTP date.
- Without a hint: exponential from `baseDelayMs` (500), capped by `backoffCapMs` (30 000) and then
  again by `maxRetryDelaySeconds` (120) so a run with a wall-clock budget cannot sleep past it.
- **Deterministic jitter** (FNV-1a on the URL and attempt, ±25% by default). Random jitter would
  make the retry tests non-reproducible; the same URL retries with the same spacing, and two
  different URLs in the same failure storm do not wake up on the same tick.
- **`maxAttempts` counts requests, not retries.** 4 means four total. A budget of 1 means never
  retry. (This was an off-by-one in the first draft, found by the budget tests.)

## Identity

`UserAgent` defaults to something that says what it is and where to learn more:

```
scrapepipeline-demo/1.0 (+https://github.com/wangzhihong/dotnet-data-pipeline)
```

A URL a site owner can read is the point. Rotating user agents to dodge a blocklist is a different
program, and it is not what the seams in this one are for.

## Budgets

A crawl should stop on purpose, and say why. `StopReason` is one of `drained`, `page budget`,
`request budget`, `deadline`, `cancelled`, `no seeds`, `settings invalid`, `crashed`, and every one
of them is logged with the counters.

| Setting | Default | Guards against |
| --- | --- | --- |
| `maxPages` | 40 | a site whose link graph is bigger than anybody guessed |
| `maxRequests` | 80 | retries and robots fetches, which are requests too |
| `maxRuntimeSeconds` | 420 | a job that outlived its maintenance window |
| `maxQueuedUrls` | 1500 | a queue that grows faster than it drains — new links stop being added |
| `requestTimeoutSeconds` | 30 | one slow page holding the loop |
| `maxBodyBytes` | 1 500 000 | a "product page" that is really a 400 MB video |

`maxRequests` must be at least `maxPages`, and `Validate()` says so at startup — a config where the
request budget is smaller than the page budget is a crawl that stops before it meant to.

## `ignoreRobots`

The switch exists, defaults to `false`, and turning it on requires a sentence:

```json
"ignoreRobots": true,
"ignoreRobotsConfirmation": "sandbox site maintained for scraping practice; written permission in ticket 42"
```

Without the confirmation the run refuses to start. That is not decoration: the usual way a polite
crawler becomes an abusive one is a config copied from a previous client, and the consequence is
someone's office IP range on a shared blocklist. The switch is for the cases where you own the
site, have written permission, or are pointed at a sandbox whose `robots.txt` is an artefact of the
hosting rather than a wish.

## Not covered here

`robots.txt` is a floor, not a ceiling. Nothing in this code reads a `terms-of-service`, checks
`X-Robots-Tag`, respects a DMCA notice, or knows about `Crawl-delay` beyond treating it as an
unknown directive. Rate limiting is a technical mechanism; whether a given site *consents* is a
question for the person who chose the target.
