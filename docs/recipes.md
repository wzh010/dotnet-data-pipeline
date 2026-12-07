# Site recipes

A recipe is one JSON file: what to fetch and which parts of a page become which columns.
Politeness is *not* in it — requests per second, retry budgets and the database path are
operator decisions in `appsettings.json`, so that the same site cannot be crawled at 5 rps
because somebody edited a config file they thought was about selectors.

Two ship with the repo and both are load-tested in CI:
[samples/books.toscrape.com.json](../samples/books.toscrape.com.json) (listing page),
[samples/quotes.toscrape.com.json](../samples/quotes.toscrape.com.json) (multi-value tags and
pagination), and [samples/books-detail.json](../samples/books-detail.json) (one row per page).

## Reference

### Top level

| Key | Default | Meaning |
| --- | --- | --- |
| `name` | — | required; also the label on the `run` ledger row |
| `description` | null | why this recipe exists, written for the person who inherits it |
| `seedUrls` | — | at least one absolute http(s) URL |
| `follow` | see below | which discovered links are worth a request |
| `extract` | — | the item selector and its columns |
| `extractPathPrefixes` | `[]` | only pages whose path starts with one of these are parsed for rows; empty means every page |

### `follow`

| Key | Default | Meaning |
| --- | --- | --- |
| `sameOriginOnly` | `true` | refuse links to other hosts |
| `treatWwwAsSameOrigin` | `true` | `www.shop.example` and `shop.example` are one site |
| `maxDepth` | `2` | 0–12; seeds are depth 0 |
| `allowPathPrefixes` | `[]` | empty means "any path robots allows" |
| `denyPathPatterns` | `[]` | globs against the path: `/basket*`, `*logout*` |
| `skipExtensions` | `.pdf .jpg .png .js .css …` | files, not pages — fetching these is how a crawl dies |
| `maxLinksPerPage` | `200` | a page with 4,000 links is usually a calendar or a login loop |

An empty `denyPathPatterns` entry is a validation error rather than a silent rule: `""` matches
every URL, and a recipe that quietly queues nothing is the worst kind of working recipe.

### `extract`

| Key | Meaning |
| --- | --- |
| `itemSelector` | the repeating unit — one row per matched element. Empty means the whole document is one row (a detail page) |
| `keyField` | the column whose value identifies the row across runs |
| `fields` | at least one |

### A field

| Key | Meaning |
| --- | --- |
| `name` | column name; must be unique |
| `selector` | CSS against the item element; empty means the item element itself |
| `attribute` | attribute to read instead of text. Omit or `"text"` for text content |
| `regex` | applied after whitespace collapsing; the first capture group wins unless `group` says otherwise |
| `group` | explicit capture group number |
| `kind` | `Text` `Price` `Date` `Number` `Currency` `Url` |
| `dateFormat` | an explicit `yyyy-MM-dd`-style hint for dates too odd to guess |
| `many` | match every element and join with `\|` into one column |
| `required` | a row missing this field is dropped, not stored blank |

Order matters: **select → read → collapse → regex → coerce → blank-to-null**. Each step exists to
undo one specific thing real HTML does to a value.

## The parts that decide whether run two is useful

### `keyField`

`stable_id` comes from this column, so it decides whether a price change updates a row or creates
a second product.

```json
"extract": {
  "itemSelector": "article.product_pod",
  "keyField": "title",
  "fields": [ { "name": "title", "selector": "h3 a", "attribute": "title", "required": true } ]
}
```

Good keys: a title, an SKU, a permalink's slug. Bad keys: a price (it changes), a position index
(the listing reordered), the URL (the site moved the page and you lost the history).

With no `keyField`, identity falls back to the content hash — which means "this exact page state",
so a book found from two categories becomes two rows. Sometimes that is what you want; it should
be a decision, and the tests in `ExtractorTests` pin both behaviours down.

### `kind`

| kind | `"£\n 19.99"` becomes | notes |
| --- | --- | --- |
| `Price` | `19.99` | decimal separator inferred; `PriceFormat` is overridable in code for a site that needs it |
| `Currency` | `£` | the symbol, without the number, so a mixed-catalogue site is queryable |
| `Number` | — | digits plus one separator, for "12,345 in stock" |
| `Date` | `2026-05-03T00:00:00.0000000+00:00` | normalised when it parses, **passed through** when it does not, so a wrong `dateFormat` is visible |
| `Url` | absolute | resolved against the page URL — this is why `?page=2` works and raw hrefs are never stored |
| `Text` | `£ 19.99` | collapsed whitespace only |

### `many`

```json
{ "name": "tags", "selector": "a.tag", "kind": "Text", "many": true }
```

One column, `science|fiction`. Flat is what a CSV and a client's spreadsheet need; `item_change`
keeps the history if you would rather split it later.

## A detail-page recipe

One item per page means an empty `itemSelector` and selectors that run against the document:

```json
{
  "name": "books-detail",
  "seedUrls": ["https://books.toscrape.com/catalogue/a-light-in-the-attic_1000/index.html"],
  "follow": { "sameOriginOnly": true, "maxDepth": 1, "denyPathPatterns": ["*/page-*.html"] },
  "extract": {
    "itemSelector": "",
    "keyField": "title",
    "fields": [
      { "name": "title", "selector": "div.product_main h1", "required": true },
      { "name": "price", "selector": "p.price_color", "kind": "Price" },
      { "name": "upc", "selector": "table.table-striped tr:nth-child(1) td", "regex": "([0-9A-Za-z]{13})" },
      { "name": "stock", "selector": "p.availability", "regex": "(\\d+) available" },
      { "name": "cover", "selector": "div.item img", "attribute": "src", "kind": "Url" }
    ]
  }
}
```

One item selector per run is a deliberate limit: a recipe that could extract two kinds of thing
from one page is a recipe whose columns mean different things on different rows. The full version
of this recipe ships as
[samples/books-detail.json](../samples/books-detail.json).

## Validation

`ProfileLoader.Validate` runs before the first request and returns *every* problem at once — a
missing name, a seed that is not a URL, duplicate column names, a `kind: Url` field with no
`attribute`, a `keyField` that is not a declared column, an unparseable CSS selector, an invalid
regex, `maxDepth` out of range. Compiling the selectors at load time is the point: at query time a
bad selector is a silent empty result set, and an empty table looks exactly like an empty site.

```
books.json: 3 problem(s)
  - extract.key "sku" is not one of the declared fields
  - field "cover": "div.item img[" — Unexpected character '[' in selector
  - follow.maxDepth must be 0..12, got 40
```

`dotnet run` exits `64` on this, and CI treats it as a build failure — the recipes in `samples/`
are loaded by a test for that reason.
