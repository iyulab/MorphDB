# API Reference

> **This document describes `main`, which is ahead of what you can run.** Anything here the
> published image does not serve yet carries a **Since x.y.z** marker naming the release that will
> bring it. Everything else is in the published version, **0.49.0** — the one the README pins.
> To read the reference for a release rather than for `main`, open this file at its tag:
> `docs/API.md` at `v0.49.0`.
>
> The marker is one-directional by nature: it can say that a documented behaviour is unreleased,
> and no check can find a behaviour someone forgot to mark. What is held is that a marker names a
> version the published one has not reached, and that the version named above is the one the README
> pins — so a release cannot quietly leave either of them behind.

## Scoping a request

Every schema and data endpoint applies to one project. Say which:

```http
X-Project-Id: <project id>
```

A request that omits it is answered with `400` and the code `MISSING_PROJECT`; a request that sends
it but not as a GUID gets `400 INVALID_PROJECT_ID` instead — the two are distinguished because only
the second one told the caller something it can act on. A well-formed id that names no project (never
created, or deleted) is answered `404 PROJECT_NOT_FOUND` before the request does anything, so create
the project (`POST /api/projects`) before scoping requests to it. The same holds on GraphQL (an
error with `extensions.code` `PROJECT_NOT_FOUND`, and no field resolves), OData, and the real-time hub
(the connection is refused).

### What this is not

**A project is a schema namespace, not a trust boundary, and the header is not a credential.** The
project exists so MorphDB can operate physical schemas on its own judgement — it is an internal
operating unit, not a multi-tenancy feature.

Whether a request needs a credential is a separate question, and the answer depends on one thing:

- **No master secret injected — the default.** No endpoint requires authentication; the service has
  none. A request carrying only `X-Project-Id` is served.
- **A master secret injected.** Every endpoint except the health and metrics probes requires
  `Authorization: Bearer <secret>`. See [Connection secrets](#connection-secrets).

Either way, never forward a project id supplied by a browser or an end user — whoever picks that
value picks which schemas they read. And in the default shape, run MorphDB where only your
application can reach it and decide there who may see what.

### Choosing the project id

Creating a project answers with the id it generated, and a caller that can read that answer needs
nothing else. A deployment often cannot: the manifest that creates the project and the manifest
that scopes requests to it are written before either runs, so an id that only exists after startup
has nowhere to be written down.

Say which id instead:

```http
POST /api/projects
{ "projectId": "0197c0de-0000-4000-8000-000000000001", "name": "orders" }
```

The id is then a constant of the deployment rather than something discovered at runtime, and
re-running the same request answers `409 DUPLICATE_PROJECT_ID` — enough for a start-up step to
treat "already created" as success. Two start-up steps racing for the same id get the same answer:
one is created and every other is a conflict, so the reply does not depend on which of them arrived
first. Omit the field and MorphDB generates one, which is what an application creating projects on
the fly should keep doing.

A project's schemas are named from its **whole id** (`p_<32 hex digits>_sys` / `_dat`), so any two
ids are two projects — time-ordered ids (UUIDv7) created together included. Projects created by
MorphDB 0.12 and earlier keep the schemas they were given, named from the first eight hex digits; the
names are recorded with each project (`systemSchema` / `dataSchema` in its response) and are what
MorphDB operates on.

## REST API

### Schema Management (DDL)

```yaml
# Tables
POST   /api/schema/tables                      # Create table
GET    /api/schema/tables                      # List tables
GET    /api/schema/tables/{name}               # Get table details
PATCH  /api/schema/tables/{name}               # Update table
DELETE /api/schema/tables/{name}               # Delete table

# Columns — addressed by their table and name, like tables
POST   /api/schema/tables/{name}/columns       # Add column
PATCH  /api/schema/tables/{name}/columns/{col} # Update column
DELETE /api/schema/tables/{name}/columns/{col} # Delete column

# Relations & Indexes
POST   /api/schema/relations                   # Create relation
DELETE /api/schema/relations/{id}              # Delete relation
POST   /api/schema/tables/{name}/indexes       # Create index
DELETE /api/schema/indexes/{id}                # Delete index
```

**A schema change happens whole or not at all.** Creating, changing or deleting a table, a column, an index,
a relation or a view builds or changes the physical object and writes what describes it (and the version
and the change-log entry) in one transaction. A request that fails — a refusal, an error, or the service
going down before the change commits — leaves the schema as it was, so the same request can be sent again;
there is no state in which a column exists that nothing describes, or a description of one that is gone.

**A table can carry its creator's notes.** `metadata` on `POST /api/schema/tables` is a map of
strings MorphDB stores with the table, returns as `metadata` on every table response, and never
reads — which writer owns the table, what produced it:

```json
{ "name": "orders", "columns": [ … ], "metadata": { "owner": "billing-sync", "origin": "projection" } }
```

The notes are recorded when the table is created, with it, and are not changed afterwards: a writer
that drops and recreates its table gives them again, and a writer that finds a table carrying another
writer's notes can tell it is not its own before replacing it. A table created without them reads
`{}`. At most 32 entries, keys 1–128 characters and not blank, values up to 1,024 characters;
anything else is refused with `400 VALIDATION_ERROR` and no table is created. A project's own notes
live in its settings (`settings.metadata`).

A relation is a **virtual** foreign key: it is metadata this layer checks, not (by default) a
constraint the database holds. Two flags decide how far that goes, and both default to `true`:

```json
{
  "name": "fk_orders_customer",
  "sourceTable": "orders", "sourceColumn": "customer_id",
  "targetTable": "customers", "targetColumn": "_id",
  "type": "one-to-many",
  "enforceOnWrite": false
}
```

- **`enforceOnWrite`** — whether writes are checked against the relation. Set `false` to declare the
  link without gating writes on it: joins and navigation still see it, but a row referencing a
  missing parent is accepted. This is what a caller that **rebuilds tables wholesale** needs — when
  tables are dropped and reloaded independently, a child can be written before its parent has been
  reloaded, and enforcing would reject data that is consistent at its source. A non-enforcing
  relation also gets no physical constraint, so nothing rejects the write underneath either.
- **`virtualCascade`** — whether cascade behaviour is handled at the application layer.

`type` is `one-to-one`, `one-to-many` (the same shape is accepted written from the source's end,
`many-to-one`) or `many-to-many`; `onDelete` is `no-action` (default), `cascade`, `set-null`,
`set-default` or `restrict`. Anything else is refused (`400 INVALID_ARGUMENT`) rather than read as a
default.

Both are echoed back on the response, so you can see what you got rather than what you asked for.

**Omit `enforceOnWrite` and the project answers.** A deployment that rebuilds its tables wholesale
would otherwise have to repeat `"enforceOnWrite": false` on every relation, and the first one that
forgets enforces:

```http
PATCH /api/projects/{id}
{ "settings": { "defaultEnforceOnWrite": false } }
```

The default is `true`, so a project that says nothing enforces. A relation that states its own value
overrides it in either direction. The answer is resolved **when the relation is created** and stored
on it, so changing the project default later leaves existing relations as they are — the physical
constraint was decided at the same moment, and a relation cannot start claiming enforcement that
nothing behind it holds.

A relation goes with the column it is declared on: deleting `sourceColumn` deletes it (a release before 0.42.0 leaves it listed). The column it points
at stays while it does: deleting `targetColumn`, either end of a `many-to-many` relation, or making `targetColumn` no longer
unique under an enforcing relation is refused with `400 COLUMN_USED_BY_RELATION`, naming the relation.

> `settings` replaces the whole object rather than merging, so send every setting the project should
> end up with — see [Audit retention](#audit-retention).

```yaml
# Schema Changelog
GET    /api/schema/tables/{name}/history       # Table change history
GET    /api/schema/changelog                   # Schema changelog across this project's tables
```

### Column types

The `type` of a column declaration takes one of the names below (case-insensitive; the aliases in
the second column are accepted and normalized to the name). The storage column is the PostgreSQL
type the value is kept in; how a value is validated or rendered on the way in and out belongs to
the type, not to the storage, so two types that share a storage column are still different types.

| `type` | Also accepted | Stored as | Notes |
|--------|---------------|-----------|-------|
| `text` | `string` | `text` | |
| `longtext` | | `text` | |
| `integer` | `int` | `integer` | Widens to `biginteger` and `decimal` — see [Update Column](#update-column) |
| `biginteger` | `bigint`, `long` | `bigint` | |
| `decimal` | `number`, `float`, `double` | `numeric` | Holds 28–29 significant digits and at most 28 decimal places. A number with more is refused with `400` (`VALIDATION_ERROR` on a write, as a value of the wrong type is), not stored rounded. How a number is spelled does not matter: `1e3`, `1000` and `1000.00` are one value |
| `boolean` | `bool` | `boolean` | |
| `date` | | `date` | |
| `datetime` | `timestamp` | `timestamptz` | |
| `time` | | `time` | |
| `uuid` | `guid` | `uuid` | |
| `json` | `jsonb` | `jsonb` | |
| `array` | | `jsonb` | |
| `email` | | `text` | |
| `url` | | `text` | |
| `phone` | | `text` | |
| `singleselect` | | `text` | |
| `multiselect` | | `jsonb` | |
| `relation` | | `uuid` | Configured through the relation fields of the declaration |
| `rollup` | | — (virtual) | Declared with a `rollup` object; no storage column, computed on read |
| `formula` | | — (virtual) | Declared with a `formula` object — see [Formula columns](#formula-columns); no storage column |
| `attachment` | | `jsonb` | See [Attachment Type](#attachment-type) |
| `createdtime` | | `timestamptz` | Defaults to `now()` |
| `modifiedtime` | | `timestamptz` | Defaults to `now()` |
| `createdby` | | `uuid` | |
| `modifiedby` | | `uuid` | |

Two further names exist in the vocabulary and are **refused** at column creation with
`400 INVALID_ARGUMENT`, because nothing implements them: `lookup` and `computed`. A lookup column
is declared with a lookup object beside its result type, not by naming a type — and, like rollup
and formula columns, is then virtual. The error message of an unknown or refused type lists the
accepted names, derived from the same table the server uses.

### Time zone

*Since 0.48.0.* Everything is read and computed in UTC, whatever zone the service or the database server runs in. An
instant written without an offset (`2026-12-29T03:00:00`) is UTC on every door — a write, an import, a default, a filter,
a CHECK — and one written with an offset is the instant it names. A `date` or `time` column stores the day or the time of
day as written; one written as an instant with an offset is stored as its UTC day or time. The date functions of a
[formula](#formula-columns) take the day and the hour in UTC, and `TODAY` is the UTC day.

### Data Operations (DML)

```yaml
# CRUD - Auto-generated per table
GET    /api/data/{table}                       # List records
GET    /api/data/{table}/{id}                  # Get single record
POST   /api/data/{table}                       # Create record
PATCH  /api/data/{table}/{id}                  # Update record
DELETE /api/data/{table}/{id}                  # Delete record

# Advanced
POST   /api/data/{table}/query                 # Complex query
```

> Batch writes live under `/api/batch`, not under `/api/data` — see [Batch Operations](#batch-operations).

### Query Parameters

```http
GET /api/data/customers?filter=grade:eq:VIP&orderBy=_created_at:desc&page=1&pageSize=20
```

| Parameter | Description | Example |
|-----------|-------------|---------|
| `filter` | Field filtering (`column:operator:value`) | `grade:eq:VIP`, `status:neq:inactive` |
| `orderBy` | Sort order (`column:asc` or `column:desc`), comma-separated keys. Without it rows come earliest first (`_id` ascending). A page's order always ends with `_id`, so rows that tie on the keys keep their place and consecutive pages neither repeat nor skip a row | `name:asc`, `_created_at:desc` |
| `search` | Full-text search across text columns | `john` |
| `select` | Comma-separated column names. `_id` is always fetched, so each row's envelope `id` is its own | `name,email,grade` |
| `state` | Row state filter (if enabled) | `valid`, `draft`, `error`, `all` |
| `includeDeleted` | On a [soft-delete](SYSTEM_COLUMNS.md#soft-delete) table, also return rows a delete has marked (`_deleted_at` set). Without it every read — list, total, filter, single record, aggregate, hierarchy walk, export — sees only unmarked rows, and a marked row read by id is `404` | `true` |
| `page` | Page number | `1` |
| `pageSize` | Records per page (max 1000) | `20` |
| `offset` | Rows to skip, instead of `page` — a slice that need not start on a page boundary. Refused (`400`) below zero or beside a `page` other than 1; the response's `pagination` then carries `offset` | `5` |
| `count` | Also count the rows the list matches: the response's `pagination` then carries `totalCount` and `totalPages`. Without it the list does not count — counting is a second statement over every matching row — and `hasNext` still says whether more rows follow (the page is read one row past its size), as PostgREST (`Prefer: count=exact`) and OData (`$count=true`) count only when asked | `true` |

A parameter the list does not take is refused with `400 INVALID_ARGUMENT`, naming it and listing the ones it takes: a
parameter spelled `fliter` narrows nothing, so it would answer every row with a `200`. (Parameter names are read
without regard to case, as they always were.) A view read (`GET /api/views/{name}/data`) is held to the same, and
refuses a negative `skip` or `take`.

#### Filter Operators

| Operator | Description | Example |
|----------|-------------|---------|
| `eq` | Equals | `status:eq:active` |
| `neq` | Not equals | `status:neq:deleted` |
| `gt` | Greater than | `price:gt:100` |
| `gte` | Greater than or equal | `age:gte:18` |
| `lt` | Less than | `stock:lt:10` |
| `lte` | Less than or equal | `score:lte:50` |
| `like` | Pattern match (case-sensitive, `%` wildcards) | `name:like:Jo%` |
| `ilike` | Pattern match (case-insensitive) | `name:ilike:jo%` |
| `contains` | String contains | `name:contains:john` |
| `startswith` | String starts with | `email:startswith:admin` |
| `endswith` | String ends with | `file:endswith:.pdf` |
| `isnull` | Column has no value — takes none | `closedAt:isnull` |
| `isnotnull` | Column has a value — takes none | `closedAt:isnotnull` |
| `in` | Value is one of a list — a JSON array | `status:in:["open","held"]` |
| `notin` | Value is none of a list — a JSON array | `id:notin:[3,7]` |
| `exists` | A row of another table holds this row's value and meets conditions — a JSON object | `id:exists:{"table":"lines","column":"order_id","filter":["qty:gt:4"]}` |
| `notexists` | No row of another table holds this row's value and meets conditions — a JSON object | `id:notexists:{"table":"lines","column":"order_id","filter":[]}` |

One `filter` parameter is one condition; repeat the parameter for more, and every condition applies:
`?filter=score:gte:20&filter=score:lt:40`. Only the first two colons separate, so a value may contain
colons and commas. `contains`, `startswith` and `endswith` ignore case and match the value literally —
`label:contains:50%` finds the text "50%", and `_` is an underscore, not a wildcard (`like`/`ilike` are
the operators that take a pattern). `isnull` and `isnotnull` take no value — `closedAt:isnull` (or
`closedAt:isnull:`); a value after them is refused with `400`. `in` and `notin` take their values as a
JSON array, whose quoting is what lets a value hold a comma (`label:in:["a,b","c"]`); an empty array
matches nothing for `in` and everything for `notin`. A list written any other way, a single value, or a
`null` in the list is refused with `400` (`isnull` is the condition that matches an empty column). The
query body (`POST /api/data/{table}/query`) and the aggregate filter take the same two operators with a
JSON array as `value`. Numbers and instants are read the same on every server (invariant
culture; an instant keeps its offset). A number compared with a `decimal` column is the
number as written — digits, a decimal point, an exponent (`1e3`), and no thousands separator — and one with
more digits than the column's values hold (`1e-30`) is refused with `400`. A malformed condition is refused with `400` rather than skipped,
since a dropped condition widens the result — and, for a bulk update or delete, the rows written.

The same conditions select rows for `DELETE /api/batch/data/{table}?filter=…` (repeatable) and for
`PATCH /api/batch/data/{table}`, whose body carries them as a list:
`{ "data": { "grade": "VIP" }, "filter": ["score:gte:90", "status:eq:active"] }`. Both require at least one
condition — without one the request is refused with `400` (`FILTER_REQUIRED`), never applied to every row.

A view read, `GET /api/views/{name}/data`, takes the same conditions — repeated `filter`, every one
applies — alongside `select`, `orderBy` (`column:asc|desc`, comma-separated) and `skip`/`take` paging. A
column the view does not have, or a condition the view cannot answer (`between`), is refused with `400`
(`INVALID_FILTER`).

`take` is at most 1000 rows (default 50). A larger `take` is refused with `400`
(`INVALID_ARGUMENT`); a table list cuts a larger `pageSize` instead. The view read pages by the caller's own
`skip`, so a page cut without a word would leave rows that no later page reads.

`exists` keeps the rows that have a related row — OData's `any()`, PostgREST's embedded filter. Its value
names the related `table`, the related table's `column` that holds this row's value of the filtered column,
and a `filter` list of conditions on the related rows (filter texts as above, or in a body
`{"column", "operator", "value"}` objects); every condition applies, and with none any related row counts.
`order_no:exists:{"table":"lines","column":"order_no","filter":["qty:gt:4"]}` finds the orders with a line
over four. The related table is read as any read of it is: a row a soft delete has marked does not count,
and its row-level security applies. It narrows reads — a row list, a query body, an aggregate, a GraphQL
`records` filter — and is refused (`400`) as a write's filter, inside another `exists`, and on a derived
(lookup, rollup, formula) related column. OData's `$filter` does not take it.

`notexists` is its negation — OData's `not any()`: it takes the same value and keeps the rows with no related
row the conditions keep, so with an empty `filter` list it keeps the rows with no related row at all
(`order_no:notexists:{"table":"lines","column":"order_no","filter":[]}` finds the orders without a line).
The related table is read the same way, and it narrows the same reads and is refused in the same places;
neither operator nests inside the other.

An operator outside this list is answered with `400` listing the supported set — it is never
silently coerced; the operator vocabulary above is the whole set, on every surface but OData.

### Complex query — `POST /api/data/{table}/query`

For predicates the flat `filter` parameter cannot express — AND/OR trees — post a filter tree.
A node is either a `condition` or a `group` (discriminated by `$type`); conditions use the same
operator vocabulary as the `filter` parameter above:

```http
POST /api/data/customers/query
Content-Type: application/json
X-Project-Id: <project id>

{
  "filter": {
    "$type": "group",
    "logic": "and",
    "filters": [
      { "$type": "condition", "column": "grade", "operator": "eq", "value": "vip" },
      { "$type": "condition", "column": "amount", "operator": "gte", "value": 50 }
    ]
  },
  "select": ["name", "amount"],
  "orderBy": ["amount:desc"],
  "page": 1,
  "pageSize": 10
}
```

- `filter` — optional; a `condition` (`column`, `operator`, `value`) or a `group` (`logic`:
  `"and"`|`"or"`, `filters`: child nodes).
- `select` — optional column list; omitted selects all. `_id` is always fetched even when left
  out, so the envelope `id` of every row is that row's own.
- `orderBy` — optional `column` or `column:desc` entries.
- `page` / `pageSize` — 1-based; `pageSize` is clamped to the server maximum.
- `offset` — rows to skip instead of `page`, as on the `GET` route.
- `includeDeleted` — `true` to also return soft-deleted rows, as on the `GET` route.
- `count` — `true` to also count the matching rows, as on the `GET` route.

The response is the same paged envelope as `GET /api/data/{table}`:
`{ "data": [...], "pagination": { "page", "pageSize", "offset", "totalCount", "totalPages", "hasNext", "hasPrevious" } }` — `offset` only when the request gave one, `totalCount` and `totalPages` only when it gave `"count": true`.
These examples run verbatim in the contract suite (`ComplexQueryApiTests`) — if the wire shape
drifts, the suite fails before the docs lie.

### Batch Operations

```yaml
POST   /api/batch/data                         # Mixed operations, in order, across tables
POST   /api/batch/data/{table}/insert          # Insert many into one table
PATCH  /api/batch/data/{table}                 # Update many, selected by filter
DELETE /api/batch/data/{table}?filter=...      # Delete many, selected by filter
PUT    /api/batch/data/{table}                 # Upsert one record, matched on key columns (201 inserted, 200 updated)
POST   /api/batch/data/{table}/seed            # Seed rows: upsert each, report inserted and updated
POST   /api/batch/data/{table}/replace         # Remove rows and insert records, in one transaction
POST   /api/batch/transaction                  # Atomic cross-entity operations
```

#### Replace a part of a table

*Since 0.45.0.* `POST /api/batch/data/{table}/replace` removes the rows that its `remove` groups select and
inserts its `records`, in one transaction. A reader sees the table as it was before or as it is after — never
with the rows removed and the new ones not yet in, as it can between a bulk delete and a bulk insert sent as
two requests. It is the route for a table kept as the copy of something else, rewritten as the source changes.

```http
POST /api/batch/data/orders/replace
Content-Type: application/json

{
  "remove": [
    ["order_no:in:[\"A-1\",\"A-2\"]"],
    ["source_doc:eq:d-17", "status:neq:archived"]
  ],
  "records": [
    { "order_no": "A-1", "source_doc": "d-18", "status": "open" }
  ]
}
```

- `remove` is a list of groups, each a list of `column:operator:value` conditions in the filter language of
  the other batch routes. The conditions of one group all apply; a row that any group selects is removed. A
  group with no condition is refused with `400 FILTER_REQUIRED`, so a replace cannot empty the table by
  accident. On a soft-delete table rows are marked deleted, as a bulk delete marks them.
- `records` are inserted once the rows are removed; a record without `_id` is assigned one.
- Either may be empty, not both (`400 EMPTY_BATCH`).
- If any record is refused (a required column missing, a constraint, a check), nothing is removed or
  inserted, and the answer is the refusal that record met.
- The answer is `200` with `{ "removed": <rows>, "inserted": <records> }` — a row two groups select is
  removed, and counted, once.
- One request is bounded by the body size limit (`413` beyond it): split a large replace into several,
  each atomic on its own.

An operation names a **table and a data method** — it is not an embedded HTTP request:

```http
POST /api/batch/data
Content-Type: application/json
X-Project-Id: <project id>

{
  "operations": [
    { "method": "INSERT", "table": "customers", "data": { "name": "Acme" } },
    { "method": "UPDATE", "table": "customers", "id": "…", "data": { "grade": "VIP" } },
    { "method": "DELETE", "table": "orders", "id": "…" },
    { "method": "UPSERT", "table": "customers", "data": { "email": "a@example.com", "name": "Acme" }, "keyColumns": ["email"] }
  ]
}
```

Operations run in order and are reported individually. **A batch containing failed operations still
returns 200** — read `results` rather than the status code:

```json
{
  "results": [
    { "index": 0, "success": true, "data": { "_id": "…" }, "affectedRows": 1 },
    { "index": 1, "success": false, "error": "null value in column 'name'" }
  ],
  "successCount": 1,
  "failureCount": 1
}
```

Inserting many rows into one table has a shorter form that takes a bare array and returns the same
response shape:

```http
POST /api/batch/data/customers/insert
[ { "name": "Acme" }, { "name": "Globex" } ]
```

It inserts all the rows or none, and sends them to the database together rather than one round trip
per row — the form to load many rows with. Each row is still validated and written as a single insert
would be, and a row may reference an earlier row of the same request. A refused row is named by its
position — `"details": { "[2].email": ["a value is required and cannot be null"] }` — or, when the database
refused it together with its neighbours in one statement, by that range (`[0]–[499]`).

---

### Hierarchy

A table whose rows point at a parent row — the `_parent_id` system column (`systemColumns.hierarchy`),
or any stored column holding a parent's `_id` — can be walked as a tree:

```yaml
GET    /api/hierarchy/{table}/{id}/ancestors     # Parent, grandparent, ... — nearest first
GET    /api/hierarchy/{table}/{id}/descendants   # Children, grandchildren, ... — nearest first
GET    /api/hierarchy/{table}/{id}/subtree       # The record and its descendants
GET    /api/hierarchy/{table}/{id}/path          # The record up to its root — root first
GET    /api/hierarchy/{table}/{id}/siblings      # Records with the same parent (roots are siblings of each other)
POST   /api/hierarchy/{table}/check-cycle        # Would giving recordId the parent newParentId make a cycle?
GET    /api/hierarchy/{table}/detect-cycles      # Records already in a cycle
```

| Query parameter | Routes | Meaning |
|---|---|---|
| `parentColumn` | all | The column that holds the parent's `_id`, by its declared name. Default `_parent_id`. A name the table does not store is `400 VALIDATION_ERROR` |
| `maxDepth` | ancestors · descendants · subtree · path | How many steps the walk may take. Default 100 |
| `includeSelf` | ancestors · descendants · siblings | Also return the record the walk starts from, at depth 0. Default `false` |
| `orderBy` | descendants · subtree | `column [asc\|desc]`, comma-separated, over the table's columns — within each depth. Anything else is `400 VALIDATION_ERROR` |

`check-cycle` takes `{"recordId": "…", "newParentId": "…", "parentColumn": "_parent_id"}` and answers
`{"wouldCreateCycle": true|false}`; `detect-cycles` answers `{"hasCycles", "cyclicRecordIds", "cycleDescriptions"}`.

A walk answers

```json
{
  "records": [{ "data": { "_id": "…", "title": "…" }, "depth": 1, "path": null }],
  "totalCount": 1,
  "maxDepth": 1,
  "reachedMaxDepth": false
}
```

`data` is the row in its declared names, as every other read returns it. `depth` counts steps from the
record the walk starts at (0 is that record). `path` is set only by `/path`: the `_id`s from the
record up to that row. `reachedMaxDepth` says the walk stopped at `maxDepth` rather than at the
tree's end. A walk reads only the rows the caller may read, like every other read: it stops at a
row a `Select` policy hides — what lies past it is not reached — and the record it starts from is
returned (`includeSelf`) only if the caller may read it. Descendants of a record the caller may not
read are still returned where the caller may read them; ancestors and siblings are found through the
record, so a record the caller may not read, or that does not exist, has none. An unknown table is
`404 TABLE_NOT_FOUND`.

### Views

A view is a stored query over tables and other views, read like a table.

```yaml
POST   /api/views                       # Create a view
GET    /api/views                       # List views
GET    /api/views/{name}                # Get a view and its columns
PATCH  /api/views/{name}                # Change a view
DELETE /api/views/{name}                # Delete a view
GET    /api/views/{name}/data           # Read the view's rows
POST   /api/views/{name}/refresh        # Refresh a materialized view
GET    /api/views/{name}/stale          # Whether a materialized view is out of date
```

```http
POST /api/views
X-Project-Id: <project id>

{
  "name": "open_orders",
  "baseTable": "orders",
  "columns": [
    { "source": "order_no", "alias": "order_no" },
    { "source": "customer.name", "alias": "customer" },
    { "expression": "qty * price", "alias": "total", "dataType": "decimal" }
  ],
  "joins": [ { "table": "customer", "condition": "orders.customer_id = customer._id" } ],
  "filters": [ { "field": "status", "operator": "eq", "value": "open" } ],
  "orderBy": [ { "column": "order_no" } ]
}
```

A column takes its value from a `source` (a column of the base table, or `table.column` of a joined one) or from an
`expression` over those columns (with the [functions an expression may use](#functions-in-an-expression)), and is read under its `alias`; `aggregation` (`count` `sum` `avg` `min` `max` `array_agg` `string_agg` `first` `last`; any other is `400`, *Since 0.46.1* — until then it was ignored) and a top-level `groupBy` make an aggregate view. `filters`
are the view's own and always apply; `joins`, `orderBy`, `limit`, `distinct`, `materialized`, `refreshPolicy`,
`refreshSchedule` and `description` are as the request names them. A view that names **no columns** (and does not
group) selects every column of its base table by the name the table's own reads use, with `_id`, `_created_at` and
`_updated_at` — never the table's physical names; columns of a joined table are named explicitly.

A join may be given an `alias`, and its columns are then written after the alias — `buyer.name` — in a condition, a `source`,
an `expression`, a filter, a grouping or an order (*Since 0.46.1* — until then an alias was taken and could not be used). It is what joins one
table twice, or a table to itself:

```json
"joins": [
  { "table": "customer", "alias": "buyer", "condition": "orders.buyer_id = buyer._id" },
  { "table": "customer", "alias": "payer", "condition": "orders.payer_id = payer._id" }
]
```

Two tables of a view under one name are refused with `400`: give each join of the same table an alias, other than the name of
another table the view reads. A column written after the name of a table joined twice under aliases is refused too, for it does
not say which. An alias belongs to the view and stays through a rename of the table.

A view reads a column through a rename, under the alias it had. The rename also rewrites the view's
declaration wherever it names the column, so the view can be changed afterwards (a release before 0.42.0 refuses every later
change of it with `400 INVALID_EXPRESSION`). A rename is refused with `400 COLUMN_USED_BY_VIEW` when a view that names the
column cannot name the new one (it contains a dot), or when a view over the table already uses the new name for something
else — a function in an expression, the alias of an aggregate it orders by. Deleting a column a view reads, or changing
its type, is refused with the same code, naming the view: change or delete the view first.

A view follows a rename of a table it reads in the same way (a release before 0.43.0 answers every later change of
it with `404 TABLE_NOT_FOUND`). The rename is refused with `400 TABLE_USED_BY_VIEW` when the view writes the table's name before a
column and the new name contains a dot, or when the view already uses the new name for something else —
the alias of another table it joins. Deleting a table a view reads is refused with `400 TABLE_HAS_DEPENDENTS`.

**A view may read another view** (*Since 0.47.0*; an earlier release answers `404 TABLE_NOT_FOUND`): `baseTable` and a
join's `table` take a view's name as they take a table's. It is how a value already aggregated is read again — the average
of order totals, a line's share of its order, the sums of two child tables side by side:

```json
{
  "name": "customer_orders",
  "baseTable": "order_totals",
  "columns": [
    { "source": "customer_id", "alias": "customer_id" },
    { "source": "total", "alias": "average_order", "aggregation": "avg", "dataType": "decimal" }
  ],
  "groupBy": ["customer_id"]
}
```

- Its columns are the ones that view names, by their `alias`; `_id` too is there only if the view gives it. A view that names
  no columns has all of those of the view it reads.
- Where a table and a view have one name, the name is the table's. A view keeps reading what it read when a table or a view
  is given that name later.
- Every table underneath is read through its policies as the caller, however many views are in between. A materialized
  view cannot be read by a view (`400 VALIDATION_ERROR`) — no policy filters the copy —, but one may read plain views.
- A view cannot be made to read itself, through others either: `400 VALIDATION_ERROR`, saying through which.
- A change of a view that takes away, renames or retypes a column a view above reads is refused with
  `400 COLUMN_USED_BY_VIEW`, naming the column and the views; columns may be added, moved, or removed when none reads them. A
  rename of the view is followed by the views above, and refused with `400 VIEW_USED_BY_VIEW` where a table's would be.
  Deleting a view another reads is refused with `400 VIEW_HAS_DEPENDENTS`.

`GET /api/views/{name}/data` takes `select`, `orderBy`, `skip` and `take`, and the conditions of a row list: repeat
`filter` for more than one, every condition applies. A column the view does not have is refused with `400`, and so is
a value that is not its column's type (`qty:eq:ten`), naming the column. A view is read through the policies of the
tables it reads (see the note on materialized views under [Row-Level Security Policies](#row-level-security-policies)).

## GraphQL

**Endpoint**: `/graphql`

**The schema is fixed and does not grow a type per table.** A table is named in an *argument* —
`records(table: "customers")` — and a row travels as the `Any` scalar under `data`, keyed by the
logical column names the table was declared with. Creating, altering or dropping a table changes
no part of this schema, which is why a client written against the operations below keeps working
as the tables beneath it change. There is no `customers` field, no generated `Customer` type, and
no per-table mutation or subscription.

**Introspection is refused outside the Development environment.** The published image runs with
`ASPNETCORE_ENVIRONMENT=Production`, so a `__schema` query there answers with `HC0046`
(`Introspection is not allowed for the current request`) rather than the schema. For those
deployments this section *is* the schema reference: the operations below are the whole root
surface, and a contract test holds them to what the server actually serves in both directions.

### Reading the schema

```graphql
query {
  health
  tables {
    name
    version
    columns { name type nullable unique indexed }
  }
}
```

```graphql
query {
  table(name: "customers") {
    name
    version
    columns { name type nullable unique indexed }
    indexes { name type unique columns }
    relations { name type sourceColumn targetTableId targetColumnId }
    createdAt
    updatedAt
  }
}
```

`table` answers `null` for a name the current project does not have. Physical names are never part
of either answer — see [SYSTEM_COLUMNS.md](SYSTEM_COLUMNS.md).

### Reading rows

```graphql
query {
  records(table: "customers", first: 10, filter: ["grade:eq:VIP"], orderBy: "name:asc") {
    edges {
      node { id data createdAt updatedAt }
      cursor
    }
    pageInfo { hasNextPage hasPreviousPage startCursor endCursor totalCount }
    totalCount
  }
}
```

`totalCount` — on the connection, on `pageInfo`, or both — is counted only when a query selects it,
and then once: like the REST list's `count=true`, it is a second statement over every matching row.
`hasNextPage` is answered without it (the page is read one row past `first`).

`filter` and `orderBy` are compact strings here, not input objects:

| Argument | Grammar | Notes |
|---|---|---|
| `filter` | a list of `column:operator:value` conditions, one per entry — `filter: ["grade:eq:VIP", "score:gte:10"]` | Read by the REST list's own code: the same operators, the same value reading, every condition applies, and only the first two colons separate (a value may hold commas). A single string is a list of one. A condition that does not parse, or an unknown operator, is refused (`INVALID_FILTER`) rather than skipped |
| `orderBy` | `column` or `column:asc`/`column:desc`, comma-separated | Defaults to newest first when omitted. Ends with `_id`, as on REST. Another direction is refused |
| `first` | page size | Defaults to 20, capped at 100 |
| `after` | a `cursor` from a previous page | Take it from `pageInfo.endCursor` — the value is opaque. A cursor is a row's position in the order asked for, so following `endCursor` reads every row once in that order; a page is read against the rows as they stand, and a row written meanwhile can shift later pages by one |

A single row is fetched by id:

```graphql
query {
  record(table: "customers", id: "00000000-0000-0000-0000-000000000000") {
    id
    data
    createdAt
    updatedAt
  }
}
```

### Aggregating

```graphql
query {
  aggregate(
    table: "orders"
    aggregations: [
      { function: COUNT, alias: "orders" }
      { function: SUM, column: "amount", alias: "revenue" }
    ]
    groupBy: ["status"]
    filter: [{ column: "shipped", operator: "eq", value: true }]
    having: [{ alias: "revenue", operator: "gt", value: 1000 }]
    orderBy: [{ column: "revenue", direction: "desc" }]
    limit: 10
    offset: 0
  ) {
    data
    totalGroups
    metadata { rowsScanned executionTimeMs }
  }
}
```

Note that `aggregate` takes *structured* `filter` and `orderBy` inputs while `records` takes
strings. The two are not interchangeable. Functions are `COUNT`, `SUM`, `AVG`, `MIN`, `MAX`,
`COUNT_DISTINCT` and `ARRAY_AGG`; `column` is omitted for a plain count.

`ARRAY_AGG` returns each group's values of `column` as one array, in ascending order, and takes an
optional `limit` that keeps the first values only. Beside a `COUNT` in the same query it answers which
rows a count is made of, read in the same statement — so the two cannot disagree, and a count larger
than the array's length says the array was cut at `limit`. `orderBy` gives another order instead, as
comma-separated `column [asc|desc]` terms — the order rows were written in, say, so a limit keeps the
earliest, and a second column to break its ties (`received_at, line_no`): rows tied on every named
column come in the server's order, and a limit that cuts among them keeps whichever it reaches first.
A term that is not `column [asc|desc]` is refused (`400`). `distinct: true` collects each value once
and takes no `orderBy`. `limit` or `orderBy` on any
other function, or `ARRAY_AGG` without a `column`, is refused (`400`). The REST route
(`POST /api/data/{table}/aggregate`) takes the same shape, the function written `arrayAgg`:

```json
{ "function": "arrayAgg", "column": "order_no", "alias": "orders", "limit": 50, "orderBy": "received_at" }
```

A `having` condition's value is read as what the aggregate is (a release before 0.41.0 answers `500` to a number written
as text, and counts in the total the groups the conditions drop). A condition names an aggregation's `alias`, and its
value is read as what that aggregate is: a number for `count`, `countDistinct`, `sum` and `avg` (written as text or
not), a value of the column's type for `min` and `max`. A value that is not one, or a condition on an `arrayAgg`, is
refused (`400`). With `limit` or `offset`, the total of groups counts the groups the conditions keep.

### Writing rows

Every mutation answers with the same envelope — `success`, `data`, `error`, `errorCode` — so a
failure is read from the payload rather than from a transport status.

```graphql
mutation {
  ping
  createRecord(table: "customers", data: { name: "Acme", grade: "VIP" }) {
    success
    data { id data createdAt updatedAt }
    error
    errorCode
  }
}
```

```graphql
mutation {
  updateRecord(
    table: "customers"
    id: "00000000-0000-0000-0000-000000000000"
    data: { grade: "GOLD" }
  ) {
    success
    data { id data }
    error
    errorCode
  }
}
```

```graphql
mutation {
  upsertRecord(
    table: "customers"
    data: { email: "a@example.com", grade: "VIP" }
    keyColumns: ["email"]
  ) {
    success
    data { id data }
    error
    errorCode
  }
}
```

```graphql
mutation {
  createRecords(
    table: "customers"
    records: [{ name: "Acme" }, { name: "Globex" }]
  ) {
    success
    data { id data }
    error
    errorCode
  }
}
```

```graphql
mutation {
  deleteRecord(table: "customers", id: "00000000-0000-0000-0000-000000000000") {
    success
    data
    error
    errorCode
  }
}
```

---

## OData

**Endpoint**: `/odata`

Standard OData v4 protocol for enterprise tool integration (Excel, Power BI).

```http
# Metadata
GET /odata/$metadata

# Queries
GET /odata/Customers?$filter=grade eq 'VIP'&$orderby=name desc&$top=10
GET /odata/Customers?$select=name,email&$skip=20
GET /odata/Customers?$count=true

# CRUD — the key is the row's _id, and the metadata document types it as Edm.Guid,
# so it is written bare rather than quoted
GET    /odata/Customers(00000000-0000-0000-0000-000000000000)
POST   /odata/Customers
PATCH  /odata/Customers(00000000-0000-0000-0000-000000000000)
DELETE /odata/Customers(00000000-0000-0000-0000-000000000000)

# Batch
POST /odata/$batch
```

**Supported query options**: `$filter`, `$orderby`, `$top`, `$skip`, `$select`, `$count`

`$filter` reads comparisons — `eq` `ne` `gt` `ge` `lt` `le` between a column and a value — `<column> in (v1, v2, …)` and
`contains(<column>,'text')`, `startswith(…)`, `endswith(…)`, combined with `and`, `or`, `not` and parentheses (`not` binds
tightest, then `and`, then `or`; keywords are read without regard to case, column names are not). A value is a text in
single quotes (`'O''Brien'` holds a quote), a number, `true`, `false`, `null` (`eq null` / `ne null` ask for an empty / a
non-empty column), an id, or a date or instant written bare; it is read as the type of the column it is compared with.
`not` governs comparisons, `in` lists and groups of them — `not contains(…)` is refused. A filter outside this — a function
such as `tolower`, a comparison between two columns, an arithmetic expression — is refused with `400` and a message listing
what is read, never answered as less than it says.

Any other system option — `$search`, `$expand`, `$apply`, `$skiptoken`, one that is not in OData at all — is refused with
`400 INVALID_ARGUMENT` naming it, rather than answered without it: left out, a narrowing option would hand back every
row with a `200`. One entity read (`Customers(<id>)`) takes `$select` and `$format`, and refuses the options of a
collection. `$format` is `json` — nothing else is written. A system option is read with or without its `$` and in any case, as OData 4.01 (§5.1) has it — `top=0` is `$top=0`, `Filter=…` is
`$filter=…`, and `search=…` is the unserved `$search`, refused — and one given twice (`top=1&$top=2`) is refused, not won by one of
the two. Names that are not system options are the request's own and are left alone: a custom option (`debug=1`) and a
parameter alias (`@name=…`). `$top` and `$skip` are non-negative whole
numbers and `$count` is `true` or `false`; `$top=0` is no rows (and `$count=true` still counts). A batch request is
held to the same rules as the request on its own.

A write (`POST`, `PATCH`, `DELETE`) takes no system option but `$format`, and no `expectedVersion` — that is the REST doors' name for a
precondition, and an OData write states the row version it expects in `If-Match` (an entity tag); sent here it is refused with `400`
rather than read as a custom option and ignored, which wrote without the precondition: `DELETE Customers(<id>)?$filter=…` is
refused with `400 INVALID_ARGUMENT` instead of deleting the entity the key names whatever the filter says. The
conditional headers `If-None-Match` and `If-Unmodified-Since` are refused on a write too — no door evaluates them, so the
header would be ignored and the write would go through as if the precondition had held. `If-Match` is evaluated on
`PATCH` and `DELETE` of one entity (see [Optimistic concurrency](#optimistic-concurrency--etag-and-if-match)): a single
entity read, and the answer of a `PATCH`, carry the entity's `ETag` header and `@odata.etag` annotation. A write inside a
`$batch` is held to the same rules by its own URL, and a `$batch` whose write request lists a conditional header
(`If-Match` included — a batch item evaluates no precondition) in its `headers` is refused whole — like one that
carries an `if` condition — rather than run without it.

Errors are OData error objects (`{"error": {"code", "message"}}`) carrying the codes of the
[error table](#errors). A collection travels in `value`; one entity — read by key, or answered by a create or an update — is
the entity object itself, its properties beside `@odata.context` (`…/$metadata#Customers/$entity`),
as OData JSON writes it.

`$count` is a query option, not a path segment: `?$count=true` puts `@odata.count` — the rows
`$filter` selects, before `$skip` and `$top` — on the collection response, and
`/odata/Customers/$count` is not a route. A read without `$top` answers at most 100 rows, and one page
never carries more than 9,999 whatever `$top` asks for; when there are more rows to come it carries
`@odata.nextLink`, the same request with `$skip` moved on (and `$top` reduced by what the page carried), and
following it reads every row once.

**`$batch` takes a JSON batch** (OData JSON Format 4.01 §19). Each request names its `method` and its
`url` relative to the service root, and is answered exactly as the same request on its own — the
same route does the work, so a collection read takes its query options, a create carries its
`location` header, and an error is an OData error object in the response's `body`:

```json
{ "requests": [
    { "id": "1", "method": "GET", "url": "Customers?$filter=grade eq 'VIP'&$top=10" },
    { "id": "2", "method": "POST", "url": "Customers", "body": { "name": "Ann" } },
    { "id": "3", "method": "DELETE", "url": "Customers(00000000-0000-0000-0000-000000000000)", "dependsOn": ["1"] } ] }
```

Requests run in order, each on its own: a request whose `dependsOn` names one that failed is not run
(`424`). Requests that share an `atomicityGroup` are applied **all or none**. They must follow one
another in `requests`, and the group's id must differ from every request id — otherwise the whole
batch is refused (`400`), as it is when two requests share an id. A group runs in one transaction, so
a request in it sees what the group's earlier requests wrote; when one of them fails, nothing of the
group is kept: the failing request keeps its own answer and every other request of the group is
answered `424`. A later request depends on a group by naming the group in `dependsOn` — a request
inside another group may be named only beside its group (`400` otherwise) — and is not run (`424`) if
the group failed. A request's `url` may start with `$<id>`, the entity an earlier request created or
read by key — `$h`, `$h?$select=no`; the request `<id>` must be among its `dependsOn`:

```json
{ "requests": [
    { "id": "h", "atomicityGroup": "order", "method": "POST", "url": "Orders", "body": { "no": "A-1" } },
    { "id": "l", "atomicityGroup": "order", "method": "POST", "url": "OrderLines", "body": { "order_no": "A-1", "qty": 2 } },
    { "id": "c", "atomicityGroup": "order", "method": "PATCH", "url": "$h", "dependsOn": ["h"], "body": { "lines": 1 } },
    { "id": "n", "method": "POST", "url": "Notes", "body": { "text": "order placed" }, "dependsOn": ["order"] } ] }
```

A request member the service does not understand makes the whole batch `400`, before any request runs — an
`if` condition in particular: conditional requests in a batch are not supported, so `Capabilities.BatchSupport`'s
`RequestDependencyConditionsSupported` would be `false`, and a request meant to run only under a condition is not run
without it. Instance annotations (names holding `@`) on a request are accepted and ignored.

Relations are not navigable
from this surface — the metadata document declares no navigation properties, so there is nothing
for `$expand` to reach. Read a related table as its own entity set instead.

**Connecting from a BI tool.** These requests are scoped like every other one — by the
`X-Project-Id` header, or by the secret the caller authenticates with. Both travel as headers, and
a tool that offers only a URL and a choice of built-in credential has nowhere to put either. In
Power Query that means the point-and-click OData dialog cannot reach this surface; its query
language can, because `OData.Feed` takes a record of headers as its second argument:

```text
OData.Feed("https://<host>/odata", [#"X-Project-Id" = "<project id>"])
```

The entity set names in the metadata document are the PascalCase forms of the table names —
`order_items` is served as `OrderItems` — while the columns keep the names they were declared
with. Rows carry `_id`, `_created_at` and `_updated_at` alongside them.

---

## WebSocket (Real-time)

**Endpoint**: `/hubs/morph` (SignalR)

The connection is scoped the same way every other request is, by `X-Project-Id` — and it is scoped
at *connect* time, not per subscription. A connection that names no project is refused rather than
served a stream that would stay empty forever, and — the same distinction REST/GraphQL make — a
header that was sent but is not a GUID is refused for that reason, not reported as if none were sent.
A connection naming a project that does not exist, or was deleted, is refused too.

That header has to ride the HTTP request that establishes the connection, which a browser cannot
do on the WebSocket transport. Ask for a transport that carries headers:

```javascript
const connection = new signalR.HubConnectionBuilder()
  .withUrl("/hubs/morph", {
    headers: { "X-Project-Id": "<project id>" },
    transport: signalR.HttpTransportType.LongPolling
  })
  .build();

await connection.start();
await connection.invoke("Subscribe", "customers");

connection.on("RecordCreated", (message) => { /* message.table, message.data, … */ });
connection.on("RecordUpdated", (message) => { /* … */ });
connection.on("RecordDeleted", (message) => { /* … */ });
```

#### Hub methods

| Method | Arguments |
|---|---|
| `Subscribe` | table name |
| `Unsubscribe` | table name |
| `SubscribeMany` | table names |
| `UnsubscribeMany` | table names |
| `GetSubscriptions` | none — answers the table names this connection is subscribed to |

**A subscription is per table and nothing narrower.** `Subscribe` takes the table name and nothing
else, and a change to a table goes to every subscriber it has. Filter on the receiving side.

#### Client events

| Event | Payload |
|---|---|
| `RecordCreated` | `table` `recordId` `operation` `data` `timestamp` |
| `RecordUpdated` | `table` `recordId` `operation` `data` `timestamp` |
| `RecordDeleted` | `table` `recordId` `timestamp` |
| `Subscribed` | `tableName` |
| `Unsubscribed` | `tableName` |

There is no error event. A hub method that fails answers the caller's invocation with the failure
— the same request/response shape as a REST error — and a connection that cannot be scoped to a
project is refused at connect. Nothing arrives out of band.

`operation` is `INSERT`, `UPDATE` or `DELETE`, upper case. A deletion carries the id of the row that is gone and no
`data`. There is no before-image on any event. `data` is the row as `GET /api/data/{table}/{id}` would
serve it — the same logical column names, the same system columns, decrypted the same way — read
back by key once the change has been notified, **as the subscriber**: the caller the connection was
made as (its `X-Project-Id`, and the secret it presented where secrets are enforced). A
`RecordCreated` or `RecordUpdated` goes only to subscribers that may read the row under the table's
[row-level security policies](#row-level-security-policies), with the row; a subscriber that may not
read it hears nothing of the change. Subscribers that are the same caller share one read. A
`RecordDeleted` has no row left to check, so every subscriber of the table gets it — the id alone.
`data` is the row as it stands at that read, not the image the notifying statement wrote: a row
changed twice in quick succession can arrive carrying the later state on both events, and a row
deleted before the service read it is not sent at all (its `RecordDeleted` follows).

#### Delivery

Events for one table arrive in the order the changes committed, and each committed change is
broadcast at most once. Delivery is not guaranteed: a change committed while the service's own
database listener or your connection is reconnecting is not delivered later, and no event says
that a gap occurred. To catch up after a reconnect, re-read the table — `_updated_at` finds the
rows inserted or updated since a point in time; a deletion leaves no trace to catch up from.

Tables do not wait for each other: a change to one table is not held behind another table's changes,
however many subscribers that table has. There is no order between events of different tables.

A subscription can also deliver a change that committed *before* it was made. Notifications are
queued and delivered in turn for each table, and the subscribers of a table are resolved when a change is
delivered rather than when it committed — so a subscription made while the service is working
through a backlog receives what is still in that backlog. Read the table first and subscribe
second, and treat the first events after subscribing as possibly overlapping what the read
returned; both carry the row as it stood when the change was read back, so applying one twice
leaves the same state.

---

## Webhook

Register webhooks for external system integration:

```http
POST /api/webhooks
Content-Type: application/json

{
  "name": "Order notification",
  "table": "orders",
  "events": ["insert", "update"],
  "url": "https://external.system/callback",
  "headers": { "Authorization": "Bearer xxx" },
  "filter": { "status": "completed" }
}
```

**Only the master secret manages webhooks** while the service enforces credentials: registering, changing and deleting them,
regenerating a secret, and reading webhooks, deliveries and the dead-letter queue. A webhook sends row data to an address its
registrant chooses, and its headers and delivery history can hold the receiver's credential and responses.

**The destination is an absolute `http` or `https` URL with no credentials in it** (`400 INVALID_WEBHOOK_URL` otherwise).
By default any host is allowed. To name the hosts a deployment delivers to, set `Webhooks__AllowedHosts__<n>` — a host name
(`hooks.example.com`) or every host under a domain (`*.example.com`, not `example.com` itself); any other host is refused when
the webhook is registered or changed and again when a delivery is sent. A delivery does not follow redirects: a redirect
response is an unsuccessful delivery. The list is by name, so it does not stop a name from resolving to an address you did not
mean; where the service sits beside systems it must not reach, restrict its outbound traffic as well.

**The signing secret is generated by the server, not supplied by the caller** — it is not a request
field. The create response carries it once:

```json
{ "id": "…", "secret": "1f6b3fb9e8a0814c…", "isActive": true, "…": "…" }
```

Read it back later and it is gone — only the id and role are recorded, the same as
[Connection secrets](#connection-secrets).

`filter` narrows delivery to rows matching every key — flat, AND-combined scalar-literal equality
(`{"status": "completed", "priority": "high"}` fires only when both hold). There is no operator
syntax and no nesting; registering a `filter` whose value is an object or array is rejected with
`400 INVALID_WEBHOOK_FILTER`. A `filter` never matches a `delete` event — a delete carries no row
data to compare against, so a webhook that needs to see deletions must subscribe without a filter
on that event. A key names a column by its logical name, exactly: a key that is no column of the table is
refused with `400 INVALID_WEBHOOK_FILTER`, naming it, when the webhook is registered or its filter changed; renaming a column rewrites the key
in every filter of the table that names it, a paused webhook's too, and a rename to a name such a filter
already has as another key is refused with `400 COLUMN_USED_BY_WEBHOOK`. Deleting a column a filter
names is refused the same way, naming the webhook — change its filter or delete it first.

`events` accepts `insert`, `update`, and `delete`; a webhook subscribes to one or more of them.

**A committed change is delivered; a rolled-back one never is.** The write that makes a change a
webhook subscribes to records it, in the same transaction, in `morphdb._morph_change_outbox`, and
the service turns each recorded change into deliveries and removes it. So a change committed while
no instance of the service was running, or while its change notifications were not being heard, is
delivered once the service runs again. A change is queued as soon as an instance hears of it, and
otherwise within a few seconds. Each webhook gets one delivery per change — the transaction, table,
row and operation name it, so several writes to one row in one transaction are one delivery — however
many instances run. Deliveries carry no ordering guarantee between changes. A table no active webhook
subscribes to records nothing.

A delivery's `data` is read back by key without a caller — a webhook is nobody's connection. For a table under
a [row-level security policy](#row-level-security-policies) that compares with the caller it is
empty, and a webhook with a `filter` on such a table is therefore not delivered.

Webhook payload. A delivery's fields are camelCase, the same as every other surface in this
document — the payload is signed and posted to a third-party endpoint rather than returned to a
client of this API, but it is still this API naming its own fields:

```json
{
  "event": "insert",
  "table": "orders",
  "recordId": "0f3c1e2a-…",
  "data": { "id": "123", "status": "completed" },
  "timestamp": "2025-01-01T00:00:00Z"
}
```

### Verifying a delivery

A delivery is a `POST` with the JSON payload above as its body and four headers of ours:

| Header | Value |
|---|---|
| `X-MorphDB-Signature` | `v1=` and the lower-case hex of an HMAC-SHA256 (below) |
| `X-MorphDB-Timestamp` | Unix time in seconds at which this attempt was signed |
| `X-MorphDB-Delivery-Id` | the delivery's id, the same on every attempt at it |
| `X-MorphDB-Event` | `insert`, `update` or `delete` |

The signature is the HMAC-SHA256 of the text `"{timestamp}.{body}"` — the timestamp header's value, a dot, and the
request body exactly as received — with the webhook's secret as the key, taken as the UTF-8 bytes of the secret string the
service returned when it was created or regenerated (not hex-decoded). Check it over the raw body: a body parsed and
serialized again is a different text and does not verify. Compare in constant time, and refuse a timestamp more than a few
minutes (five is a sound default) from your clock, so a captured delivery cannot be sent again later. Each attempt is signed
with its own timestamp; an attempt at the same delivery is recognised by `X-MorphDB-Delivery-Id`. A response with a `2xx`
status is a success.

```python
import hashlib, hmac, time

def verify(secret: str, signature: str, timestamp: str, body: bytes, tolerance: int = 300) -> bool:
    if abs(time.time() - int(timestamp)) > tolerance:
        return False
    signed = timestamp.encode() + b"." + body
    expected = "v1=" + hmac.new(secret.encode(), signed, hashlib.sha256).hexdigest()
    return hmac.compare_digest(signature, expected)
```

With secret `whsec_example`, timestamp `1700000000` and body `{"event":"insert","table":"orders"}`, the signature is
`v1=4eafcb866b2e705fbae6c9ca0945996ff0d1483f9dc47d82c2747afc884bc6fc`.

---

## Write Options

Every write door — data CRUD, batch, seed, upsert, bulk import rows, GraphQL mutations — goes
through the same write pipeline: constraint validation (required / unique / FK / CHECK) is
validated and system columns (`_id`, timestamps, `_version`, audit fields) are applied uniformly.

The request body of a data write is the record itself — there is no `{ "data": ..., "options": ... }`
envelope:

```http
POST /api/data/{table}
Content-Type: application/json

{ "name": "John", "email": "john@example.com" }
```

Behaviour is selected per request with query parameters:

| Parameter | Effect |
|-----------|--------|
| `?mode=draft` | Skips validation and stores the row with `_row_state = 'draft'` (requires row state enabled on the table) |
| `?ignoreUnknown=true` | Fields naming no declared column are dropped instead of failing the write. Without it, an unknown field is a `400 UNKNOWN_COLUMN` naming the field — a typo must not become silent data loss |

A route takes the query parameters it declares and no others. A parameter it does not know —
`?expectedVersion=3`, a misspelled `?fliter=`, a stale option — is a `400 INVALID_ARGUMENT` naming it and
listing the supported ones, on the data, batch, bulk and transaction routes alike; the write is not made. The
conditional headers `If-None-Match` and `If-Unmodified-Since` are refused the same way on a request that changes
something: no door evaluates them, so the header would be ignored and the write would go through as if the
precondition had held. `If-Match` is evaluated by the single-row update and delete, described next.

### Optimistic concurrency — `ETag` and `If-Match`

A row of a table that keeps a version (`_version`, on by default) has an **entity tag**: its version as a strong tag,
`"3"`. It changes with every write to the row. A single-row read (`GET /api/data/{table}/{id}`,
`GET /odata/{set}({id})`) and the answer of a single-row update carry it in the `ETag` header — and, on OData, in
`@odata.etag`. To write only if nobody else has, send it back:

```http
PATCH /api/data/orders/6f1c0e0a-3b6a-4a41-8a3e-0c1d2e3f4a5b
If-Match: "3"
```

| `If-Match` | Answer |
|---|---|
| the row's current tag (`"3"`) | the write is made; the answer carries the new tag (`"4"`) |
| a tag the row has moved past | `412 PRECONDITION_FAILED` — nothing is written |
| `*` | the row exists, so the write is made (it opts out of the check) |
| a weak tag (`W/"3"`) or a tag that is not a version of this row — including another spelling of one (`"03"`) | `412` — `If-Match` is compared strongly (RFC 9110 §13.1.1), and the tag is the version in plain decimal, so these never match |
| several tags, or not an entity tag at all | `400 INVALID_ARGUMENT` — a row has one version at a time |
| a version tag on a table that keeps no version | `400 INVALID_ARGUMENT` — there is no tag to compare, so the header is refused, not ignored |
| absent | the write is unconditional, as before |

The row is compared and written in **one statement** (`… AND "_version" = @expected`), so two writers holding the same tag
cannot both win. A row that is not there is `404` whatever the header says (RFC 9110 §13.2.1). The tag names the row's
state, not one rendering of it: a read with `$select` shows fewer columns under the same tag. Only the single-row `PATCH`
and `DELETE` evaluate `If-Match`; every other write route — and a request inside an OData `$batch` — refuses it with `400`.
The .NET client takes the version as `expectedVersion` on `UpdateAsync` / `DeleteAsync` and throws
`MorphDBPreconditionFailedException` on a `412`; `DataRecord.Version` is the number to pass.


The validation and auto-apply behaviours below are pipeline policy (what the server enforces),
not request-body switches.

### Validation Options

| Option | Default | Description |
|--------|---------|-------------|
| `validateRequired` | `true` | Validate required fields (NOT NULL) |
| `validateForeignKeys` | `true` | Validate foreign key references exist |
| `validateUnique` | `true` | Validate unique constraints |
| `validateCheck` | `true` | Validate CHECK constraints (supports AND/OR expressions) |

A CHECK is judged on the row a change leaves behind, not on the request alone: `hi >= lo` with only `hi` in the request
compares it with the `lo` the row stores, and a change to `lo` is held by the CHECK on `hi`. A CHECK none of whose columns
the request names is not asked again. It holds for changes made at the same moment too (*Since 0.48.0*): of two requests that each change
one side of it and would break it together, one is refused. An update by filter that would break the CHECK on any row it
matches is refused whole and changes no row.

A CHECK compares values as the column's type reads them (a release before 0.41.0 compares numbers through floating
point, treats those within `0.0001` as equal and does not hold a boolean column's CHECK). A number keeps every digit it
was written with, and `=` is equality, not closeness; a date or a time is compared as one, whether the request wrote it
or the row stores it; text is compared as text (ordinally), so `code = '007'` does not hold for `7`. A literal is read
in the invariant culture. A pattern (`MATCHES`) reads the text a value was written as, and two sides the column's type
cannot compare are compared as that text; where one of them did not come as text (a boolean column compared with a
number, a pattern on a number) the comparison passes. Such a CHECK is refused when it is declared
(see [Expression fields](#expression-fields)); one stored by an earlier version is kept and still passes those values.

### Auto-Apply Options

| Option | Default | Description |
|--------|---------|-------------|
| `applyDefaults` | `true` | Apply default values for missing fields |
| `applyTimestamps` | `true` | Auto-manage `_created_at` and `_updated_at` |
| `applyVersion` | `true` | Auto-manage `_version` for optimistic locking |
| `applyAuditFields` | `true` | Auto-manage `_created_by` and `_updated_by` |
| `applyOwnership` | `true` | Auto-manage `_owner_id` for ownership tables |
| `applySortOrder` | `true` | Auto-manage `_sort_order` for hierarchy tables |

### Advanced Options

| Option | Default | Description |
|--------|---------|-------------|
| `deferValidation` | `false` | Defer validation until after bulk insert |
| `expectedVersion` | `null` | Expected version for optimistic locking — a request names it with `If-Match: "<version>"` on the single-row update or delete (see [Optimistic concurrency](#optimistic-concurrency--etag-and-if-match)); `?expectedVersion=` is refused, see above |

### Preset Configurations

**Default** (all enabled):
```json
{ "validateRequired": true, "validateForeignKeys": true, "validateUnique": true, "validateCheck": true, "applyDefaults": true, "applyTimestamps": true, "applyVersion": true }
```

**Bulk Import** (deferred validation):
```json
{ "validateRequired": true, "validateForeignKeys": false, "validateUnique": false, "validateCheck": false, "applyDefaults": true, "applyTimestamps": true, "applyVersion": false, "deferValidation": true }
```

**No Validation** (use with caution):
```json
{ "validateRequired": false, "validateForeignKeys": false, "validateUnique": false, "validateCheck": false, "applyDefaults": false, "applyTimestamps": false, "applyVersion": false }
```

---

## Bulk Operations

Bulk import and export are **asynchronous jobs**. The request returns `202 Accepted` with a job
id; progress and results are read from the job endpoints. The format is part of the path, not a
query parameter, because each format takes its own options.

```http
# Import — one endpoint per format
POST /api/bulk/{table}/import/csv
POST /api/bulk/{table}/import/json
POST /api/bulk/{table}/import/ndjson
Content-Type: text/csv

name,email,grade
John Doe,john@example.com,VIP

# Export — options travel in the body
POST /api/bulk/{table}/export/csv      # { "columns": ["name", "email"], "delimiter": ",", "includeHeader": true }
POST /api/bulk/{table}/export/json     # { "columns": [...], "pretty": false }
POST /api/bulk/{table}/export/xlsx     # { "columns": [...] }

# Following a job
GET  /api/bulk/import/{jobId}             # An import job: status, counts, errorDetails
GET  /api/bulk/export/{jobId}             # An export job: status, counts, fileSize
GET  /api/bulk/jobs/{jobId}/progress      # Progress while it runs
POST /api/bulk/jobs/{jobId}/cancel        # Stop it
GET  /api/bulk/import                     # List your import jobs
GET  /api/bulk/export                     # List your export jobs
GET  /api/bulk/export/{jobId}/download    # Fetch a finished export
```

`columns` selects which of the table's columns the file carries, in that order; omitted, the file
carries every column the schema surface lists. A name that is not one of those — a typo, a physical
name, a system-internal column — is refused with `400 COLUMN_NOT_FOUND` when the job is requested,
before anything runs. An export is the whole table in storage order — there is no `filter` or
`orderBy` on an export request (a body naming either is refused as an unknown member, like any
other). Filter first through the query API if you need a subset.

A finished export's file is kept until the job's `expiresAt` (24 hours after it was requested, by
default). After that the job processor removes the file, and a download answers
`410 EXPORT_EXPIRED` — the job's status can still be read. Request the export again for a fresh file.

An import job that finishes with `errorCount > 0` carries `errorDetails` — up to the first 100
per-row failures, each `{ "rowNumber": <1-based>, "error": "<message>" }` — so a row-level failure
is diagnosable without re-sending the file. `errorDetailsTruncated` is `true` once `errorCount`
exceeds 100. `errorMessage` (singular) is unrelated: it is set only when the whole job died from an
unhandled exception, not on a per-row basis.

A job runs in the background, as the caller that requested it. On a table with a
[row-level security policy](#row-level-security-policies), an export therefore carries the rows its
requester may read — the rows `totalRows` counted when it was requested — and an import writes the
rows its requester may write and lists each of the others in `errorDetails`. A job requested with
the master secret is exempt from policies. A table renamed while a job waits is still the job's table. The file an export stores is the table as its requester
sees it; a download serves that file as it was stored.

**A job belongs to its project and to the caller that requested it.** Each route above that takes a
`jobId` answers a request only if it names the job's project (`X-Project-Id`) and comes from the
caller that requested the job, or presents the master secret:

- When [secrets are enforced](#connection-secrets), the caller is the secret a request presents. A
  request with a different issued secret is a different caller, in the same project too.
- When they are not, every caller of a project is the same anonymous caller, and a job is reachable
  from anywhere inside its project — and from no other project.
- The master secret reaches every job of the project its request names. It does not reach across
  projects, and a job that was requested with the master secret is reachable with it alone.

To any other request the job does not exist: `404 JOB_NOT_FOUND`, the answer an id that was never
issued gets, whatever state the job is in. The two listings return the jobs the caller could fetch,
not every job of the project.

If a completed export has no stored file, the download reads the table at that moment — as the
caller that requested the job, also when it is the master secret that downloads it.

---

## Schema Evolution

### Update Column

Update a column's metadata and/or physical constraints:

```http
PATCH /api/schema/tables/{name}/columns/{col}
Content-Type: application/json

{
  "name": "new_column_name",
  "type": "biginteger",
  "nullable": true,
  "unique": false,
  "check": "new_column_name > 0",
  "default": "0",
  "version": 3
}
```

All fields except `version` are optional. Only provided fields are changed.

| Field | Description |
|-------|-------------|
| `name` | New logical column name |
| `type` | New data type (safe type widening only: integer→biginteger→decimal, *→text) |
| `nullable` | Whether the column allows null — on the column itself, so PostgreSQL holds it. Making a column required while some row has no value in it is refused with `400 COLUMN_HAS_EMPTY_VALUES` and changes nothing (*Since 0.45.1* — until then only the metadata changed: a column made required kept its empty rows, and one made optional still refused an empty value) |
| `unique` | Whether the column has a unique constraint (physical DDL) |
| `check` | Check expression (virtual constraint) — see [Expression fields](#expression-fields). It names columns, this one included, by the names they have after the change (`new_column_name` above). A blank `check` (`""` or spaces) clears the column's CHECK; a change without `check` keeps it, including one that changes `type` (a release before 0.42.0 deletes it then) |
| `default` | Default value — see [Expression fields](#expression-fields) |
| `version` | Expected schema version for optimistic concurrency |

### Expression fields

`default` and an index `where` are written into DDL, so what they may contain is bounded. `check`
never reaches DDL at all — it is a **virtual constraint**, enforced by the app-layer evaluator, and
a declaration is accepted only when that evaluator can enforce it (a stored-but-unenforceable CHECK
would constrain nothing, silently). A value outside these bounds is answered with `400` and an
error code, not applied.

| Field | Accepted | Rejected (`400`) |
|-------|----------|------------------|
| `default` | A literal (`0`, `pending`, `O'Brien` — quoted for you), or one of `gen_random_uuid()`, `now()`, `transaction_timestamp()`, `statement_timestamp()`, `clock_timestamp()` | Any other value containing parentheses → `INVALID_DEFAULT`. A default for an `integer`, `biginteger`, `decimal` or `boolean` column that is not a value of that type — for `decimal`, also a number with more digits than the column's values hold — → `INVALID_DEFAULT`: such a default is written into the column's definition unquoted. Notably `uuid_generate_v4()`: it needs the `uuid-ossp` extension, which managed PostgreSQL does not grant. Use `gen_random_uuid()`. |
| `check` | The CHECK grammar: `<field> <op> <value>` or `<field> <op> <field>` (op: `>` `>=` `<` `<=` `=` `==` `!=` `<>`; value: a `'quoted string'`, number, `true`/`false`; not `null`), `<field> MATCHES '<regex>'`, combined with `AND`/`OR` and parentheses — `age >= 0 AND age <= 150`, `status = 'a)b'`, `email MATCHES '^[^@]+@[^@]+$'` | Anything else — SQL functions, `IN`, `BETWEEN`, the `~` operator (use `MATCHES`) → `INVALID_ARGUMENT` listing the supported forms. A field the table does not have is refused the same way, naming the field: a misspelt name would be stored and never constrain anything. A field names its column in any case (`LOW` is `low`); a write holds such a CHECK too, where a release before 0.42.0 lets every value through. Also refused is a part that lets values through unchecked: a literal the column's type cannot read (`done = 1` on a boolean, `qty > 'abc'` on a number, an unquoted number or word on text — quote it), a comparison with `null`, two columns whose types are not compared as values (a date with an integer; numbers with numbers, dates with date-times, and text with text are), `MATCHES` on a column that is not text, and a pattern that is not a regular expression. The same gate applies when a table is created, a column is added and a column is changed — and a change of a column's type is refused when a CHECK that stays (its own, or another column's that names it) could no longer hold. Renaming a column rewrites every CHECK of the table that reads it — its own and other columns' — to the new name in the same step (the name as a field only: a quoted literal or a pattern that reads the same is left alone); a name a CHECK cannot read as a field (a space, `null`, a number, a keyword) is refused with `400 COLUMN_USED_BY_CHECK` while a CHECK reads the column. Deleting a column takes its own CHECK with it; deleting a column another column's CHECK reads (`low` under `high >= low`) is refused with `400 COLUMN_USED_BY_CHECK`, naming the CHECK and the column that carries it — change or clear that CHECK first |
| index `where` | A predicate over the table's own columns — `age >= 0`, `status = 'a)b'` — with the [functions an expression may use](#functions-in-an-expression). An index follows a column through a rename, and deleting a column deletes every index over it or whose `where` reads it; the table lists its indexes accordingly | A query, any other function, or anything that leaves the predicate → `INVALID_EXPRESSION` |

#### Functions in an expression

An index `where`, a [policy](#writing-a-policy)'s expression and a view's join conditions and column expressions are SQL that the service runs with
its own database role, so what they may hold is bounded: the columns of the tables they are declared on, literals,
operators, `CASE`, casts, and the functions below, which compute from their arguments and the clock. *Since 0.46.0* — until then
an expression could hold a query or call any function, and so read outside its project. Not accepted, with
`400 INVALID_EXPRESSION` naming what was refused:

- a query — `SELECT` or `TABLE` anywhere outside quotes. A column of that name is written `"table"`;
- a call of any other function, or of a listed one through a schema (`pg_catalog.upper(note)`), in quotes, or as `(note).upper`;
- text quoted other than `'…'`: `E'…'`, `B'…'`, `U&'…'`, `$$…$$`. A quote inside text is doubled (`'it''s'`), and a type before text is
  separated from it (`date '2030-01-01'`);
- a cast to a type that looks a name up in the database's catalog (`regclass`, `regproc`, `regrole` and the like);
- a statement separator, a comment, an unbalanced parenthesis, an unterminated quote.

A view that an earlier version stored with such an expression keeps its declaration and is not read: its data and its refresh are
answered with the same `400` until the view is changed or deleted. Such a policy admits no row, as
[any policy that no longer holds](#writing-a-policy).

| Kind | Functions |
|------|-----------|
| Conditional | `coalesce`, `nullif`, `greatest`, `least`, `num_nulls`, `num_nonnulls` |
| Text | `ascii`, `bit_length`, `btrim`, `casefold`, `char_length`, `character_length`, `chr`, `concat`, `concat_ws`, `format`, `initcap`, `left`, `length`, `lower`, `lpad`, `ltrim`, `md5`, `normalize`, `octet_length`, `overlay`, `position`, `regexp_count`, `regexp_instr`, `regexp_like`, `regexp_match`, `regexp_replace`, `regexp_substr`, `repeat`, `replace`, `reverse`, `right`, `rpad`, `rtrim`, `split_part`, `starts_with`, `string_to_array`, `strpos`, `substr`, `substring`, `to_hex`, `translate`, `trim`, `upper` |
| Numeric | `abs`, `acos`, `asin`, `atan`, `atan2`, `cbrt`, `ceil`, `ceiling`, `cos`, `degrees`, `div`, `exp`, `floor`, `gcd`, `lcm`, `ln`, `log`, `log10`, `min_scale`, `mod`, `pi`, `power`, `radians`, `round`, `scale`, `sign`, `sin`, `sqrt`, `tan`, `trim_scale`, `trunc`, `width_bucket` |
| Date and time | `age`, `clock_timestamp`, `current_time`, `current_timestamp`, `date`, `date_add`, `date_bin`, `date_part`, `date_subtract`, `date_trunc`, `extract`, `isfinite`, `justify_days`, `justify_hours`, `justify_interval`, `localtime`, `localtimestamp`, `make_date`, `make_interval`, `make_time`, `make_timestamp`, `make_timestamptz`, `now`, `statement_timestamp`, `timezone`, `to_char`, `to_date`, `to_number`, `to_timestamp`, `transaction_timestamp` |
| JSON and arrays | `json_array_length`, `json_extract_path`, `json_extract_path_text`, `json_typeof`, `jsonb_array_length`, `jsonb_build_array`, `jsonb_build_object`, `jsonb_extract_path`, `jsonb_extract_path_text`, `jsonb_path_exists`, `jsonb_path_match`, `jsonb_path_query_array`, `jsonb_path_query_first`, `jsonb_set`, `jsonb_strip_nulls`, `jsonb_typeof`, `array_append`, `array_cat`, `array_length`, `array_lower`, `array_ndims`, `array_position`, `array_positions`, `array_prepend`, `array_remove`, `array_replace`, `array_to_string`, `array_upper`, `cardinality`, `trim_array` |
| Text search and ranges | `plainto_tsquery`, `phraseto_tsquery`, `to_tsquery`, `to_tsvector`, `ts_rank`, `ts_rank_cd`, `websearch_to_tsquery`, `daterange`, `int4range`, `int8range`, `isempty`, `numrange`, `tsrange`, `tstzrange` |
| Aggregates and window functions | `array_agg`, `avg`, `bool_and`, `bool_or`, `count`, `every`, `json_agg`, `jsonb_agg`, `jsonb_object_agg`, `max`, `min`, `mode`, `percentile_cont`, `percentile_disc`, `stddev`, `stddev_pop`, `stddev_samp`, `string_agg`, `sum`, `var_pop`, `var_samp`, `variance`, `cume_dist`, `dense_rank`, `first_value`, `lag`, `last_value`, `lead`, `nth_value`, `ntile`, `percent_rank`, `rank`, `row_number` |

MorphDB requires no PostgreSQL extension. This is what lets it run on Azure Database for PostgreSQL,
Cloud SQL and RDS, where `CREATE EXTENSION` is gated behind a server-parameter allow-list.

---

## Lookup columns

A lookup column reads a value from another table's row — the row this row names through one of its
own columns. It is declared like any other column, with a `lookup` object:

```json
{
  "name": "customer_grade",
  "type": "text",
  "lookup": {
    "relationColumn": "customer_code",
    "targetTable": "customers",
    "targetColumn": "grade",
    "matchColumn": "code"
  }
}
```

| Field | Description |
|-------|-------------|
| `relationColumn` | This table's column whose value names the target row. |
| `targetTable` | The table the value is read from (it may be this table). It must exist, with the columns the lookup names, when the lookup is declared — unless `whenTargetMissing` is `null`. |
| `targetColumn` | The target's stored column whose value is read. |
| `matchColumn` | The target column the `relationColumn` value is matched against. Default: the target column of the relation declared on `relationColumn` (`POST /api/schema/relations`), else the target's `_id`. The two columns must be comparable — a `text` value against a `uuid` column is refused when declared. |
| `orderBy` | When several target rows match, the one read is the first in this order: comma-separated `column [asc|desc]` terms over the target's columns (`version desc` reads the highest version). Default: `_id asc`, the earliest row. |
| `whenTargetMissing` | What a read does while the target cannot answer the declaration — the table does not exist, or exists without `targetColumn`, `matchColumn` or a column `orderBy` names. `fail` (default): the lookup is refused when declared, and a read that needs it fails naming what is missing. `null`: the lookup is accepted and reads `null` — no target row matches — until the target answers, then reads it as usual; a target dropped and created again reads `null` in between, as does one whose columns change before it is rebuilt. For tables built in an order the writer does not control, or a target rebuilt by dropping and recreating it. What is wrong on this side — a `relationColumn` this table lacks, an `orderBy` that is not a column list — is refused either way. A misspelt target column reads `null` too, so a writer that opts in checks its declarations against its targets. |

A lookup reads exactly one target row per row — several matches never repeat the row — and reads
`null` when nothing matches.

A lookup and a [rollup](#rollup-columns) follow a rename of any column they name, in this table or the
target. A new name with a space or a comma is refused while one orders by the column, and so is deleting a column one
needs: `400 COLUMN_USED_BY_LOOKUP` or `400 COLUMN_USED_BY_ROLLUP`, naming the column that carries it — delete that column
first. With `whenTargetMissing` `null` or `empty` the target's columns can be deleted, and the column reads as that says.

Both also follow a rename of the target table: they stay with the table, not with its name. After `t` is renamed to `t_old`
and a new `t` is made, they read `t_old`. A target deleted and created again under its name is read as before. (In a
release before 0.43.0 they stay with the name, and a renamed target is a missing one.)

## Rollup columns

A rollup column summarises the rows of another table that point at this row — the count of a
customer's orders, their total. It is declared like any other column, with a `rollup` object:

```json
{
  "name": "open_total",
  "type": "decimal",
  "rollup": {
    "relation": "customer_orders",
    "targetTable": "orders",
    "foreignKeyColumn": "customer_id",
    "sourceColumn": "amount",
    "aggregation": "sum",
    "filter": { "field": "status", "operator": "eq", "value": "open" }
  }
}
```

| Field | Description |
|-------|-------------|
| `targetTable` | The table whose rows are summarised. It must exist when the rollup is declared. |
| `foreignKeyColumn` | The target's column holding this row's `_id`. |
| `sourceColumn` | The target's column the aggregation reads; `*` for `count`. |
| `aggregation` | `count` `countValues` `countEmpty` `sum` `average` `min` `max` `stringConcat` `arrayValues` `percentChecked` `percentUnchecked` `earliestDate` `latestDate` `dateRange` `allTrue` `anyTrue`. Any other name is refused. |
| `filter` | Optional: only target rows where `field` (a stored column of the target) compares to `value` — `eq` `neq` `gt` `gte` `lt` `lte` `contains` `startswith` `endswith` `isnull` `isnotnull`. The value is a string, number, boolean or null; it is stored as a literal, never as SQL text. |
| `orderBy` | For `stringConcat` and `arrayValues`: the order values are collected in, as comma-separated `column [asc|desc]` terms over the target's stored columns. |
| `delimiter` | For `stringConcat`: the separator (default `, `). |
| `whenTargetMissing` | What a read does while the target cannot answer the declaration — the table does not exist, or exists without `foreignKeyColumn`, `sourceColumn`, the filter's `field` or a column `orderBy` names. `fail` (default): the rollup is refused when declared, and a read that needs it fails naming what is missing. `empty`: the rollup is accepted and reads what a row no target row points at reads (below) until the target answers, then summarises it as usual; a target dropped and created again reads empty in between. The counterpart of a lookup's `whenTargetMissing: null`. A source column of a type the aggregation does not take, a foreign key column that is not a key type, a filter value with no literal form or an `orderBy` that is not a column list is a wrong declaration, not a missing target, and is refused either way. |

**With nothing to summarise** — no target row points at this row, or none passes the filter — `count`,
`countValues` and `countEmpty` read `0`, and every other aggregation reads `null`, as SQL's aggregates
read over no rows: a `sum` of nothing is `null`, not `0`.

**Checked when declared.** A lookup, rollup or formula column is checked by planning the read that
would compute it, when it is declared: a target table or column that does not exist, a filter or
order naming something the target does not have, an order that is not a column list, or a value
with no literal form is refused with `400 INVALID_EXPRESSION` and the reason. A table declared with
such a column is not created. Its targets therefore come first — declare the summarised table, then
the rollup (a table may name itself as a lookup's or rollup's target).

## Formula columns

A formula column is declared like any other column — in `POST /api/schema/tables` or
`POST /api/schema/tables/{name}/columns` — with a `formula` object beside its `type`:

```json
{
  "name": "line_total",
  "type": "decimal",
  "nullable": true,
  "formula": {
    "formula": "{price} * {quantity}",
    "returnType": "decimal"
  }
}
```

| Field | Description |
|-------|-------------|
| `formula` | The expression. Required. |
| `returnType` | The type the expression evaluates to, one of the [column types](#column-types). Defaults to `text`. |
| `onUndefined` | *Since 0.48.0.* What a row reads when an operation of the formula has no result for it. `fail` (the default) refuses the read; `null` leaves the value empty and the read goes on. See below. |
| `outputFormat` | Optional presentation hint stored with the column (a format string); the API does not apply it. |

A formula column is **virtual**: no column is created in storage, and the value is computed when a
row is read, by translating the expression to SQL over the table's physical columns. The same is
true of a `lookup` or `rollup` column — a declaration carrying any of the three configuration
objects creates a virtual column. A virtual column therefore cannot be written to, indexed, or
given a default, and cannot narrow a bulk update or delete (`400 VALIDATION_ERROR`).

**A virtual column reads like a stored one.** Every read carries it — a list, a single record
(`GET /api/data/{table}/{id}`, GraphQL `record`, OData by key), GraphQL `records`, OData queries —
and every read can filter, order, group and aggregate by it: `filter=`/`orderBy=` on a list,
`POST /api/data/{table}/query`, `POST /api/data/{table}/aggregate` (`groupBy`, an aggregation's
`column`, `filter`), OData `$filter`/`$orderby`.

**Expression syntax.** Reference the table's columns by logical name in braces (`{price}`);
combine with the arithmetic operators `+ - * /`, the comparison operators `= != <> < <= > >=`, the
keywords `AND` `OR` `NOT`, string and numeric literals, and the functions below. A formula computes
over the **stored and system columns of its own row** — like a PostgreSQL generated column, it
cannot name another lookup, rollup or formula column.

**Checked when declared.** The expression is parsed, translated and planned by PostgreSQL against
the table when the column is declared. A function outside this list, a column the table does not
have, a derived column, or an expression PostgreSQL cannot type (text minus a number, a text start
position for `SUBSTRING`) is refused with `400 INVALID_EXPRESSION`, naming the column and the
reason — and a table declared with such a formula is not created at all.

| Group | Functions |
|-------|-----------|
| String | `CONCAT` `UPPER` `LOWER` `TRIM` `LTRIM` `RTRIM` `LEFT` `RIGHT` `SUBSTRING` `REPLACE` `LENGTH` `CHAR_LENGTH` |
| Numeric | `ABS` `ROUND` `FLOOR` `CEIL` `CEILING` `MOD` `POWER` `SQRT` `LOG` `LOG10` `EXP` `SIGN` |
| Date | `NOW` `TODAY` `DATE` `YEAR` `MONTH` `DAY` `HOUR` `MINUTE` `SECOND` `DATEADD` `DATEDIFF` `DATE_TRUNC` `CURRENT_DATE` `CURRENT_TIME` `CURRENT_TIMESTAMP` |
| Conditional | `IF` `IFS` `SWITCH` `COALESCE` `NULLIF` |
| Boolean | `AND` `OR` `NOT` |
| Conversion | `CAST` `TO_TEXT` `TO_NUMBER` `TO_DATE` `TO_BOOLEAN` |

**Division** (*Since 0.48.0*; an earlier release drops the fraction). In a formula that returns `decimal`, `/` keeps the fraction of two integers: `{a} / {b}` with `7` and `2` is
`3.5`. In one that returns `integer` or `biginteger` it is whole-number division, `3`.

**An operation with no result.** A division or `MOD` by zero, `SQRT` of a negative number, `LOG` or `LOG10` of a number
that is not positive, `POWER` of zero to a negative power or of a negative number to a fractional one. With
`"onUndefined": "fail"` a read that carries the column and meets such a row answers `400 DATA_EXCEPTION`, naming the formula
columns that can have raised it; a read that leaves them out (`select=`) is answered. With `"onUndefined": "null"` that row's
value is empty and every other row reads as usual.

A formula is evaluated per row, so it does not aggregate; to total or count related rows, declare a
`rollup` column.

**A formula follows the columns it names.** A reference names a column by its logical name, exactly,
and every read of a table computes every formula column of it. Renaming a column rewrites every
formula of the table that names it, in the same step — the reference only: a string literal that reads
the same is left alone, and a bare name the formula could not read as a column (one with a space, a
keyword) is written in braces. Deleting a column a formula names is refused with
`400 COLUMN_USED_BY_FORMULA`, naming the formula column and its formula — change or delete that column
first. A formula column itself can be deleted.

---

## Attachment Type

The `attachment` data type stores file metadata as JSONB. MorphDB does not manage file storage directly — files should be stored in external services (S3, Azure Blob, etc.) and referenced by URL.

### Schema

```json
{
  "url": "https://s3.example.com/bucket/file.pdf",
  "filename": "report.pdf",
  "size": 1048576,
  "mimeType": "application/pdf",
  "uploadedAt": "2026-01-01T00:00:00Z"
}
```

### Usage

```http
POST /api/schema/tables/{name}/columns
{
  "name": "document",
  "type": "attachment",
  "nullable": true
}
```

```http
POST /api/data/{table}
{
  "document": {
    "url": "https://storage.example.com/file.pdf",
    "filename": "file.pdf",
    "size": 2048,
    "mimeType": "application/pdf"
  }
}
```

| Field | Type | Required | Description |
|-------|------|----------|-------------|
| `url` | string | Yes | URL to the file in external storage |
| `filename` | string | Yes | Original file name |
| `size` | number | No | File size in bytes |
| `mimeType` | string | No | MIME type |
| `uploadedAt` | string | No | ISO 8601 timestamp |

---

## Connection secrets

A relational database identifies whoever opens a connection with a user and a password. There is no
connection to open here — every access is an API call — so the same position is held by a **secret**.
A secret is not a person: it has no email, no invitation and no organization. It is issued, it
carries a **role**, and it is revoked.

### Turning it on

Authentication is **off unless you inject a master secret**, and this is stated rather than implied:
an installation that advertises a boundary it does not enforce is worse than one that says it
enforces none.

```yaml
environment:
  Security__MasterSecret: <a long random string>
```

The master secret arrives the way PostgreSQL is given `POSTGRES_PASSWORD` — from the deployment,
before anything can ask for it. **No API issues it**, and it is never written to the database. That
is what keeps the bootstrap acyclic: the authority to issue credentials never originates inside the
API.

With it injected, every endpoint requires a secret except `/health`, `/health/live`, `/health/ready`
and `/metrics` — machine surfaces that must answer before any credential is distributed.

```http
Authorization: Bearer mdb_<secret>
```

A request with no secret or an unrecognized one is answered `401 UNAUTHENTICATED`. A recognized
secret that may not do what was asked is answered `403 FORBIDDEN`.

**Managing projects takes the master secret.** Creating, renaming and deleting a project
(`POST /api/projects`, `PATCH` and `DELETE /api/projects/{id}`) is administration rather than data
access, like issuing secrets: an issued secret — whatever its role, confined or not — is answered
`403 FORBIDDEN`, even for its own project. Reading projects stays open to issued secrets.

**This includes `/graphql` and `/hubs/morph`** — a boundary that held on REST and not on the other
two would not be a boundary. It has a consequence worth knowing before you turn enforcement on:

> ⚠️ **Browser WebSocket clients cannot authenticate.** The browser WebSocket API cannot set an
> `Authorization` header, so a SignalR or GraphQL-subscription client running in a page is refused
> at `/hubs/morph/negotiate` once a master secret is injected. Server-side and desktop clients set
> the header normally. If you need browser real-time today, terminate authentication in a proxy in
> front and leave MorphDB's own enforcement off.

Once a caller is identified, the audit trail records **which secret acted** — its id and role, never
the secret itself.

### Issuing secrets

These routes require the **master secret**; an issued secret cannot reach them. Without a master
secret injected they answer `503 SECRETS_NOT_CONFIGURED`.

```yaml
POST   /api/security/secrets                   # Issue a secret — the plaintext is returned once
GET    /api/security/secrets                   # List issued secrets (never hashes or plaintexts)
DELETE /api/security/secrets/{secretId}        # Revoke
```

```json
{
  "name": "reporting-service",
  "role": "analyst",
  "projectId": null
}
```

- **`role`** — free-form. MorphDB does not enumerate the roles a database may have; meaning comes
  from the policies that reference it through `{{role}}` (see below). The names `master` and
  `service` are reserved and are refused with `400 VALIDATION_ERROR`.
- **`projectId`** — `null` for every project, or a project id to confine the secret to it. A
  confined secret addressing another project is answered `403 FORBIDDEN` — whether the request names
  the project in `X-Project-Id` or in its path (`/api/projects/{id}`, `/stats`, `/health`, the
  project's audit log, or a slug that is not its own project's). A confined secret that names no
  project — no `X-Project-Id` — addresses its own: the one project it can reach is the one it asks for.
  Listing projects returns only its own.

The response carries the plaintext **once**. It is stored only as a hash; if it is lost, issue
another and revoke the old one. Revocation keeps the row so audit records retain a name for it.

Only the master secret bypasses row-level security. An issued secret is subject to the same policies
an anonymous caller is — with `{{role}}` now resolving to something.

### People's access tokens

A secret identifies a *connection*. When a request acts for a person — an application querying on a
user's behalf — row-level security should see that person, not the application's shared secret. For
that the service accepts **access tokens from an issuer the deployment trusts** (its own identity
provider), and checks them; it issues none and keeps no users. This is the position PostgREST takes
with JWT authentication.

```yaml
environment:
  Security__MasterSecret: <a long random string>      # required: tokens need enforcement on
  Security__Tokens__Issuer: https://id.example.com/realms/acme
  Security__Tokens__Audience: morphdb
  # Security__Tokens__MetadataAddress: <discovery URL, when not {Issuer}/.well-known/openid-configuration>
  # Security__Tokens__RoleClaim: role                  # the claim {{role}} becomes
```

A token is presented the same way as a secret:

```http
Authorization: Bearer eyJhbGciOiJSUzI1NiIs...
```

A bearer value that parses as a JSON Web Token is a token; anything else is a secret. The token's
signature is checked against the issuer's published keys, and its `iss`, `aud` and lifetime against
the configuration. Since 0.44.0 a token is refused once it is a minute past its `exp` (the minute is for clocks
that differ); an earlier release accepts it for five. It then runs as the person it names:

| Policy placeholder | Comes from |
|---|---|
| `{{user_id}}` | `sub` |
| `{{role}}` | the role claim (`role` unless configured) — absent means no role |
| `{{claims.x}}` | the top-level claim `x`; a non-string value as its JSON text |

A token that fails any check is answered `401 UNAUTHENTICATED` — it is never read as anonymous. A
token whose role claim is `master` or `service` is answered `403 FORBIDDEN`: **a token never bypasses
row-level security**, and a table a token reads has to carry a policy — a table with none is
[closed to a token](#a-table-with-no-policy). Starting the service with
`Security__Tokens__Issuer` but no master secret fails at start-up, as does an issuer without an
audience.

### What the service trusts

- **With no master secret the service authenticates nothing.** It says so once in the log as it starts, and the MCP door
  refuses to start. Put such a service on a network only its callers reach.
- **With one injected, only `/health` and `/metrics` answer without a credential** — they read and write no project data.
  The OpenAPI document and the Swagger UI are served after authentication like every other route, so a browser cannot
  open them on a service that enforces a secret; fetch the document with a client that sends the header.
- **`X-Project-Id` chooses a project; it does not grant access to it.** The master secret, an unconfined secret and every
  person's token can name any project. Only a secret issued with a `projectId` is held to that project.
- **A token authenticates a person, not a project.** Row-level security is the only thing that decides what a token
  reads and writes, in every project it names. A table with no policy is
  [closed to a token](#a-table-with-no-policy): it reads no row of the table and writes none, until a policy says which
  rows it may. A release before 0.40.0 shows every row of such a table to every valid token — upgrade. A secret reads and writes a table with no
  policy as before.
- **A token changes rows, not the structure they live in.** Every route that creates, changes or deletes
  a table, column, index, relation, view or policy — and the refresh of a materialized view — answers a token with
  `403 FORBIDDEN`; send it with a secret. A token still reads all of them (the table list, a table's description, its
  policies, the views). A release before 0.39.0 answers a token on these routes as it answers a secret, so a person can
  rewrite the policy that decides what that person reads — upgrade.
- **Client addresses come from the TCP peer, unless you name your proxies.** `X-Forwarded-For` and `X-Forwarded-Proto`
  are ignored until `TrustedProxies__KnownProxies__<n>` (addresses) or `TrustedProxies__KnownNetworks__<n>` (CIDR ranges)
  lists the reverse proxy in front of the service; an empty list trusts nobody, not even loopback. Rate limiting counts a
  request that names no project by this address.
- **Webhooks are how data leaves the service.** Only the master secret manages them, and a deployment can name the hosts
  they deliver to — see [Webhook](#webhook).
- **Secrets and tokens travel as bearer values.** Terminate TLS in front of the service, or keep it on a network only
  its callers reach.

## MCP door (read-only)

A service can answer [Model Context Protocol](https://modelcontextprotocol.io) clients, so an agent can read a project's
tables without writing REST calls. It is off by default and it only reads.

```bash
MorphDB__Mcp__Enabled=true        # the door, at /mcp (MorphDB__Mcp__Path)
MorphDB__Mcp__MaxPageSize=100     # the most rows (for aggregate, groups) one tool call returns
```

It is the same service, not a second one: a request is authenticated by the credential the REST API asks for (a
connection secret or a person's access token, [above](#connection-secrets)), scoped by the `X-Project-Id` header, and a
person's token runs under row-level security as that person — a tool call sees the rows the same call over REST sees.
Turning the door on while the service enforces no credential (`Security:MasterSecret` unset) is refused at
start-up. Streamable HTTP, stateless.

| Tool | Reads |
|---|---|
| `describe_tables` | The project's tables and how many columns each declares |
| `describe_table` | One table's columns, their data types and whether each is required |
| `get_record` | One record by its `_id` — a record the caller's row-level rules hide is reported as not found |
| `aggregate` | `count`, `countDistinct`, `sum`, `avg`, `min`, `max` over a table's rows — `aggregates` (`function`, `column`, `alias`), `groupBy`, `filter` (`column:op:value`, applied before grouping), `maxGroups` (capped at `MaxPageSize`) — as `POST /api/data/{table}/aggregate`, counted over the rows the caller may see |
| `query_records` | One page of a table's rows — `select`, `filter` (`column:op:value`), `orderBy`, `search`, `page`, `pageSize` as on `GET /api/data/{table}` |
| `describe_views` | The project's views — each one's name, base table (or the view it is built over) and columns, and whether it is a materialized view (a stored copy) and when that copy was last refreshed |
| `read_view` | One page of a view's rows — `select`, `filter` (`column:op:value`), `orderBy`, `page`, `pageSize` as on `GET /api/views/{name}/data`, read through the row-level rules of the tables the view reads. The result says whether the view is materialized and when it was last refreshed, so a stored copy is not taken for the live rows |

There is no tool that writes. A page is capped at `MaxPageSize`; `hasNext` says whether more follow. `query_records`
and `read_view` read by the REST reads' rules, so a page of rows is at most 1000 even when `MaxPageSize` is set
higher — the result's `pageSize` says the size it used, and the next `page` starts where that one ended. `aggregate`
is bounded by `MaxPageSize` alone: the aggregate route of the REST API sets no maximum on the number of groups. A request the REST
API would refuse (an unknown table, a filter it does not accept, no project) is the tool's error, in the same words.

A tool answers only the arguments it declares. An argument it does not take — `filters` for `filter` — is the tool's error
(`isError`), naming the argument and listing the ones the tool takes, and no rows come back: left unread, it would narrow
nothing and the answer would be every row the caller may see.

## Rate limiting

Off unless configured. Turned on, it is a **quota per project**: every request that names a project
(`X-Project-Id`, or the project in the route) draws from that project's bucket, whichever caller sends
it, and real-time hub method calls draw from the same bucket. A request that names none is counted by
client address. Past the limit a request is answered `429 RATE_LIMIT_EXCEEDED` with `Retry-After`;
every counted response carries `X-RateLimit-Limit`, `X-RateLimit-Remaining` and `X-RateLimit-Reset`
(Unix seconds). Health and metrics probes are never counted.

| Setting | Default | |
|---|---|---|
| `RateLimiting__Enabled` | `false` | Turns the quota on |
| `RateLimiting__DefaultLimit` | `1000` | Requests per window, per project |
| `RateLimiting__DefaultWindow` | `00:01:00` | The window |
| `RateLimiting__ProjectLimits__<project id>` | — | Another limit for one project. A key that is not a project id stops the service at start |
| `RateLimiting__IncludeHeaders` | `true` | The `X-RateLimit-*` headers |

It is not a defence against a client flooding the service: callers of one project share a bucket, so
one of them can spend the others' quota. Limit callers where you can tell them apart — a reverse proxy
in front of MorphDB, as for any database API.

## Storage encryption

MorphDB does not encrypt column values. Encrypting data at rest is the job of PostgreSQL and the
storage beneath it — an encrypted volume, or a managed PostgreSQL service's storage encryption.
A service configured with `Encryption:MasterKey` (the setting of an earlier, removed column
encryption) refuses to start and says so.

---

## Row-Level Security Policies

A policy decides which of a table's rows a caller may read, create, change or delete. PostgreSQL
enforces it: each stored policy is a native row-level security policy on the table, so it holds for
every statement that touches the table, whichever route it came in through. Policies on one table
are combined with `AND`, so adding one can only ever restrict further.

```yaml
GET    /api/security/policies/{tableName}      # Policies applying to a table
POST   /api/security/policies                  # Create a policy
PATCH  /api/security/policies/{policyId}       # Update name, expression, description or is_active
DELETE /api/security/policies/{policyId}       # Delete a policy
```

```json
{
  "name": "owner_reads_only",
  "tableName": "orders",
  "policyType": "Select",
  "expression": "owner_id = {{user_id}}"
}
```

`policyType` names the command the policy restricts. A row the policy "admits" is one its
expression is true for:

| `policyType` | Restricts | A row the policy does not admit |
|---|---|---|
| `Select` | reading | is hidden from every read; and no write may leave one (see below) |
| `Insert` | creating a row | cannot be created: `403 FORBIDDEN` |
| `Update` | changing a row | is not there to be updated — `404`, or zero rows affected — though it can be read; and no update may turn a row into one: `403 FORBIDDEN` |
| `Delete` | deleting a row | is not there to be deleted: `404`, or zero rows affected |
| `All` | all four | everything above |

A policy restricts its own command and no other: with an `Insert` policy alone, every row can still
be read, changed and deleted. Give a table one policy per command it should restrict — they hold at
once. (The numbers `0`–`4` are still read for the five names, in that order; responses carry the
name. Anything else is refused with `400 VALIDATION_ERROR`.)

### A table with no policy

A table with no active policy is **closed to a person's token**. A release before 0.40.0 shows every row of such a
table to every valid token and lets it write any row.

| A request with a token, on a table with no active policy | Answer |
|---|---|
| Reading — a list, a query, an aggregate, OData, GraphQL, an MCP tool, a view over the table, a bulk export, the rows a lookup or rollup on another table reads through | no rows: an empty list, a count of `0`, `404` for one record (`null` in GraphQL) |
| Creating a row — also as the insert half of an upsert, a row of a batch, a transaction or a bulk import | `403 FORBIDDEN`, saying the table has no policy |
| Changing or deleting a row | the row is not there: `404`, or zero rows affected |
| Reading a materialized view that reads the table | `403 FORBIDDEN` — the view is a stored copy no policy filters, so it is refused whole |
| A [change notification](#websocket-real-time) for a row created or changed in the table | not delivered to a subscriber that connected with a token — it cannot read the row. A `RecordDeleted` carries the id alone and goes to every subscriber, as before |

PostgreSQL enforces this as it enforces a policy, so it holds for every statement that touches the table: a token's
statements run as a database role of their own (`morphdb_token`) that owns no table, every table has row-level security
on, and a table with no policy has nothing that admits that role. A secret's statements run as the table's owner or a
member of it, which PostgreSQL holds to row-level security only on a table that has a policy — so on a table with none
a secret reads exactly as before, from the same indexes. It
is about rows only: a token still lists and describes the table. It cannot give the table a policy itself — policies,
like the rest of the structure, are [changed with a secret](#what-the-service-trusts).

Nothing changes for a **secret** — the master secret, an issued secret, a secret confined to a project — nor for a
request to a service that enforces no secret, nor for a caller that uses MorphDB in-process without a token: each reads
and writes a table with no policy as before.

To let tokens into a table, give it a policy. The table is closed only while it has **no active policy at all**: the
first active policy, of any `policyType`, takes the place of the closure, and from then on the table's policies alone
decide — a command no policy names is unrestricted, as described above. So a `Select` policy is the one to start with
when the table's rows belong to people; with an `Insert` policy alone, every token reads every row. Deleting or
deactivating a table's last active policy closes it to tokens again.

```json
{ "name": "owner_reads_only", "tableName": "orders", "policyType": "Select", "expression": "owner_id = {{user_id}}" }
```

The policy that restores what a release before 0.40.0 did for one table — every row, to every valid token, for every command — is

```json
{ "name": "open_to_tokens", "tableName": "orders", "policyType": "All", "expression": "true" }
```

A table a [materialized view](#row-level-security-policies) reads cannot be given a `Select` or `All` policy — see
below. For such a table a policy for writes alone, `"policyType": "Insert", "expression": "true"`, does the same: it
is a policy, so the table is no longer closed, and it restricts nothing.

A table created by an earlier version is closed when the service next starts; no row is touched.

### Writing a policy

The expression is a SQL predicate over the table's own columns, written in the names the table was
declared with (`status`, or `"status"`), with the placeholders `{{user_id}}`, `{{email}}`,
`{{role}}`, `{{project_id}}`, `{{is_authenticated}}` and `{{claims.<name>}}` standing for the
caller. A placeholder is a value, never text spliced into the predicate — a caller's identity cannot
become part of it — and it takes its type from where it stands: `owner_id = {{user_id}}` works
whether `owner_id` is `uuid` or `text`. A value the caller does not have is `NULL`, so a comparison
with it admits no row. Write a placeholder unquoted; one inside a string literal is refused. A
policy may name stored columns and system columns; a lookup, rollup or formula column is refused.

**Checked when registered.** Creating a policy, changing its expression or switching it back on
asks PostgreSQL to accept the predicate against the table. A column the table does not have, a
function that does not exist, or a comparison PostgreSQL cannot type is refused with
`400 INVALID_EXPRESSION` and the database's reason — nothing is stored or changed, and the table
keeps reading as it did. The stored policy and PostgreSQL's are written together: there is no
moment at which one exists without the other.
Deactivating a policy or deleting it removes it from PostgreSQL too — and when it was the table's last active
policy, the table is [one with no policy](#a-table-with-no-policy) again, which closes it to a token.

**What a policy costs a read.** PostgreSQL evaluates a policy before any condition of the request that could reveal a
row the policy hides, so on a table with a policy it answers a filter from an index only when the comparison is one it
marks leak-proof. Equality and range conditions on `text`, `integer`, `biginteger`, `boolean`, `date`, `datetime` and
`uuid` columns are; the comparisons of a `decimal` column are not, nor is a pattern match or a JSON containment test.
Such a condition is applied to each row the policy admits instead — on a large table, a filter by an indexed `decimal`
column reads every row, and for the master secret too a range over one is planned without the column's statistics. A
table with no policy is not affected: a secret reads it as if it had no row-level security at all.

**What a `Select` policy binds.** Every read of the table: listing and querying, aggregating, a
single record (`404`, or `null` in GraphQL, for a hidden row — as for a row that does not exist),
GraphQL and OData, hierarchy routes, views, bulk exports, and the rows a lookup or rollup on another
table reads through (a lookup of a hidden row reads `null`; a rollup aggregates only what the caller
may read). And every write, because a write returns the row it wrote: an update or delete of a
hidden row finds no row (`404`, or zero rows affected), and a write is refused with `403 FORBIDDEN`
when its caller could not read the row it would leave — inserting a row the policy hides from the
caller, updating a row so that it becomes hidden, or an upsert that lands on a hidden row. Only the
master secret is exempt.

**What a policy for writes binds.** Every route that writes: the data routes, batch, GraphQL, OData,
a transaction, `finalize`, and each row of a bulk import. A record the caller can read and an
`Update` policy does not admit is answered as a record that does not exist by every one of them.
Three cases follow PostgreSQL's own rules rather than the table above:

- An upsert is an insert that may become an update, and answers to both policies. The row it
  proposes must be admitted by the `Insert` policy even if the upsert ends up updating; and if the
  row it lands on is not admitted by the `Update` policy the upsert is refused with `403`, where an
  update by id would have answered `404`.
- On a table created with `systemColumns.softDelete`, `DELETE /api/data/{table}/{id}` marks the row
  instead of removing it. A `Delete` policy binds that too, but answers `403` where a table without
  soft delete answers `404`; an `Update` policy binds it as it binds any other update.
- A `Select` policy still applies to the row a write returns, whatever other policies the table has.

**A policy and a materialized view do not go together.** A materialized view is a stored copy of its
query's result, filled when it is created or refreshed, and PostgreSQL reads the copy without the
base table's policies. So the combination is refused, with `400 INVALID_OPERATION`, from both
sides: a materialized view cannot be created or refreshed if its query reads a table that has an
active policy that narrows reads — a `Select` or `All` policy — (directly, through a join, or through
another view), and such a policy cannot be created or switched back on for a table a materialized
view reads — the message names the view. A policy for `Insert`, `Update` or `Delete` alone does not
narrow what a caller reads, so it does not stand in the way of a materialized view. Use a plain
(non-materialized) view, which shows each caller only the rows that caller may read. A database
that already holds such a pair keeps both, but reading the view is answered with the same `400`
until the view is deleted or the policy is deleted or deactivated; the service log names each pair
at every start. A materialized view over a table with no policy is built and refreshed as before, and read by
every caller but a token ([above](#a-table-with-no-policy)).

**Work done in the background.** A bulk import or export job runs as the caller that requested it:
that caller is stored with the job, and the job reads the table or writes each row as that caller,
whenever it is carried out. A job stored by a version that did not record its requester runs as
nobody — under a policy that compares with the caller its export is empty and every row of its
import is refused and listed in `errorDetails` — and is [reachable](#bulk-operations) with the
master secret only; cancel it with the master secret and request it again. The read that fills
a change notification or a webhook delivery has no caller at all. Under a policy that compares with
the caller, a change event therefore carries the table and the record id with an empty `data`, for
every subscriber alike: notifications are not filtered per subscriber.

**The table under a policy.** A column a policy reads cannot be deleted or given another type while
the policy reads it; the request is refused with `400 COLUMN_USED_BY_POLICY`, naming the policy.
Change or delete the policy first. Renaming such a column is allowed: the policy's expression is
rewritten to the new name in the same step (the name as an identifier — a string literal or a
placeholder that happens to read the same is left alone), and the rows each caller may read do not
change. A column cannot be renamed *to*, or added under, a name a policy on the table already uses
for something else, such as a function (`400 COLUMN_USED_BY_POLICY`) — once a column had the name,
the policy would read it as the column. Deleting the table deletes its policies with it.

Because the service is unauthenticated, an HTTP request's context is the project's anonymous one:
`{{project_id}}` carries the header's value, `{{is_authenticated}}` is `false`, and the
user-bearing placeholders are `NULL` — a policy written against `{{user_id}}` therefore
matches no rows over HTTP, and refuses every insert. That is fail-closed on purpose; there is
currently no way for a caller to assert an end-user identity to this service.

**The expression is a predicate over the row, not a query.** A query inside it, a function outside the
[list](#functions-in-an-expression), a statement separator, a comment opener, an unbalanced parenthesis or an
unterminated quote is refused with `INVALID_EXPRESSION`. A policy
stored by an earlier version that fails that check, or that PostgreSQL can no longer accept, is not
quietly dropped: it admits no row, so what it restricts — the whole table for a `Select` or `All`
policy, the one command for the others — is closed to every caller but the master secret until the
policy is corrected or deleted, and the service log names the table, the policy and the reason at
each start — a security rule that silently stops applying is worse than a table that stops
answering.

---

## Audit log

Every request the service answers for a project is queued for that project's audit log (health and
metrics probes excepted) and written by a background worker after the response is sent, so a request never waits
for the log.

The recording is best-effort. An entry is lost when more than 10,000 are waiting (the oldest are discarded to make
room), when the database cannot take a batch (the failure is logged and the project's whole batch is discarded — a batch is stored whole or not at all), and when the process
dies with entries still waiting. The first two are counted: the `morphdb.audit.dropped` counter on the `MorphDB`
meter adds one for every entry lost, tagged `reason` = `queue_overflow`, `write_failed` or `service_stopped`.
`/metrics` exports it as `morphdb_audit_dropped_total{reason="…"}`. A value above zero means the log has a gap; a process that dies cannot count what it lost.

```yaml
GET    /api/projects/{projectId}/audit/logs          # A page of entries, newest first
GET    /api/projects/{projectId}/audit/logs/{logId}  # One entry
GET    /api/projects/{projectId}/audit/stats         # Counts by category, severity, actor and action
```

| Query parameter (`logs`) | Meaning |
|---|---|
| `category` | `auth` · `data` · `schema` · `admin` · `security` · `system` — the names entries carry (the numbers 0–5 are read too) |
| `minSeverity` | `debug` · `info` · `warning` · `error` · `critical` — this one and the ones above it (or 0–4) |
| `actorId` · `resourceType` · `resourceId` · `action` | Exact match |
| `from` · `to` | ISO 8601 instants |
| `searchText` | Text to look for in the entry |
| `page` · `pageSize` | From 1 · 1 to 100 (default 1 · 50) |
| `orderBy` · `descending` | Default `timestamp` · `true` |

`stats` takes `from` and `to`. A secret confined to one project reads only that project's log.

An entry made for a person's token names the person as its actor (`actorId`, the token's `sub`). When the
token was obtained by exchange for a service acting on that person's behalf, its `act` claim (RFC 8693
§4.1) names the service, and the entry carries it as `actedBy` — so a request an agent made for someone
is told apart from one they made themselves. Of a nested `act`, the outermost is kept: the party acting
when the request was made. An entry from a secret, or from a token without `act`, has none.

## Audit retention

A project decides how much of its own audit history it keeps, through its settings:

```http
POST /api/projects
{ "name": "orders", "settings": { "auditLogRetentionDays": 30 } }
```

Entries older than the window are removed by the server on a recurring sweep — the audit table is
not reachable from the API, so keeping it within its declared size is the server's obligation
rather than something to ask for. The sweep interval is a deployment setting
(`AuditRetention:SweepInterval`, one hour by default); the window is per project.

**Omit the field, or set it to null, and nothing is removed.** A project that has not asked for a
window keeps everything, so introducing the setting does not start deleting history anywhere.
Zero or a negative number is refused with `INVALID_ARGUMENT` rather than stored — a window that
cannot be applied would read back as configured while governing nothing.

The window can be turned on after the fact and governs history already written:

```http
PATCH /api/projects/{id}
{ "settings": { "auditLogRetentionDays": 30 } }
```

> **`settings` replaces the whole object, it does not merge.** Fields you omit go back to their
> defaults rather than keeping their stored values, so send the settings you want the project to
> end up with — read the project first if you are changing one field of several.

---

## Health Checks

```http
GET /health        # Overall health
GET /health/live   # Liveness probe
GET /health/ready  # Readiness probe
```

`/health` runs every registered check, `/health/ready` the checks tagged `ready`, and `/health/live` none:
it answers as long as the process is serving requests. Since 0.44.0 the database is the only check; earlier, a
configured Redis had one of its own. A healthy report is `200`, an unhealthy one `503`; either way the body is:

```json
{
  "status": "Healthy",
  "totalDuration": "00:00:00.0123456",
  "entries": {
    "postgresql": { "data": {}, "duration": "00:00:00.0098765", "status": "Healthy", "tags": ["db", "ready"] }
  }
}
```

`status` is `Healthy`, `Degraded`, or `Unhealthy`. A failing entry adds `description` and
`exception` (the failure's message); members that would be null are omitted.

---

## Errors

Every error is a JSON envelope — **no path answers a 5xx with an empty body**:

```json
{ "error": "ValidationError", "message": "what went wrong, and what is possible", "code": "VALIDATION_ERROR" }
```

**The envelope belongs to routes this API serves.** A URL that matches no route is answered by the
framework, with `404` and no body at all — there is no code to branch on because nothing here
handled it. A client that parses every non-2xx as an envelope should treat an empty body as "this
address is not part of the API", which is a different mistake from any error listed below: the
others say a request was understood and refused.

`code` is the machine-readable contract; branch on it, not on `message` text. Request envelopes are
strict: a JSON member a request body does not declare (a typo'd `filters` for `filter`, a `colums`
for `columns`) answers `400 INVALID_ARGUMENT` naming the member and listing the supported ones —
never a silent drop. (Row-data bodies are dictionaries — arbitrary members are the point; their
unknown-field policy is the write pipeline's `UNKNOWN_COLUMN`.) A `4xx` means the
request must change before retrying; a `500 INTERNAL_ERROR` is a service defect (its message is a
fixed string — internal exception text never reaches the wire) and retrying may succeed. A
`503 DATABASE_UNAVAILABLE` (*Since 0.44.3*) says the database could not be reached — try again shortly.

A validation failure that names a field also carries it under `details` — `{"title": ["a value is
required and cannot be null"]}`.

**GraphQL and OData answer in their own protocols' error shapes, with the same codes.** GraphQL puts an
`errors` entry inside a `200` payload, the code as `extensions.code` and the status the REST door would
answer as `extensions.status`: an unknown column in `aggregate` is `COLUMN_NOT_FOUND`, an unknown
operator `INVALID_ARGUMENT`, a malformed `records` filter `INVALID_FILTER`. OData answers with the HTTP
status and an OData error object — every route under `/odata`, a missing project and a refused secret
included:

```json
{ "error": { "code": "VALIDATION_ERROR", "message": "…", "details": [ { "code": "REQUIRED", "message": "…", "target": "name" } ] } }
```

A failed `$batch` item carries the same object as its `error`. A service defect stays unexplained on
both.

| Status | Code | When |
|--------|------|------|
| 400 | `VALIDATION_ERROR` | A value failed validation — a required / unique / FK / CHECK constraint, a type mismatch, or any mix of write-validation causes; physical `NOT NULL` / `UNIQUE` / foreign-key violations translate to the same code |
| 400 | `UNKNOWN_COLUMN` | A write named a column the table does not declare (see `?ignoreUnknown=true`) — answered whenever undeclared fields are the only thing wrong with the write |
| 400 | `COLUMN_NOT_FOUND` | A query referenced a column the table does not have |
| 400 | `INVALID_FILTER` | A malformed `filter` expression, or an unknown filter operator |
| 400 | `INVALID_WEBHOOK_FILTER` | A webhook `filter` value that is not a scalar literal — object and array values are not supported — or a key that is no column of the table (see [Webhook](#webhook)) |
| 400 | `INVALID_WEBHOOK_URL` | A webhook `url` that is not an absolute `http` or `https` URL without credentials, or whose host is not in `Webhooks__AllowedHosts` (see [Webhook](#webhook)) |
| 400 | `INVALID_ARGUMENT` | A malformed value elsewhere in the request (e.g. an unknown column type — the message lists the supported set); a query parameter the route does not take (the message names it and lists the ones the route takes); or a conditional header (`If-Match`, `If-None-Match`, `If-Unmodified-Since`) on a request that changes something, other than the `If-Match` the single-row update and delete evaluate |
| 400 | `MISSING_PROJECT` | The request did not say which project it applies to — send `X-Project-Id` |
| 400 | `INVALID_PROJECT_ID` | `X-Project-Id` was sent but is not a GUID |
| 400 | `INVALID_EXPRESSION` | A CHECK predicate, index predicate, policy expression, or a view's join condition or column expression that holds something [an expression may not](#functions-in-an-expression) — a query, a function outside the list, anything that could escape the clause it is written into —, or that PostgreSQL cannot resolve (a name that is no column of the base table or a joined table, a syntax error, operands of types the operator does not take, a value of the wrong type) — creating or changing a view, creating an index; the answer names the kind of refusal, not the database's text |
| 400 | `DATA_EXCEPTION` | A value the database computes for the request raised a data error — a formula column or a view expression dividing by zero for some row, a number out of range. A read that meets such a row fails as a whole; the answer names the kind of error, not the database's text, and in `details` the formula columns that can have raised it. A formula column can be declared to be empty there instead (`onUndefined`, [Formula columns](#formula-columns)) |
| 400 | `TABLE_HAS_DEPENDENTS` | Deleting a table a view reads or an enforced relation of another table points at — the answer names them; delete them first |
| 400 | `TABLE_USED_BY_VIEW` | Renaming a table to a name a view that reads it cannot write before a column (it contains a dot) or already uses for something else — the answer names the view; change it first, or choose another name |
| 400 | `COLUMN_USED_BY_POLICY` | Deleting or retyping a column a row-level security policy reads, or renaming or adding a column under a name a policy already uses for something else — change or delete the policy first |
| 400 | `COLUMN_USED_BY_CHECK` | Deleting a column another column's CHECK reads, or renaming a column a CHECK reads to a name the CHECK grammar cannot read as a field (one with a space, `null`, a number, a keyword) — the answer names the CHECK and its column; change or clear the CHECK first, or choose another name |
| 400 | `COLUMN_USED_BY_WEBHOOK` | Deleting a column a webhook `filter` names, or renaming such a column to a name the filter already has as another key — the answer names the webhook; change its filter or delete it first |
| 400 | `COLUMN_USED_BY_FORMULA` | Deleting a column a formula column of the table names — the answer names the formula column and its formula; change or delete it first |
| 400 | `VIEW_HAS_DEPENDENTS` | Deleting a view another view reads — the answer names them; change or delete them first |
| 400 | `VIEW_USED_BY_VIEW` | Renaming a view to a name a view that reads it cannot write before a column (it contains a dot) or already uses for something else — the answer names the view; change it first, or choose another name |
| 400 | `COLUMN_USED_BY_VIEW` | Deleting or retyping a column a view reads — of a table, or of a view by a change of that view —, or renaming a column to a name a view that names it cannot take or already uses for something else — the answer names the view; change or delete it first, or choose another name |
| 400 | `COLUMN_USED_BY_LOOKUP` | Deleting a column a lookup needs, or renaming one a lookup orders by to a name with a space or a comma — the answer names the lookup column and its table; delete it first, or choose another name |
| 400 | `COLUMN_USED_BY_ROLLUP` | The same for a rollup, and renaming the column it summarises to `*` |
| 400 | `COLUMN_USED_BY_RELATION` | Deleting a column a relation points at, or an end of a many-to-many relation, or making a column no longer unique while a relation's foreign key points at it — the answer names the relation; delete it first |
| 400 | `EMPTY_BATCH` | A batch request with no operations |
| 400 | `EMPTY_DATA` | A batch write with no rows |
| 400 | `EMPTY_TRANSACTION` | A transaction with no operations |
| 400 | `EMPTY_RECORD_IDS` | A bulk-delete with no record ids |
| 400 | `MISSING_KEY_COLUMNS` | A batch upsert without the key columns to match on |
| 400 | `FILTER_REQUIRED` | A batch update-by-filter without a filter (a full-table write must be said out loud) |
| 400 | `AGGREGATION_REQUIRED` | An aggregate query with no aggregation |
| 400 | `ROW_STATE_NOT_ENABLED` | A row-state operation on a table whose `systemColumns.rowState` is off |
| 400 | `JOB_NOT_COMPLETED` | Reading the result of a bulk job that has not finished |
| 400 | `NOT_MATERIALIZED` | Refreshing or reading a view that is not materialized |
| 400 | `INVALID_NAME` | A table or column name that is empty or over the length limit, or a column name with a leading underscore (those are the system columns') |
| 400 | `RESERVED_NAME` | A name in the space the system reserves for itself: a column named `project_id` (in any case), or the system prefix on a table |
| 400 | `SYSTEM_COLUMN` | An attempt to alter or drop a column the table owns rather than the caller |
| 400 | `UNSAFE_TYPE_CAST` | A column type change whose existing values cannot be converted — export, reload, and change the declaration instead |
| 400 | `INVALID_OPERATION` | A schema operation that is well-formed but cannot apply to this target — creating, refreshing or reading a materialized view over a table that has a row-level security policy that narrows reads (`Select` or `All`), or giving such a policy to a table a materialized view reads |
| 400 | `DDL_EXECUTION_FAILED` | The database refused the schema statement — the message carries what it said |
| 404 | `TABLE_NOT_FOUND` | The table (or the project the request scoped it to) does not exist |
| 404 | `INDEX_NOT_FOUND` | The index id does not exist |
| 404 | `RELATION_NOT_FOUND` | The relation id does not exist |
| 404 | `WEBHOOK_NOT_FOUND` | The webhook id does not exist |
| 404 | `RECORD_NOT_FOUND` | The record id does not exist in the table |
| 404 | `PROJECT_NOT_FOUND` | The project id does not exist, or the project was deleted |
| 404 | `VIEW_NOT_FOUND` | The view does not exist |
| 404 | `JOB_NOT_FOUND` | The bulk job does not exist, or is not this caller's: a job of another project or another caller is answered the same way |
| 404 | `AUDIT_LOG_NOT_FOUND` | The audit log entry does not exist |
| 401 | `UNAUTHENTICATED` | Authentication is enforced and the request presented no valid secret — send `Authorization: Bearer <secret>`. Only answered when a master secret is injected; see [Connection secrets](#connection-secrets) |
| 403 | `FORBIDDEN` | The secret is recognized but may not do this — it is confined to another project, or the route requires the master secret. A token on a route that changes structure. Also a write a row-level security policy refuses: a policy of the table does not admit the row the write would create or leave |
| 404 | `NOT_FOUND` | Another addressable resource (entity set, policy…) does not exist |
| 409 | `ROW_REFERENCED` | Deleting a row (by id, by filter, through OData or GraphQL) that rows of another table still reference through an enforcing relation — delete or re-point those rows first, or declare the relation with `onDelete` `cascade` or `set-null`. A bulk delete is one statement, so nothing it selected is deleted |
| 409 | `DUPLICATE_NAME` | Creating or renaming a table, column, index or view under a name that is taken — also when the request that took it is still in flight. A table declared with one column name twice, in any case (`qty` and `QTY`), is answered the same way |
| 409 | `DUPLICATE_SLUG` | Creating a project under a slug that is taken |
| 409 | `DUPLICATE_PROJECT_ID` | Creating a project under an id that is taken — only reachable when the request chooses the id. A deleted project still holds its id |
| 409 | `SCHEMA_VERSION_CONFLICT` | An optimistic schema update lost the race |
| 409 | `LOCK_ACQUISITION_FAILED` | A concurrent schema operation holds the lock — retry |
| 410 | `EXPORT_EXPIRED` | Downloading an export whose `expiresAt` has passed — its file is no longer kept; request the export again |
| 412 | `PRECONDITION_FAILED` | A single-row update or delete named an `If-Match` entity tag the row has moved past (or one that can never match — a weak tag) — nothing was written; read the row again. See [Optimistic concurrency](#optimistic-concurrency--etag-and-if-match) |
| 413 | `REQUEST_TOO_LARGE` | The request body is larger than the server reads: 30,000,000 bytes, on every route. Nothing was written; send the rows in smaller requests |
| 429 | `RATE_LIMIT_EXCEEDED` | The project has used its request quota for the current window — only answered when [rate limiting](#rate-limiting) is turned on. `Retry-After` says how many seconds until the window resets |
| 500 | `INTERNAL_ERROR` | Our defect, logged on the server — never your request's fault |
| 503 | `DATABASE_UNAVAILABLE` | *Since 0.44.3* (until then `500 INTERNAL_ERROR`, and on the transaction route a `400` carrying the driver's message). The database could not be reached or was going away — a connection refused or lost, no connection free, a server starting up or shutting down. Not your request's fault; try again shortly. A write that answers it was not applied, unless the connection was lost while it was committing — read before repeating a write that is not safe to repeat. On the routes that report each item inside a `200` (batch operations, seed), an item that met it says so in its own error |
| 503 | `SECRETS_NOT_CONFIGURED` | A secret-management route was called on a service that has no master secret injected — there is no caller it could tell apart, so it declines rather than issuing credentials to anyone who reaches the port |
