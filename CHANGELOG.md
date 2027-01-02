# Changelog

## 0.49.0

A relation's `onDelete` holds on a table with soft delete, and the server image carries the licenses of everything in it. A `0.48.x`
client works with `0.49.0`. One thing answers differently after the upgrade: on a table with soft delete, deleting a row that others still
point at can be refused with `409`, or reach those rows, as the relation declares.

### Added

- The server image carries the licenses of what is in it, in `/licenses`: each NuGet package with its license and notices, each package of
  the base image with the address of its exact source, and the texts. Its labels name the commit it was built from and its license.
- The same for the images published before, which carry no such folder: [docs/image-notices](docs/image-notices/README.md) covers `0.2.0` to `0.48.0`.

### Fixed

- The server image's title, description and creation date were those of the base image ("ubuntu"). They are its own now.
- **A relation's `onDelete` holds on a table with soft delete.** A row deleted by marking it was deleted whatever pointed at it, and the rows
  pointing at it stayed, naming a parent no read shows. Now `no-action` and `restrict` refuse the delete with `409 ROW_REFERENCED` while an
  unmarked row points at it, `cascade` deletes those rows as their own table deletes, and `set-null` and `set-default` let go of it. This
  is so on every way of deleting, for rows the caller may not see too, and for tables that exist already once the server has started. Rows
  left without a parent before the upgrade stay as they are. A delete that used to answer `204` can answer `409`: delete or re-point the
  rows first, or declare the relation with another `onDelete`.

## 0.48.0

A CHECK holds against changes made at the same moment, values mean the same whatever zone the server is in, and one row a formula
cannot compute no longer has to refuse the read of a table. A `0.47.x` client works with `0.48.0`. Two things read differently after
the upgrade: a formula that divides integers and returns `decimal` keeps the fraction, and on a server that is not in UTC an instant
written without an offset is UTC.

### Added

- `onUndefined` on a formula column: `null` leaves the value empty on a row an operation of the formula has no result for (a
  division by zero, the logarithm of zero), so that one row no longer refuses every read of the table. The default, `fail`,
  is what a formula column did before.
- The `400 DATA_EXCEPTION` a read answers for such a row names, in its message and in `details`, the formula columns that can have
  raised it.

### Changed

- **`/` in a formula that returns `decimal` keeps the fraction of two integers**: `7 / 2` is `3.5`, and was `3`. A formula that
  returns `integer` or `biginteger` divides as before. To keep the whole number in a decimal column, write `FLOOR({a} / {b})`.
- **Everything is read and computed in UTC.** The service's connections took their time zone from the database server or role,
  so on a server in another zone an instant written without an offset was stored as another instant than a filter reads it
  as, and a formula's `HOUR` or `TODAY` followed the server. Instants stored earlier are not touched: where the server or
  role is not in UTC, rows written without an offset hold the instant they were stored as.
- A batch insert into a table with a unique column no longer asks the database about each row first; a refused batch is
  answered as before, naming the row and the value.
- For code that uses the `MorphDB.Npgsql` package directly: `WritePipeline` takes the connection factory, `CheckValidator`
  takes nothing, and `FormulaColumnConfig` is a record.

### Fixed

- A CHECK over two columns could be broken by two requests that each changed one of them at the same moment. Each was judged
  against a row read before the write, both were accepted, and the row was left breaking the CHECK. One of them is now
  refused, on every door. Rows left so by an earlier version are kept until they are corrected; a change of either column is
  refused until the row holds.
- A default of a `date` or `datetime` column was read in the zone and culture of the machine the service runs on, and so was
  a `date` or `time` value written with an offset: `2026-12-29T20:00:00Z` could be stored as the 30th.
- `GET /api/views/{name}/stale` could answer that a materialized view is fresh right after a view or table it reads was
  changed, when the clock of the service runs ahead of the database's.
- An update or a soft delete by filter took `_updated_at` and `_deleted_at` from the database's clock and every other write takes them
  from the service's, so a row's `_updated_at` could move back when the two differ. They are of one clock.
- GraphQL mutations read a value's type from the shape of its text, before the column was known. A `time` column took no
  value; a text shaped like a date or an id was stored as another text (`2026-12-29T00:00:00Z` as `2026-12-29 00:00:00+00`, an
  id in lower case), and a date without a time could answer an execution error; a JSON object or list was stored as a JSON
  string holding its text. The column decides, as on the other doors. Values stored so by an earlier version stay as they
  are.

## 0.47.0

A view can read another view, so a value already aggregated can be read again. A `0.46.x` client works with `0.47.0`, and nothing
changes for a view over tables.

### Added

- A view can read another view: `baseTable` and a join's `table` take a view's name. A value already aggregated can be read
  again — the average or the largest of sums, a row's share of a total, two child tables added up side by side — which was
  `404 TABLE_NOT_FOUND`. Every table underneath is read through its row-level security policies as the caller. A
  materialized view cannot be read by a view; a materialized view can read plain ones.
- `400 VIEW_HAS_DEPENDENTS` (deleting a view another reads) and `400 VIEW_USED_BY_VIEW` (renaming one to a name its reader
  already uses). `400 COLUMN_USED_BY_VIEW` also answers a change of a view that takes a column a view above reads.

### Changed

- For code that uses the `MorphDB.Npgsql` package directly: `ViewQueryBuilder` takes the view repository, and
  `ViewDefinition` is a record with a `Views` member the service writes.

## 0.46.1

A fix release: a parent and its children are saved together whatever types their columns are, and a view can read one table
twice. A view that gives two of its tables one name, and one with an `aggregation` the service does not know, are now
refused. A `0.46.0` client works with `0.46.1`.

### Fixed

- `POST /api/batch/transaction` refused a date, a time, a date and time or an id written as text — as JSON writes them, and as the
  other doors take them — with `400 TYPE_MISMATCH`, so a parent and its children could not be saved together when a column held
  one. It takes them.
- Deleting a row that is still referenced through a relation with `onDelete: restrict` answered `500` on PostgreSQL 18 and
  later. It answers `409 ROW_REFERENCED`, as on earlier ones.
- Creating a project under the slug of a deleted one answered `500`. A deleted project gives up its slug, and its id stays
  taken; two requests racing for one slug are answered `201` and `409 DUPLICATE_SLUG`. A database made by an earlier version
  is brought forward at start.
- The `alias` of a view's join could not be written before a column, so a view could not read one table twice, and a table
  joined twice with no alias answered `500`. The alias names the join wherever the view names a column, a table can be joined
  to itself, renames follow it, and two tables under one name are refused with `400` saying which name. In a view that joins its base
  table to itself, the table's own name now stands for the base row.
- A view column's `aggregation` the service does not know was dropped, and the view answered its rows unaggregated. It is
  refused with `400 INVALID_ARGUMENT`, naming the ones there are.
- `DELETE /api/security/policies/{policyId}` answered `204` for a policy the project does not have. It answers `404`, as
  changing one does.

## 0.46.0

A security release: an expression in a view, a policy or an index can no longer read outside its own tables. Some
expressions accepted until now are refused — read "Breaking" before upgrading. A `0.45.x` client works with `0.46.0`.

### Security

- An expression could read outside its project. A view's join conditions and column expressions, a policy's expression and
  an index `where` are run with the service's own database role, and a query inside one, or a function that runs
  a query or reads a file or a setting, was run as written. A secret confined to one project may declare views and policies,
  so it could read other projects' rows and the service's own tables. Every release up to 0.45.1 is
  affected; **upgrade if you issue secrets with a `projectId`**, or if anyone who may change a schema should not read the whole database.
  An expression now holds the columns of its own tables, operators, literals and
  [a list of functions](docs/API.md#functions-in-an-expression), and everything else is refused with `400 INVALID_EXPRESSION`.
- Text written as `E'…'`, `U&'…'` or `$$…$$` was read by other rules than PostgreSQL's, so the check for a statement
  separator or an unbalanced parenthesis could be passed by hiding one behind it. These forms are refused.

### Breaking

- An expression that holds a query, a function outside the list, or a cast to `regclass` and its like is refused. **What to do**:
  read another table through a view's `joins`, a lookup or a rollup instead of a query; write a column named `select` or
  `table` in double quotes.
- A view stored with such an expression is not read or refreshed — `400 INVALID_EXPRESSION` — until it is changed or
  deleted, and a policy stored with one admits no row but to the master secret; the service log names the policy at each start. **Before upgrading**, look through the
  expressions `GET /api/views/{name}` and `GET /api/security/policies/{tableName}` show.

### Docs

- What MorphDB costs over direct SQL is measured and can be measured again: `benchmarks/run.sh`, with its results and what they do not say in
  `benchmarks/README.md`.

## 0.45.1

A fix release: changing whether a column may be empty now changes the column itself. Nothing else changes, and a
`0.45.0` client works with `0.45.1`.

### Fixed

- Changing whether a column may be empty (`PATCH /api/schema/tables/{t}/columns/{c}` with `nullable`) changed the
  column's metadata and left the column itself as it was. A column made required kept the rows that had no value
  in it, and the request was answered `200`; a column made optional still refused an empty value, as a database
  error rather than the column's own rule. The change now applies to the column: making a column optional lets an
  empty value in, and making it required while a row has no value in it is refused with
  `400 COLUMN_HAS_EMPTY_VALUES` and changes nothing.

## 0.45.0

A feature release: a route that replaces part of a table in one transaction, so a reader never sees the
table between the delete and the insert. Nothing else changes, and a `0.44.3` client works with `0.45.0`.

### Added

- `POST /api/batch/data/{table}/replace` — and `BatchClient.ReplaceAsync` — removes the rows a list of filter
  groups selects and inserts records, in one transaction. A table kept as the copy of something else used to be
  rewritten with a bulk delete and a bulk insert, and a reader between the two saw it short; a reader of a replace
  sees the table before or after, never in between. A group's filters all apply and a row any group selects is
  removed, so rows can be selected by more than one column at once. A group with no filter is refused
  (`FILTER_REQUIRED`); a refused record leaves the table as it was.

## 0.44.3

A fix release: a request that cannot reach the database answers `503`, and a view read after the view was
redefined is no longer failed. Nothing else changes, and a `0.44.2` client works with `0.44.3`.

### Fixed

- A request that could not reach the database — a connection refused or lost, no connection free, PostgreSQL
  starting up or shutting down — was answered `500 INTERNAL_ERROR`, which tells a caller the service has a defect,
  and the transaction route answered it `400` with the driver's own message. It answers `503 DATABASE_UNAVAILABLE`
  now, so a retry policy can tell «wait» from «give up». The doors that answer item by item (batch operations,
  seed) still answer `200` and report the outage on each item it failed, with the same code and message.
- Reading a view's rows (`GET /api/views/{name}/data`) answered `500` once after the view was redefined by another
  instance: the connection still held a statement prepared against the view's earlier columns, and PostgreSQL
  refuses to run it. The statement is sent again, as the table routes have done since 0.44.2.

## 0.44.2

A fix release: a request sent just after a table's columns changed is no longer failed, and a body over the size
limit answers `413`. Nothing else changes, and a `0.44.1` client works with `0.44.2`.

### Fixed

- A request that reached a table just after one of its columns was added, dropped or retyped could be answered
  `500`, on each connection that had the statement prepared (PostgreSQL's `cached plan must not change result
  type`). It happened to reads and writes alike, through REST, OData and GraphQL, under traffic or when another
  instance made the change; the transaction door answered it as `400`, as if the request were at fault, and the
  batch doors reported it inside a `200`. Nothing was written by a request that failed this way. Such a statement is
  now sent again where nothing is lost by it, and a transaction begins with no statement prepared, so the request
  is answered as one sent before the change. Since 0.29.0.

- A request body over the server's limit (30,000,000 bytes) answered `500`. It is `413` `REQUEST_TOO_LARGE`, and the
  message says the limit.

## 0.44.1

A fix release: a JSON value holding half of a surrogate pair is refused with `400` instead of answering `500`.
Nothing else changes, and a `0.44.0` client works with `0.44.1`.

### Fixed

- A value for a `json`, `array`, `multiselect` or `attachment` column that holds half of a surrogate pair in a
  string (`"\ud800"`) answered `500`. It is refused with `400` `VALIDATION_ERROR` naming the field, as it already
  was in a text column; nothing is stored.

## 0.44.0

The Redis schema cache is gone: it could serve a table definition from before a change. If `ConnectionStrings:Redis` is
set, remove it before upgrading — the service refuses to start with it. Without that setting nothing about the API
changes except how long an expired token is accepted, and a `0.43.x` client works with `0.44.0`.

### Changed

- The quick-start in the README and `docker-compose.yml` use PostgreSQL 19, the newest major the suite runs on, and
  mount the data volume at `/var/lib/postgresql` (the 18 and later image refuses one at `/var/lib/postgresql/data`).
  An installation made from the earlier quick-start keeps working with its own image and mount; moving it to 19 needs
  `pg_upgrade`, or a dump and restore, first — the README's «PostgreSQL 18 and later images» says how.

- Dependencies: OpenTelemetry 1.22.0 (the API, the hosting extensions, the OTLP exporter and the ASP.NET Core, HTTP and
  runtime instrumentation; the Prometheus exporter at 1.22.0-beta.1),
  ModelContextProtocol.AspNetCore 2.5.0.

### Fixed

- A person's token is refused once it is a minute past its expiry. It was accepted for five minutes past it, which the
  documentation did not say. If a server's clock runs more than a minute behind the issuer's or ahead of it, set it right.

- The manifests under `deploy/kubernetes` run `ghcr.io/iyulab/morphdb` at the released version. They named `morphdb/api:latest`,
  an image this project never published: the deployment could not start, and the name is free on Docker Hub for anyone to
  claim. If you applied them as they were, change the image.

### Removed

- **The Redis schema cache (breaking if you set it).** A service configured with `ConnectionStrings:Redis` refuses to
  start and says why: remove the setting. Nothing replaces it, because table definitions are already cached in the
  service's own memory and forgotten when the database reports a change, whichever instance made it. The copy in Redis
  had no such signal. While Redis was unreachable, a schema change was committed and then answered `500` after about
  twenty seconds, every definition read took about sixteen, and once Redis was back the definition from before the
  change was served for up to five minutes. A service started without Redis answered `500` to every definition read.
  Gone with it: `ISchemaCache`, `SchemaCacheOptions`, `RedisSchemaCache`, `CachingSchemaManagerDecorator`,
  `MorphDbNpgsqlOptions.RedisConnectionString` and `.SchemaCacheOptions`, the `redis` entry in `GET /health`, and the
  `Microsoft.Extensions.Caching.StackExchangeRedis` and `StackExchange.Redis` dependencies of `MorphDB.Npgsql`.

- `docker-compose.test.yml`. Only the archived SDKs' test suites, which nothing runs, named it; the server's integration
  tests start their own PostgreSQL. Its API health check called `curl`, which the image does not have, so the container
  was reported unhealthy whatever the service did.

## 0.43.2

A fix release for apps on .NET 11: a CHECK constraint or computed default that reads a `double` or `float` operand
reads the number it stands for again. The service and its image move to .NET 11; the packages still target `net10.0`.
A `0.43.1` client and server work with `0.43.2`.

### Fixed

- A CHECK constraint or computed default that reads a number handed over as a `double` or `float` (a GraphQL `Float`,
  for one) reads the value the number stands for (`0.1`) on every runtime. On .NET 11 a cast to `decimal` keeps every
  binary digit (`0.1000000000000000055511151231`), so `x <= 0.1` could refuse `0.1`.

### Changed

- The service, its image and the MCP host run on .NET 11 (image `aspnet:11.0`); building from source needs the .NET SDK 11.
  `MorphDB.Core`, `MorphDB.Npgsql` and `MorphDB.Client` still target `net10.0`, so .NET 10 and .NET 11 apps both consume them.
- Dependencies: `Microsoft.AspNetCore.Authentication.JwtBearer` 11.0.1, HotChocolate 16.8.2 and `Microsoft.AspNetCore.OData` 9.7.0 (the service).

## 0.43.1

A security release: `MorphDB.Client` no longer resolves the vulnerable `System.Text.Json` 11.0.0
(CVE-2026-128145), and the image runs on the patched .NET runtime 10.0.16. Nothing else changes; a `0.43.0` client and
server work with `0.43.1`.

### Security

- **CVE-2026-128145 (GHSA-jhxf-6qff-p2jg, .NET denial of service).** `MorphDB.Client` now depends on
  `Microsoft.AspNetCore.SignalR.Client` 11.0.1, which brings `System.Text.Json` 11.0.1; `0.43.0` resolves the vulnerable
  11.0.0. The service and its image are built with the .NET SDK 10.0.405 (runtime 10.0.16), and `System.Text.Json` and
  `Microsoft.Bcl.Cryptography` are pinned to 11.0.1 where a dependency still asks for a vulnerable version.

### Changed

- Dependencies: ASP.NET Core packages 10.0.16, `Microsoft.Extensions.Caching.StackExchangeRedis` 11.0.1 and
  `Microsoft.NET.Test.Sdk` 18.13.0.

## 0.43.0

A table can be renamed without breaking what reads it: lookups, rollups, views and waiting import or export jobs follow the
rename, and a refused delete names what is in the way. **Breaking:** a lookup or a rollup stays with its target table, not
with the table's name — see Changed. What an earlier version left with an old name is not repaired — see Fixed. Nothing
changes for the deployment; a `0.42.x` client works against a `0.43.x` server.

### Changed

- **Breaking: a lookup or a rollup stays with its target table when the table is renamed.** It was bound to the name: after
  `t` was renamed to `t_old` and a new `t` was made, it read the new `t`. It now reads `t_old`, as a view does. To put
  another table in a target's place, delete the target and create it again under its name (with `whenTargetMissing` `null`
  or `empty`), or declare the lookup or rollup again.
- Dependencies: ASP.NET Core packages 10.0.15 (a security release), HotChocolate 16.8.0, OpenTelemetry 1.21.0, StackExchange.Redis
  3.5.0, ModelContextProtocol 2.4.1, Dapper 2.1.100 and patch releases of Serilog and Swashbuckle; built with the .NET SDK 10.0.404.

### Fixed

- Renaming a table left every lookup and rollup that reads it with the old name: each read of the table that carries one was
  refused with `400 INVALID_EXPRESSION`, and one declared with `whenTargetMissing` `null` or `empty` read nothing, with no
  error, from a target that was there. A rename now rewrites them in the same change. One already left with an old name is
  not repaired: delete it and declare it again.
- Renaming a table left the declaration of every view that reads it with the old name: the view still read, and every later
  change of it answered `404 TABLE_NOT_FOUND`. A rename now rewrites the declaration, wherever it names the table. It is
  refused with the new code `400 TABLE_USED_BY_VIEW` when a view writes the table's name before a column and the new name
  contains a dot, or when a view that reads the table already writes the new name before a column for something else. A view
  already left with an old name is not repaired: give it its declaration again with `PATCH`.
- Deleting a table a view reads was refused with the advice to delete relations, whether or not there were any.
  `TABLE_HAS_DEPENDENTS` now names the views that read the table and the relations that point at it.
- A lookup or a rollup declared at the moment its target, or a column of it, was renamed could be stored with the old name.
- An import or export job still waiting when its table was renamed failed, or ran on another table made under the old name.
  It is carried out on the table it was requested for.
- The compose file's `tools` profile did not start: pgAdmin refuses a sign-in address under `.local`. It is now
  `admin@example.com`, on pgAdmin 9.19.

## 0.42.0

A column can be renamed, retyped or deleted without silently breaking what reads it: CHECKs, webhook filters, formulas,
views, indexes, lookups, rollups and relations follow a rename, and a delete one of them needs is refused, naming it.
**Breaking, as a refusal:** a CHECK that could not hold is refused when it is declared, a webhook `filter` key that is no
column is refused — see Changed — and deleting a column that something else reads is refused with a `COLUMN_USED_BY_*`
code — see Fixed. What an earlier version stored is kept as it is. Nothing changes for the deployment; a `0.41.x` client
works against a `0.42.x` server.

### Changed

- **Breaking: a CHECK with a part that lets values through unchecked is refused when it is declared.** A literal the column's type
  cannot read (`done = 1` on a boolean, `qty > 'abc'` on a number, an unquoted number on a text column), a comparison
  with `null`, two columns whose types are not compared as values, `MATCHES` on a column that is not text and a pattern
  that is not a regular expression were accepted and then let through every value they could not read. Creating a table, adding a column
  and changing one answer `400` naming the part instead, and so does changing a column's type when a CHECK that stays
  could no longer hold. A CHECK stored by an earlier version is kept as it is. To keep such a declaration's intent,
  write the literal in the column's type (`done = true`, `code = '7'`), or drop the part. A text column can no longer
  be compared with an unquoted number: it was compared as a number only for values that read as one, and quoting the
  number compares text, which orders differently (`'10' < '9'`) — a column that holds numbers is declared as a number.
- **Breaking: a webhook `filter` key that is no column of the table is refused.** Registering a webhook, or changing its
  filter, with a misspelt key (or one in another case) was accepted, and the webhook was then never delivered. Both answer
  `400 INVALID_WEBHOOK_FILTER`, naming the key. A filter stored by an earlier version is kept as it is.

### Fixed

- A CHECK that names a column in another case than it was declared with (`high >= LOW` over `low`) was accepted and then
  not held: a write found no value under that spelling and let every row through. A write now finds the column the
  declaration found, so one that passed before can be refused. Stored rows are not re-examined.
- Renaming a column left every CHECK that reads it — its own (`qty > 0`) and another column's (`high >= low`) — reading
  the old name, a field no row has, so the CHECK let every value through. A rename now rewrites those CHECKs to the new
  name in the same change; a quoted literal or a pattern that reads like the old name is left as it is. A new name a
  CHECK cannot read as a field (one with a space, `null`, a number, a keyword) is refused with
  `400 COLUMN_USED_BY_CHECK` while a CHECK reads the column. A CHECK already left reading a renamed column's old name is
  not repaired: declare it again.
- Changing a column's type without giving `check` deleted the column's own CHECK, so `qty > 0` let `-1` through
  after `qty` became a decimal — also when the same change renamed the column. A change now keeps the CHECK unless it
  gives `check`; a blank `check` still clears it. A CHECK already deleted this way is not restored: declare it again.
- Deleting a column another column's CHECK reads (`low` under `high >= low`) left that CHECK reading a field no row
  has, so it let every value through. The delete is now refused with `400 COLUMN_USED_BY_CHECK`, naming the CHECK and
  the column that carries it, as a delete under a row policy that reads the column is; change or clear the CHECK
  first. A column's own CHECK still goes with the column. A CHECK already left reading a deleted column is not
  repaired: change or clear it.
- Renaming or deleting a column a webhook `filter` names (`{"status": "open"}`) left the filter naming a column the
  table no longer has under that name, so the webhook was never delivered again, with no error. A rename now rewrites
  the key in every filter of the table that names the column, a paused webhook's too; a rename to a name the filter
  already has as another key, and a delete of a column a filter names, are refused with the new code
  `400 COLUMN_USED_BY_WEBHOOK`, naming the webhook. A filter already left naming a renamed or deleted column is not
  repaired: change it.
- Renaming or deleting a column a formula names (`{price} * quantity`) left the formula naming a column the table no
  longer has under that name, and every read of the table — list, single record, aggregate, a webhook delivery's
  row — was refused with `400 INVALID_EXPRESSION`. A rename now rewrites the reference in every formula of the table
  that names the column (a string literal that reads like it is left alone; a new name that cannot be written bare is
  written in braces). Deleting a column a formula names is refused with the new code `400 COLUMN_USED_BY_FORMULA`,
  naming the formula column. A formula already left naming a renamed or deleted column is not repaired: change it.
- Renaming a column a view names left the view's declaration with the old name: the view still read, and every later
  change of it was refused with `400 INVALID_EXPRESSION`. A rename now rewrites the declaration of every view that names
  the column — of its own table or a joined one, in a source, an expression, a join condition, a filter, a group or an
  order; aliases stay. A rename to a name with a dot while a view names the column, or to one a view over the table
  already uses for something else (a function, an aggregate's alias it orders by), is refused with the new code
  `400 COLUMN_USED_BY_VIEW`. A view already left with an old name is not repaired: change it, giving the parts that name it.
- Deleting a column a view reads answered `500`, and changing its type `400 DDL_EXECUTION_FAILED` without saying which
  view. Both are now refused with `400 COLUMN_USED_BY_VIEW`, naming the view.
- Changing a view's `columns` left it listing the columns it had before, so a condition on a new one was refused as a
  column the view does not have; and taking a column away, or giving another under its name, answered `500` unless the
  view was materialized. The view now has, lists and reads the columns the change gives.
- A table listed an index over a renamed column under the old name, and kept listing an index that had gone with a
  deleted column (one over it, or one whose `where` reads it), whose name then could not be used again. The list now
  follows both. An index already listed under an old name is not repaired; one that is gone is taken off the list when a
  column of its table is next deleted.
- Renaming a column a lookup or a rollup names — the lookup's own `relationColumn`, or a column of the target — left the
  declaration with the old name: every read of the table that carries it was refused with `400 INVALID_EXPRESSION`, and
  one declared with `whenTargetMissing` `null` or `empty` read nothing, with no error, from a target that was there. A
  rename now rewrites every lookup and rollup of the project that names the column. A rename to a name with a space or a
  comma while one orders by the column, and a delete of a column one needs, are refused with the new codes
  `400 COLUMN_USED_BY_LOOKUP` and `400 COLUMN_USED_BY_ROLLUP`, naming the column that carries it; a target declared to be
  missing at times still loses its columns freely. A declaration already left with an old name is not repaired: delete
  the column and add it again.
- Deleting a column a relation points at answered `500`, or, for a relation that does not enforce, left the relation
  pointing at nothing. It is now refused with the new code `400 COLUMN_USED_BY_RELATION`, naming the relation, and so is
  making the column no longer unique while the relation's foreign key needs it. Deleting the column a relation is
  declared on deletes the relation with it, where the relation stayed listed and could not be deleted; one left so can
  be deleted now.
- A name a rename had let go could not be used again: under the old name of a renamed one, adding a column or creating a
  table was refused with `400 DDL_EXECUTION_FAILED`, adding a derived column with `409`, and creating a view answered `500`.
- `ISchemaManager.RenameColumnAsync` renamed the physical column and left the constraints named after the old one, so
  deleting a relation left its foreign key refusing writes, and a column made no longer unique still refused duplicates.
  It now changes the logical name only, as renaming over HTTP does, and constraints are found by the column they are on,
  which also lets go of those an earlier rename left.
- With the distributed schema cache, a change of a column left the cached definitions of other tables that name it as
  they were until they expired.

## 0.41.0

A CHECK holds the values it should: a decimal beyond a double's precision, a boolean column and a change to one of two
dates no longer pass a constraint that refuses them, and an aggregation's `having` no longer answers `500` to a value
written as text or counts the groups it drops. **Breaking:** a CHECK compares values as the column's type reads them, so
a write that passed before can be refused, and one that was refused can pass — see Changed. Stored rows are not
re-examined. Nothing changes for the deployment; a `0.40.x` client works against a `0.41.x` server.

### Changed

- **Breaking: a CHECK compares values as the column's type reads them.** A decimal is compared with every digit it was
  written with, and `=` / `!=` no longer treat numbers within `0.0001` of each other as equal. Numbers in an expression
  are read in the invariant culture. Text columns are compared as text: `code = '007'` no longer holds for `7`, and
  `high > low` orders `"10"` before `"9"`. A write that passed before can now be refused, and one that was refused
  (`price != 0` with `0.00001`) can now pass. Stored rows are not re-examined.

### Fixed

- A CHECK let through values it should refuse: a decimal that differs from the bound only beyond a double's precision,
  any value of a boolean column (`done = true` accepted `false`), and a change to one of two dates, which was not
  compared with the date the row stores. Date-times with different offsets are now compared as instants.
- A `having` value written as text no longer answers `500`: it is read as what the aggregate is, and one that cannot be
  (or any condition on an `arrayAgg`) is `400`.
- The total of groups an aggregation pages over counted the groups its `having` conditions drop.

## 0.40.0

A person's token no longer reads or writes a table that has no row-level security policy: such a table is closed to a
token until a policy says which rows it may. Breaking for an application that reads or writes through a token a table
it never gave a policy, and for the deployment: a second database role, `morphdb_token`, has to exist before this
version starts — see the entries under Changed. Nothing changes for a caller that uses a secret, or for a table that
has a policy.

### Changed

- **Breaking: a table with no row-level security policy is closed to a person's token.** Data that a token could read
  stops being visible when this version starts. A request authenticated by a token (`Security__Tokens__Issuer`) read
  every row of a table that had no policy, and could write any row. It now reads **no row** of such a table — an empty
  list, a count of `0`, `404` for one record — through every door: `/api/data`, a query or aggregate, OData, GraphQL, the
  MCP tools, a view over the table, a bulk export, a lookup or rollup that reads through it, and the realtime
  `RecordCreated` and `RecordUpdated` notifications, which are no longer delivered to a subscriber that connected with
  a token. Creating a row is refused
  with `403` (`FORBIDDEN`, "Table '…' has no row-level security policy, and a table with none is closed to a caller
  authenticated by a token"); changing or deleting one answers `404`, or zero rows affected. Reading a materialized view
  that reads such a table is refused with `403`.

  **What to do before upgrading:** for each table a token should read or write, declare a policy
  (`POST /api/security/policies`). A table is closed only while it has no active policy at all; the first active policy,
  of any type, opens it as far as that policy says, and a command no policy names stays unrestricted. For a table whose
  rows belong to people, a `Select` policy such as `{"policyType": "Select", "expression": "owner_id = {{user_id}}"}`.
  To keep one table exactly as it was — every row, to every valid token, for every command —
  `{"name": "open_to_tokens", "tableName": "…", "policyType": "All", "expression": "true"}` — or, for a table a
  materialized view reads, which cannot be given a `Select` or `All` policy, the same with `"policyType": "Insert"`,
  which restricts nothing and lets tokens read the view again. Policies can be declared on
  the version you run now, where they already hold. A table with at least one active policy is not affected at all;
  deleting or deactivating a table's last active policy now closes it to tokens instead of opening it to them.

  **Who is not affected:** a secret — the master secret, an issued secret, a secret confined to a project — a service
  that enforces no secret, and an application that uses MorphDB in-process without a token read and write a table with
  no policy as before. A token still lists and describes tables; what it may change is the next entry.

  **When it takes effect:** a table created from this version on is closed from the moment it exists. A table created
  earlier is closed when the service starts — start-up touches no row, and issues no statement on later starts.
  PostgreSQL enforces it, through the role a statement runs as: a request authenticated by a token has its connection
  switched to a role of its own, `morphdb_token`, which owns no table. Every table now has row-level security enabled,
  where a table with no policy had it off; it is forced only on a table that has a policy. A table with none carries no
  policy at all, so the token role finds no row in it, while its owner and the members of its owner — the roles a
  secret's statements run as — read and write it as they did with row-level security off, from the same indexes and
  with the same row estimates.

- **Breaking, for the deployment: a second role to create, and data tables change owner.** The role MorphDB logs in as
  must be a member of `morphdb_token` as it must of `morphdb_bypass`, and the service refuses to start otherwise
  (`MISSING_TOKEN_ROLE`, naming the statements). **What to do before upgrading:** as a database administrator,
  `CREATE ROLE morphdb_token NOLOGIN; GRANT morphdb_token TO <service role>;` — `scripts/init.sql` and
  `scripts/migrate-to-service-role.sql` do it for a new database, and the role name can be changed with
  `MorphDbNpgsqlOptions.RowLevelSecurityTokenRole`. At its first start this version hands every data table to
  `morphdb_bypass` (the service role keeps every right over them as its member) and grants that role `CREATE` on the
  schema they live in, which PostgreSQL requires of a table's owner. Stop every instance of an earlier version before
  the first one of this version starts: an earlier instance that starts, or stores a policy, afterwards writes the
  table's policies for the service role alone, and a token is then not held to them until this version starts again. Two consequences for a database reached directly:
  a connection switched to `morphdb_bypass` can now alter or drop a data table, where it could only read and write
  rows; and a role you granted access to MorphDB's tables yourself reads no row of a table with no policy until it is
  made a member of `morphdb_bypass`. `pg_dump` as the service role works on a table with no policy and fails on a table
  with one, as before.

## 0.39.0

A security release. A person signed in with a token could rewrite or delete the row-level security policy that decides
which rows that person reads, and could drop the table: the routes that change structure answered a token as they
answer a secret. They now answer a token `403`. Breaking for an application that changed tables, views or policies
with a person's token — see the entry under Changed. Nothing changes for a caller that uses a secret.

### Changed

- **Breaking: a token changes no structure.** A request authenticated by a token (`Security__Tokens__Issuer`) is
  answered `403` (`FORBIDDEN`) by every route that creates, changes or deletes a table, column, index, relation, view
  or row-level security policy, and by the refresh of a materialized view (`POST`, `PATCH` and `DELETE` under
  `/api/schema`, `/api/security/policies` and `/api/views`). These routes answered a token as they answer a secret, so
  a person could rewrite or delete the policy that decides which rows that person reads — `PATCH` its expression to
  `true`, and every row of the table was theirs to read — and could drop the table. A token still reads the structure:
  the table list, a table's description and history, its policies, the views and their rows. Nothing changes for a
  secret — the master secret or an issued one — nor for a service that enforces none. **What to do before upgrading:**
  send schema, view and policy changes with a secret; an application that let signed-in people change structure
  through MorphDB with their own token has to make those calls itself, with a secret, after deciding who may.

### Added

- **A caller's security context says which kind of credential it came in with** — `SecurityContext.Credential`
  (`CallerCredential.None`, `Secret` or `Token`) in `MorphDB.Core`. A secret and a token both leave `IsAuthenticated`
  set; this is what tells them apart, and what the refusal above reads. A context built in-process without it is
  `None`, as before.

## 0.38.0

A minor that stops the service from storing something other than what it was sent. A `decimal` column refuses a number
it cannot hold exactly — on a write through every door, and as a filter value — where it stored and compared the
rounded number with a success. A `default` for a number or boolean column has to be a value of that type; such a
default is written into the column's definition unquoted, and text that was not a number reached the database as part
of the statement. A transaction stores a non-integer number as written rather than cut to about fifteen digits. A table
declared with the same column twice, and a column named `project_id` in any case, are refused by name. A view read
takes at most 1000 rows. `Npgsql` moves to 11.0.0. Breaking: writes, filters and defaults that were accepted and
changed in silence are now answered `400` or `409` — see the entries marked Breaking under Changed.

### Changed

- **Breaking: a `decimal` column refuses a number it cannot hold exactly.** A value of a `decimal` column keeps 28–29
  significant digits and at most 28 decimal places. A number with more was rounded and stored with a success —
  `{"amt": 1e-30}` answered `201` and stored `0` — so the row read back was not the row written. It is now refused:
  `400` naming the column, through every door that writes a row (`POST`/`PATCH /api/data`, the batch routes, a
  transaction, a CSV/JSON/NDJSON import — as that row's error —, OData and GraphQL). The answer is the one a value of the
  wrong type gets: `VALIDATION_ERROR`, "Field 'amt' holds decimal values; the value given cannot be read as one"
  (`TYPE_MISMATCH` among a transaction's `validationErrors`). How a number is spelled
  does not matter: `1e3`, `1000`, `1000.00`, `-0` and `0.10` are accepted as before, and a CSV cell may now use an
  exponent. Send a number with at most 28 decimal places and 28 significant digits; a value that needs more does not
  fit this column type and belongs in a `text` or `json` column.

  The same holds for a number a `decimal` column is compared with — `filter=`, a query or aggregate body, GraphQL
  `filter`, OData `$filter`, and the MCP tools: `amt:eq:1e-30` matched every row holding `0`, and is now refused with
  `400` naming the column. A number written as text is read without thousands separators: `amt:eq:1,5` matched the row
  holding `15` and is now refused; write `1.5` or `15`. An aggregate's `having` value with more digits than a decimal
  keeps is refused with `400` (`INVALID_ARGUMENT`). A view read (`GET /api/views/{name}/data`, MCP `read_view`) is
  unchanged: it compares the number as written and answers with the rows that hold it — none.

  `MorphDB.Client` sent a `float` or `double` of an `In`/`NotIn` list converted to a decimal — fifteen digits, and `0`
  for `1e-30`. It sends the number as it is, as it already did for a single value.

  A transaction (`POST /api/batch/transaction`) read a non-integer number as floating point and stored a `decimal` value
  cut to about fifteen digits — `0.1234567890123456789` as `0.123456789012346`. It now stores the number as written.

- **Breaking: a `default` for an `integer`, `biginteger`, `decimal` or `boolean` column has to be a value of that type**
  — `400` `INVALID_DEFAULT` otherwise, when a table is created or a column added. Such a default is written into the
  column's definition unquoted, and anything was accepted there: text that was not a number reached the database as part
  of the statement. A `decimal` default with more digits than a value of the column keeps is refused for the same reason
  as a write is.

- **Breaking: a view read takes at most 1000 rows.** `GET /api/views/{name}/data` answers `400`
  (`INVALID_ARGUMENT`) to a `take` above 1000; it had no maximum, while the table list stops at 1000. It is refused
  rather than cut, because a view is paged by the caller's own `skip`: with the page cut in silence, the rows between
  the cut and the next `skip` would never be read. Read further rows with `skip`. This reaches
  `MorphDB.Client`'s `ViewClient.QueryAsync` with a `PageSize` above 1000. The MCP tool `read_view` cuts the page to
  1000, as `query_records` does, and its `pageSize` says the size it used. Aggregates are unchanged: a maximum on the
  number of groups would silently drop groups from a call that asks for all of them. The in-process
  `IViewManager.QueryViewAsync` is unchanged.

- **`Npgsql` 10.0.3 → 11.0.0.** Npgsql 11 removed multiplexing and rejects the `Multiplexing` connection-string keyword
  outright (even `Multiplexing=false`), so `MorphConnectionFactory` no longer refuses it itself: a data source that shares one
  physical connection between callers cannot be built any more. The refusal of `No Reset On Close=true` is unchanged. A
  test now pins that the keyword is rejected, so a later Npgsql that brings multiplexing back fails it instead of silently
  letting one caller's security context be read by another caller's statement.

### Removed

- **Breaking (compile-time only): `IComputedColumnManager`, `AddComputedColumnRequest` and `ComputedColumnValidationResult`
  are gone from `MorphDB.Core`.** Nothing implemented the interface, nothing registered or called it, and no route or client
  method used the two types, so no call into MorphDB can have depended on them; only code that declared its own
  implementation of the interface, or used the types by itself, stops compiling. Computed, formula, lookup and rollup columns are
  declared through the schema API as before.

### Fixed

- **A table declared with the same column twice is refused as a name that is taken** — `409` `DUPLICATE_NAME`,
  "Column with name '…' already exists", the answer adding a column that already exists gets, and before any statement
  runs. It answered `400` `DDL_EXECUTION_FAILED` with the database's own message, which named the column by its physical
  name. **Breaking:** names that differ only by case are one name here too. `qty` and `QTY` in one request created a
  table with both, though adding `QTY` to a table that has `qty` was already refused. A table that already has such
  columns keeps them.

- **A value that is not of its column's type answers `400` on `PATCH /api/batch/data/{table}`**, with the column named.
  An update by filter converted its values without the check every other write has, and answered `500`. A write of such
  a value to a `unique` column, or as the key of an upsert, answered `500` too — the uniqueness check read the value
  before the type check's refusal was returned — and now answers the type check's `400`.

- **The MCP tools say why a filter value was refused.** A value that does not read as its column's type — `qty:eq:ten` —
  answered `An error occurred invoking 'query_records'`; `query_records` and `aggregate` now answer with the refusal the
  REST API gives, column and value named.

- **A webhook filter compares numbers exactly.** Two numbers that differ only past the digits a floating-point number
  keeps were taken for equal, so a delivery was sent for a row its filter did not name.

- **A static `default` and a formula's decimal literal are read the same on every server.** Both were read in the
  server's culture, so `1.5` was `15` where the decimal mark is a comma.

- **A column named `project_id` is refused as a reserved name** — `400` `RESERVED_NAME`, when a table is created with
  it and when a column is added, updated or renamed to it. Every table already keeps its project in a column of that
  name, so creating a table with it answered `409` `DUPLICATE_NAME`, "Column with name 'project_id' already exists",
  which a client could only read as its own duplicate or a conflict worth retrying. **Breaking:** the name is refused in
  any case. A table could be created with `Project_ID` — though adding that column to a table was already refused — and
  any other spelling of it in a filter or a write reached the system's column instead (`'…' is not a value of the
  column's type (uuid)`). A table that already has such a column keeps it.

- **A metadata read chosen as a deadlock victim is sent again instead of answering `500`.** Listing the tables
  (`GET /api/schema/tables`) was seen to fail with `40P01 deadlock detected` when a read of the metadata tables crossed
  another session's lock on them. The inserts already retried a victim; the reads did not. The table, column, index and
  relation reads of the metadata repository now retry a deadlock (`40P01`) or serialization failure (`40001`) a few times
  with a short jittered wait. A read made inside a unit of work is not retried: there the whole transaction was the
  victim, and the statement cannot run in it again.

- **The documentation of `MorphDB:Mcp:MaxPageSize` says what the setting bounds.** It also caps `read_view` pages and
  `aggregate` groups, and a value above 1000 does not reach `query_records`, which stops at 1000 as the REST table list
  does. (`read_view` stops there too from this release — see Changed.)

- **A many-to-many relation reports its junction table, and deleting the relation takes the table with it.** The relation
  made a junction table and returned it from `CreateRelationAsync` as `null`: no column held the table's id, so it read
  back without one too, and the delete had nothing to find — the junction table and its links stayed behind as a table
  nothing referred to. The relation now stores the id (`junction_table_id`, added by migration; null on a relation made
  before this, which keeps reading back without one and keeps its junction table when deleted), returns the table's id and
  name, and deleting it drops the junction table, describes it as deleted and logs that, in the same change as the relation's.

## 0.37.0

A minor that makes the OData door read what it is sent: a system option written without its `$` or in another case is the option it
names (before, it was taken for a custom option, ignored, and the request got every row with a `200`), a write that names
`expectedVersion` is refused instead of writing without its precondition, and the row entity-tag surface answers consistently. The
published image's log is no longer mostly noise (every line written twice, a line per health probe, a port-override warning, a missing
GSSAPI library, a Data Protection key-ring warning), and the `HotChocolate` packages move to 16.7.5 because the registry marked 16.7.3
deprecated for critical bugs. Breaking: an index row written before 0.2.1 is refused with an instruction to drop and recreate the
index, rather than read as if the physical name were the logical one (see the last entry under Changed).

### Fixed

- **The OData door no longer answers a system option it did not read with every row.** OData 4.01 (§5.1) has a service take
  a system option with or without its `$`, in any case; `top=0`, `filter=…` and `orderby=…` were treated as custom options
  and ignored, so a request that meant to narrow the answer got the whole table with a `200`. They are now the options they
  name (`top=0` is no rows); an unserved one written that way (`search=…`, `expand=…`) is refused like its `$` form; and a
  system option given twice is refused. A batch request reads the same names the same way.
- **An OData write that names `expectedVersion` is refused.** It is the REST doors' name for a precondition and no OData
  option, so it was read as a custom option and ignored: a `PATCH` or `DELETE` that carried it wrote without the
  precondition (the row was changed or removed whatever its version). The OData door takes the version as `If-Match` (the
  row's entity tag); the `400` says so.
- **Small inconsistencies in the row entity-tag surface.** `If-Match: "05"` (or `"005"`) matched a row at version 5: the tag
  is the version in plain decimal and is compared strongly, so another spelling of it now never matches (`412`). A stale
  `DELETE` said `expected 9, but the record has been changed since` where a stale `PATCH` said `expected 9, but current
  version is 5`; both now name the version the row is at. The refusal of `?expectedVersion=` on a REST route now says to send
  the row's entity tag in `If-Match`. A `POST /odata/$batch` response no longer carries an `ETag` header (it was the tag of the
  last item that ran; each item keeps its own `@odata.etag`).
- **The published image's log is no longer mostly noise.** Every line was written twice (a console sink in `appsettings.json` beside
  the one `Program.cs` adds — the file's `Serilog:WriteTo` is gone; add sinks of your own through configuration as before), the
  healthcheck's own `GET /health` was a line every few seconds (a probe that answers is now written below Information; one that
  fails, or any request that answers `5xx` or throws, keeps its `Error` line), and the image set both `ASPNETCORE_URLS` and the base
  image's `ASPNETCORE_HTTP_PORTS`, so every start warned `Overriding HTTP_PORTS '8080' … Binding to values defined by URLS instead`.
  The image now names its port by `ASPNETCORE_HTTP_PORTS=8080` only; change it with that setting. The healthcheck follows
  `ASPNETCORE_URLS` when it is set (it wins, as in ASP.NET Core) and `ASPNETCORE_HTTP_PORTS` otherwise. The image also sets
  `PGGSSENCMODE=disable`: it carries no GSSAPI library, and the driver printed `Cannot load library libgssapi_krb5.so.2` at every
  start for want of one (override the variable, or set `Gss Encryption Mode` in the connection string, in an image that adds it).
  A start no longer announces a Data Protection key ring the service never uses: nothing in MorphDB protects data with it (JWT bearer
  validates and never encrypts; there are no cookies, antiforgery or session affinity), so the key ring is held in memory and a start
  writes no key file under the user profile and no longer warns that the keys may not outlive the container.

### Changed

- The constitution's boundary clause no longer names what sits above MorphDB (an AI layer, an ontology, a form type): it says the
  meaning above the engine is carried by the layer above, which matches the line next to it, that MorphDB does not know what is
  built on it. The direction of the boundary is unchanged.
- `Microsoft.Extensions.Caching.StackExchangeRedis` and `Microsoft.AspNetCore.SignalR.Client` 11.0.0, and `Swashbuckle.AspNetCore` 11.0.0; each restores and builds on net10.0 (the first carries a `net10.0` target, the second a `netstandard2.0` one), so the libraries stay on net10.0. `MorphDB.Client` and `MorphDB.Npgsql` therefore declare these 11.0.0 versions as their minimum.
- `HotChocolate.AspNetCore` and `HotChocolate.Data` 16.7.5 (from 16.7.3, which the registry has since marked deprecated for critical bugs; the transitive `HotChocolate.*` packages follow). The GraphQL surface is unchanged; the full suite passes.
- **Breaking:** an index row written before 0.2.1 — its column entries carry no `logical_name` — is no longer read as if the
  physical name were the logical one. It is refused with a message that says to drop and recreate the index with 0.36.x and then
  upgrade. A database that never ran a version before 0.2.1 is unaffected.

## 0.36.0

A minor that closes a hole in 0.35.0 and earlier and makes the REST and MCP doors strict about what they are sent. A CHECK
that compares two columns (`hi >= lo`) was not enforced on a change that names only one of them, so `PATCH` `{ "hi": 3 }`
stored a row with `lo` 5 under that CHECK through every door; a change is now judged on the row it leaves behind. It adds
row-level optimistic concurrency on the wire (`ETag` / `If-Match`, with `MorphDB.Client` support) and a counter for audit
entries that were lost, makes the audit writer store a batch whole in one statement (under heavy read load the queue no
longer overflows), and fixes the client's webhook delivery paging. Breaking: every REST route now refuses a query
parameter it does not declare and a conditional header on a request that changes something with `400`, and an MCP tool
refuses an argument it does not declare — a caller that sent a stray parameter or a misspelled argument has to stop (see
the entries under Changed; the `0.35.x` client's `WebhookClient.GetDeliveriesAsync` was one — use the `0.36` client).

### Added

- **Row-level optimistic concurrency, on the wire.** A row of a versioned table has an entity tag — its `_version` as a
  strong tag (`"3"`). A single-row read (`GET /api/data/{table}/{id}`, `GET /odata/{set}({id})`) and the answer of a
  single-row update carry it as `ETag` (and OData as `@odata.etag`); the single-row `PATCH` and `DELETE` of both doors take
  it back as `If-Match` and write only if the row is still at that version — otherwise `412 PRECONDITION_FAILED` and
  nothing is written. The compare and the write are one statement, so two writers holding the same tag cannot both win.
  A weak or foreign tag never matches (RFC 9110 §13.1.1 compares `If-Match` strongly); `*` needs only that the row exists;
  several tags, or a version tag on a table that keeps no version, are `400`. A request without the header is unchanged.
  See "Optimistic concurrency" in `docs/API.md`.
- `MorphDB.Client`: `DataClient.UpdateAsync` / `DeleteAsync` overloads that take `long expectedVersion` (sent as
  `If-Match`), `MorphDBPreconditionFailedException` for the `412`, and `DataRecord.Version`.
- **Lost audit entries are counted.** The audit log is written from a bounded queue after the response, so an entry can be
  lost without any request failing. The `morphdb.audit.dropped` counter (meter `MorphDB`, scraped at `/metrics` as
  `morphdb_audit_dropped_total`) now adds
  one for each entry that was discarded because the queue overflowed (`reason=queue_overflow`), because a batch could not be
  written (`write_failed`), or because the service was shutting down (`service_stopped`). A value above zero means the log has
  a gap.

### Docs

- `docs/API.md` "Audit log" and the README no longer say every request "is recorded". They describe what the code does:
  an entry is queued, written in the background, and lost when the queue overflows, when a batch cannot be written, or when
  the process dies with entries waiting — the first two are counted.
- `docs/API.md` "Verifying a delivery": the four headers a webhook delivery carries, the signed text
  (`"{timestamp}.{body}"`, keyed with the secret's UTF-8 bytes), a receiver in Python and a worked example whose signature
  a test pins.

### Fixed

- `MorphDB.Client`: `WebhookClient.GetDeliveriesAsync(webhookId, page, pageSize)` sent `page` and `pageSize`, which the
  deliveries route does not take and used to ignore, so every page answered the first fifty deliveries. It now sends the
  `limit` and `offset` the route takes (`offset = (page - 1) * pageSize`) and refuses a page before the first or an empty page.
- **A batch of audit entries is stored whole or not at all, and the writer keeps up with more requests.** The writer inserted
  a project's queued entries one statement at a time, each committing by itself and each costing a round trip, so an entry the
  database refused left the entries before it stored while the lost-entry counter counted the whole batch, and under heavy
  read load the queue overflowed because the writer could not keep pace. The entries of one project's batch now go in a
  single `INSERT … SELECT FROM unnest(…)`: a refused entry stores none of the batch, `write_failed` counts exactly the entries
  that were not stored, and the batch costs one round trip and one execution instead of one hundred.
- Stopping the service while the audit writer was between two batches wrote the batch it had just finished a second time,
  so its entries were stored twice. The final flush now starts from an empty batch.
- The warning "Audit event queue is full, dropping oldest events" was never logged: a full queue discards its oldest entry
  and still accepts the write, so the check that raised the warning could not fail. The queue now reports each discarded
  entry, and the warning is logged at most once every ten seconds while it keeps happening.
- A project row left in the removed `Suspended` state (status 2) is now turned back into an active one when the server starts.
  The state was removed because it did nothing, but a row written while it existed kept the number, which matches no status
  today: the audit retention sweep selects active projects only, so such a project's audit history was never trimmed, and the
  API reported its status as a bare number. The rewrite is idempotent and touches no other status.
- A CHECK that compares two columns (`hi >= lo`) was not enforced on a change that names only one of them. The comparison
  read the column the request did not carry from the request alone, found nothing, and passed — so `PATCH` `{ "hi": 3 }`
  stored a row with `lo` 5 under that CHECK, through every door (REST update, upsert, seed, batch operations, update by
  filter, GraphQL, OData). A change is now judged on the row it leaves behind: the stored values under the ones the request
  names. Only a CHECK that reads a column the change names, and not all of its columns, costs a read of the stored row (one
  row by id or key; for an update by filter, the columns the CHECK reads of each matching row, streamed). A statement that
  would break the CHECK on any matching row is refused whole, before any row is touched.

### Changed

- **Breaking**: the data, batch, bulk, transaction and view routes refuse input they do not take. A query parameter a route
  does not declare is a `400 INVALID_ARGUMENT` naming it — as the reads already answered — and the conditional headers
  `If-Match`, `If-None-Match` and `If-Unmodified-Since` are refused on a request that changes something (`If-Match` is
  evaluated, not refused, by the single-row update and delete — see Added). Both used to be
  dropped without a word, so a write sent with `?expectedVersion=3` or `If-Match` went through with its precondition
  never checked. A caller that sends a stray parameter (a cache-buster, a retired option) has to stop. The OData writes
  are held to the same rules in their own terms: a system query option other than `$format` is refused on a `POST`, `PATCH`
  or `DELETE` (a `$filter` on a `DELETE` used to be ignored and the entity the key names was deleted), in a `$batch` item
  as on its own, and so are the conditional headers; a custom option (no `$`) is still the request's own.
- **Breaking**: the rest of the REST surface refuses input it does not take as well — the project, schema, secrets, security
  policy, webhook, hierarchy, aggregation, diagnostics and audit-log routes. A query parameter a route does not declare is a
  `400 INVALID_ARGUMENT` naming it and listing the ones it takes (reads too), and the three conditional headers are refused on
  a request that changes something: no route outside the single-row update and delete evaluates them, so they used to be
  ignored and the write went through. The routing table is checked, so a route added later is held without being listed.
- **The MCP door refuses an argument a tool does not declare.** A tool call carrying one — a model's usual mistake is a
  name, `filters` for `filter` — used to be answered as if the argument had not been sent, so the misspelled narrowing was
  dropped and every row the caller may see came back. It is now the tool's error (`isError`), naming the argument and
  listing the ones the tool takes, and no rows are returned.
- Dependencies: the OpenTelemetry ASP.NET Core and HTTP client instrumentation packages move to 1.20.2 (patch; the
  rest of the family stays on 1.20.1, which is its latest). `ModelContextProtocol.AspNetCore` moves to 2.4.0 and `Polly` to 8.9.1.

## 0.35.0

A minor that closes two security holes in 0.34.0 and earlier and adds a read-only MCP door. On a service that enforces
credentials, any issued secret or person's token could register a webhook pointed at an address it chose — the service then
sent signed row data there and showed the receiver's response in the delivery history — and the OpenAPI document and the
Swagger UI answered without a secret. Webhooks are now managed by the master secret alone, checked against an optional
host allow-list, and a delivery follows no redirect; the API documents sit behind authentication like every other route.
It also fixes writes that failed or answered the wrong thing: a person's token could not write to a table with audit
fields on, an upsert sent a row's `_version` back to 1, and a schema change that failed halfway left objects nothing
described. Breaking: webhook management is master-only, and the columns that record a person (`_created_by`,
`_updated_by`, `_deleted_by`, `_owner_id`) are `text`, not `uuid` — a table made before keeps `uuid` until each column is
retyped (see the entry under Changed and `docs/SYSTEM_COLUMNS.md`).

### Added

- **A service that enforces no credential says so as it starts.** With no `Security__MasterSecret` injected the service
  has always answered every caller that can reach it; it now logs one warning at start-up saying so, so an open service
  nobody meant to leave open shows in the first lines of its log.
- **A read-only MCP door.** A service can answer Model Context Protocol clients with seven
  tools — `describe_tables`, `describe_table`, `query_records`, `get_record`, `aggregate`, `describe_views` and `read_view` — and nothing that writes. It runs inside the service,
  behind its own credential check, project scoping and row-level security (a person's token sees what that person sees
  over REST), is off unless `MorphDB__Mcp__Enabled` is set, and the service refuses to start with it on while no master
  secret is injected. The row-list rules (filters, ordering, search, paging) moved into one place that the REST list and
  the tool both use, and so do the view-data rules (select, filter, ordering) for `read_view`, which reads a view through the row-level
  rules of the tables it reads and says when a materialized view was last refreshed. See `docs/API.md`.

- **OData `$filter` reads `and`, `or`, `not`, parentheses and `in`.** The filter was one comparison or one function:
  `qty ge 2 and qty le 3`, `a eq 1 or b eq 2`, `(a eq 1 or a eq 2) and b eq 3` and `a in (1, 2)` were refused with
  `400`, and they are what Excel and Power BI send. `not` governs comparisons, `in` lists and groups of them (`not
  contains(…)` is refused), `eq null` / `ne null` ask for an empty / a non-empty column, and a quote inside a text is
  doubled (`'O''Brien'`). A filter outside the language is still refused, now with a message that lists what is read.
  The supported language is written in `docs/API.md`.

### Fixed

- **A webhook can no longer be registered by any caller, pointed at any address, or redirected.** `/api/webhooks` required
  no particular secret, so on a service that enforced credentials any issued secret or person's token could make the
  service send signed row data to an address it chose, with headers it chose, and read the receiver's response back from the
  delivery history. Now (1) **only the master secret** manages webhooks while credentials are enforced — registering,
  changing, deleting, regenerating a secret, and reading webhooks, deliveries and the dead-letter queue (`403`); (2) the
  `url` must be an absolute `http` or `https` URL without credentials (`400 INVALID_WEBHOOK_URL`); (3) `Webhooks__AllowedHosts__<n>`
  may name the hosts a deployment delivers to, checked at registration and again at delivery (unset allows any host, as
  before); (4) a delivery does not follow redirects. A client that managed webhooks with an issued secret must use the
  master secret.

- **The OpenAPI document and the Swagger UI no longer answer without a secret on a service that enforces one.** They were
  registered ahead of the authentication step, so `/swagger/...` was served to anyone while `/health` and `/metrics` were
  documented as the only unauthenticated routes. They now follow authentication like every other route; a service with no
  master secret serves them as before. A browser cannot send the header, so open the document with a client that does.
- **A service that enforces a secret no longer logs that it serves every caller.** A second, unconditional start-up warning
  ("serves every endpoint to any caller that can reach it") was written even when a master secret was injected; the one
  warning for a service that really enforces nothing is unchanged.

- **A batch item the caller can act on keeps its message instead of reading as a fault of the service.** The per-item failure text of `POST /api/batch/data` and of a seed
  listed the kinds of failure it would show and replaced everything else with `An unexpected error occurred`, so a row-level
  policy that refused an upsert, a conflict or a missing project read as a fault of the service. The item now takes the same
  classification every other door uses: whatever answers `4xx` there keeps its message here; what answers `5xx` is still replaced.
- **An upsert that lands on an existing row moves its `_version` on instead of sending it back to 1.** The four upserts
  (`PUT /api/batch/data/{table}`, an `UPSERT` operation in `POST /api/batch/data`, a seed that finds its key, and the GraphQL
  `upsertRecord`) copied the `_version` an insert would give, so a row read at version 3 stood at version 1 afterwards and a
  version compared against before the upsert could match a different state. They now raise it by one, as `PATCH` does.
- **An update by filter (`PATCH /api/batch/data/{table}`) now applies the system columns a single update applies.** The rows it
  changed kept their old `_updated_at` and `_version` (and `_updated_by`), so a reader comparing against them saw no change.
  The statement now sets `_updated_at` to the time of the update, raises `_version` by one and, with audit fields on, sets
  `_updated_by` to the caller.
- **An upsert that finds its row no longer moves it to the end of its siblings.** On a hierarchical table an upsert numbered the
  row as if it were new (`_sort_order` = the next position under its parent) and then wrote that over the row it matched, so
  every upsert sent its row to the end of the line. A position the request names is still written; one it does not is left alone.
- **An upsert by another person no longer takes over the row it lands on.** On a table with ownership on, an upsert that matched
  an existing row copied the caller's id into `_owner_id`, so whoever upserted became the row's owner — and every row-level
  policy that reads the owner followed. The owner is given when the row is created and an upsert leaves it alone (a seed and
  the GraphQL `upsertRecord` reach the same statement).
- **A person's token can write to a table with audit fields on.** The subject of a token reached `_created_by` and `_updated_by`
  as text, which PostgreSQL refuses for a uuid column, so every insert or update by such a caller answered `400` with a type
  error that named no column. The id is now read as the uuid it is; one that is not a uuid is refused by naming the field.
- **An update by filter now checks the change against the table's CHECK constraints.** `PATCH /api/batch/data/{table}` ran
  its own statement past the write pipeline, so a value that breaks a column's `check` (`qty` set to `-1` under `qty >= 0`)
  was written to every row the filter matched, while every other door refused it. The change is now checked before any row
  is touched and refused the same way. Required, unique and reference constraints were already kept by the database.
- **A `$batch` request carrying a member the service does not understand is refused instead of run without it.** A JSON batch
  request with an `if` condition (OData JSON Format 4.01 §19.1) used to run unconditionally, because the member was dropped
  while reading the body — a `DELETE` meant to run only when an earlier request failed ran regardless. Such a batch is now
  refused with `400` before any request runs, and the message names the request and the member (`if` says that conditional
  requests in a batch are not supported). The same goes for any other member that is not a request member of the format, such
  as a misspelt `dependOn`; instance annotations (names holding `@`) are still accepted.
- **A view whose join condition or column expression names something the view does not read is refused with `400
  INVALID_EXPRESSION` instead of an opaque `500`.** Creating or changing a view with a column no table has, a
  syntax error or operands an operator does not take, or a filter value that is not of its column's type, used to surface PostgreSQL's error as `500`. The answer now
  names the kind of refusal — never the database's own text, which can carry a physical name — and a refused change leaves
  the view as it was. A negative `limit` is refused too (it used to create a view that failed every read).
- **An index `where` written in the table's own column names now works, and one PostgreSQL cannot accept is refused with `400
  INVALID_EXPRESSION`.** The predicate was passed to the database as written, so the documented form (`age >= 0`) named a
  column the stored table does not have and every such request ended in `500`. Column names are now translated to the stored
  names the way a view expression or a policy is, so a partial index (including a partial unique one) applies its predicate;
  an unknown column or function, a volatile function or a value of the wrong type answers `400` naming the kind of refusal.

- **A `check` is held to the declaration gate the docs promise on every path.** The docs say a check is accepted only when the
  evaluator can enforce it, but the gate read the expression's shape only: a table or column could be declared with a `check`
  on a field the table does not have, which the evaluator skips — a constraint that constrains nothing, silently — and changing
  a column's `check` was not gated at all (`qty >>> 0` was accepted). Creating a table, adding a column and changing a column
  now refuse an expression outside the grammar or one that reads a field the table does not have, with `400 INVALID_ARGUMENT`
  naming the field; a blank expression still clears the check.

- **A data error raised while a request is answered is a `400 DATA_EXCEPTION`, not a `500`.** A formula column or a view
  expression that divides by zero for a row (or a number out of range) failed the read that met it with `500 INTERNAL_ERROR` —
  a fault the caller cannot tell from the service failing, and one that made the whole table or view unreadable. The answer
  now says it is a data error and names the kind (never the database's text); REST and GraphQL classify it the same way. A
  read still fails as a whole when one row cannot be computed — isolating the row is a separate question.

- **A table-qualified quoted identifier in a view expression, join condition, index predicate or policy is read like the same name
  unquoted.** `orders."createdAt"`, `"orders".createdAt` and `"orders"."createdAt"` named no column: the name rewriter read the
  table and the quoted part as two separate names — although a bare `"createdAt"` and `createdAt` already resolved alike —
  so PostgreSQL then failed on the untranslated table qualifier. A camelCase column, which PostgreSQL needs quoted, could not
  be written the way a PostgreSQL user writes it once a second table was involved.

- **Creating a table no longer fails with `500` when PostgreSQL picks one of its metadata inserts as a deadlock victim.** The
  physical table is created first and its metadata rows are inserted afterwards as separate statements; under load one of those
  inserts was occasionally cancelled as a deadlock victim (`40P01`) and the request ended in `500`, leaving a physical table with
  no metadata. A deadlock victim's statement changes nothing, so it is now sent again (a few times, with a short wait) — the
  retry PostgreSQL documents for it. Other failures are thrown as before.

- **A schema change that fails halfway no longer leaves a table, column, index or foreign key that nothing describes — or
  a description of one that is gone.** Creating a table, adding a column, creating an index and creating a relation (with the
  junction table of a many-to-many one) built the physical object first and wrote its description afterwards, as separate
  commits. A failure in between — a deadlock victim, a failing change log — left the object in the database with nothing
  describing it, and the same request then failed because the name was already there; a process that died in between left it
  for good. Deleting a table, column, index or relation dropped the physical object first the same way, so a failure after it
  left a description of something that no longer existed, and every read that met it ended in `500`; changing a column's type,
  renaming a column and renaming a table were several commits too, and one that failed after the first left the column
  changed with its description not; creating, redefining and deleting a view (plain or materialized) did the same with the
  view itself. Each of these changes is now one transaction — the physical statements, the description, the version it moves the table to and the change-log entry —
  so it happens whole or not at all, and a deadlock victim runs the whole change again.

- **Two requests that saw the same schema version are no longer both applied.** Updating a table or a column and renaming a
  column checked the `version` the caller sent before taking the table's schema lock (an update took none at all), so two
  requests carrying the same version both passed, and the second was applied on top of the first — a rename could
  overwrite another, and a second column rename ended in `500` because the physical name it meant to change was gone. The
  version is now checked while holding the lock: the request that gets it second finds the version moved and is refused
  with `409`. Adding a column still checks before the lock, as two columns added at the same moment are both wanted.

- **A name that is taken is answered as `409 DUPLICATE_NAME`, whoever took it and however recently.** Creating an index under a
  name the table already has ended in `500`, and so did a second relation on a column that already carried an enforced one
  (PostgreSQL's refusal of a physical name, which is not part of the contract; the relation is now refused with
  `DDL_EXECUTION_FAILED` and a message about the column). A request that overlapped its own first attempt — a client that
  retried after a timeout — met the first attempt's physical object and was answered with the database's message
  (`DDL_EXECUTION_FAILED`, naming a physical table or column): adding a column, creating a table and creating an index now
  take the lock for the table (a table being created, for its name) and check the name under it, so the second request is
  told the name is taken. Creating a view, renaming a view to another view's name and renaming a table to a name a creation is
  taking at that moment were answered with the database's uniqueness error (`500`) and are now the same `409`.

### Changed

- **The columns that record a person are text.** `_created_by`, `_updated_by`, `_deleted_by` and `_owner_id` held a `uuid`, so a
  person's token whose subject was not a UUID — an e-mail address, a number, `provider|id` — could not write to a table with
  audit fields or ownership, and a policy comparing `_owner_id` with `{{user_id}}` could not work for it. New tables make them
  `text`, holding the subject as the token names it (breaking: GraphQL and the column listing report them as text, not UUID).
  A table made before keeps its `uuid` columns until each is retyped with `PATCH /api/schema/tables/{table}/columns/{column}`
  and `{ "type": "text" }` — the one change a system column takes, which keeps the ids already recorded; a policy that reads
  the column must be dropped and written again around it. See `docs/SYSTEM_COLUMNS.md`.

- **`IMetadataRepository`, `IViewMetadataRepository` and `IChangeLogger` take an optional transaction.** The repositories'
  write methods and `IChangeLogger.LogChangeAsync` (and its view helpers) gain an optional `NpgsqlTransaction? transaction`
  parameter that comes before the cancellation token, and `IMetadataRepository` gains `InvalidateCache()`, which a caller
  that passed a transaction calls once it has committed. A custom implementation of any of them must follow; a call that
  passed the cancellation token by position now names it (`cancellationToken: token`).
- **An upsert changes the row it finds only in what the request names and in the system columns a write sets.** The statement used
  to list the columns an insert carries that an existing row must keep (its id, its creator and owner, the next position) and copy
  every other one, so each new kind of value an insert is given needed someone to remember to list it — and four of them were
  found missing. It now lists what is updated (the request's own columns, `_updated_at`, `_updated_by`, `_version`, `_row_state`,
  `_row_errors`), so a value made up for a row that does not exist yet cannot reach one that does. No behaviour changes for the
  four upsert doors; `DmlBuilder.BuildUpsert`'s last parameter is now `updateColumnNames` (the columns an existing row is updated in)
  in place of `insertOnlyColumnNames`, and a caller of that method must follow.
- `Polly` 8.9.0, `HotChocolate` 16.7.3, `StackExchange.Redis` 3.4.31 and `ModelContextProtocol.AspNetCore` 2.3.1.

## 0.34.0

A minor that fixes defects in 0.33.0 and earlier where a read answered the wrong thing with a `200` or failed with
`500`: a filter's value was read one way on a row list and another on an aggregate or a view, a condition that could
not be read was dropped — a count of every row — and an OData request naming an option the service does not answer
was served without it. Breaking, as a refusal where there was an answer: a row list and a view read refuse a query
parameter they do not have (it narrowed nothing), and OData refuses the system options it does not serve, a negative
`$skip` or `$top`, and an `$orderby` direction it cannot read. A view that names no columns now reads by its table's
column names. No change to what a read answers for a request it understood.

### Fixed

- **A filter's value is read as the type of its column on every read.** 0.33.0 did it for a row list, a query
  body, GraphQL `records`, OData and the conditions of `exists`; the aggregate filter (over REST and GraphQL) and a
  view read still read it their own way. A text column filtered by a value shaped like a date failed through GraphQL
  `aggregate`, a number written as text (`"1"`) against an integer column and a number against a text column failed
  with `500` through REST `aggregate`, and a value that is not its column's type (`qty:eq:ten`) was a `500` through
  an aggregate and a view read, and an error without a cause through GraphQL. They now read the value the way a row
  list does, and a value that is not the column's type is refused with `400` naming the column.
- **A virtual column is compared as the type it was declared with.** The value of a filter on a formula, lookup or
  rollup column was read from its shape, so a text formula or lookup column holding a code shaped like a number, an id
  or a date (`12345`, `2026-10-25`) failed with `500` on every read that filters by it — the failure 0.33.0 fixed for
  stored columns. A formula is read as its `returnType`, a lookup or rollup as its declared `type`.
- **A condition that cannot be read is refused rather than dropped.** GraphQL `aggregate` ignored the list of an
  `in` or `notin` filter — it counted every row — and a comparison with no value (`gt`, `gte`, `lt`, `lte`, `like`,
  `contains`, …) in a query body or an aggregate filter was dropped the same way. A list operator given no list, a
  list holding a `null`, and a comparison with no value are now answered with `400`.
- **OData refuses a system query option it does not serve, and reads `$top` as written.** `$search`, `$apply`,
  `$expand` and any other `$` option the service does not answer were ignored — a narrowing option answered with every
  row and a `200`. They are now `400 INVALID_ARGUMENT` naming the option (one entity read takes `$select` and
  `$format`; custom options and `@` aliases are left alone). A negative `$skip` or `$top`, a `$count` that is not
  `true` or `false` and a `$format` other than `json` are refused too, in a `$batch` item as on its own — an item's
  `$top=abc` was read as no `$top`. `$top=0` is no rows (it answered a page of 100), and a `$top` larger than a page
  carries is paged with `@odata.nextLink` instead of cut at the page limit without a word.
- **A view that names no columns reads the base table by its own names.** `POST /api/views` with no `columns` was
  created (`201`) as `SELECT *`, so the view's rows carried the table's physical names (`col_e9af1e674b83`) and a
  filter on a column's own name was a `500` from the database. The view now selects every column of its base table
  by name, with its type, and `_id`, `_created_at` and `_updated_at`; a view over a join names the joined columns
  explicitly. A view created before this keeps the columns it was created with.
- **A view's column that is taken from a table reports that column's type.** A view column that named no type was
  recorded as `Text` whatever it selected, so an integer column read through a view was reported as text; it takes
  the type of its source (a column of the base table or of a joined one, or `_id`, `_created_at`, `_updated_at`).
  A type the request states is kept.
- **A row list and a view read refuse a query parameter they do not have.** A parameter spelled `fliter` or `filters`
  narrowed nothing, so the list answered every row with a `200` — a query body already refused a member it does not
  know. Both now answer `400 INVALID_ARGUMENT` naming the parameter and listing the ones they take. A view read with a
  negative `skip` or `take` was a `500`; it is `400` too. (Breaking for a caller that sends a parameter these reads
  never used.)
- **OData `$orderby` refuses a direction it cannot read.** `code sideways` was read as `code asc`; only `asc` and `desc`
  are directions.
- **A GraphQL error the server cannot explain is logged with its exception.** The client is told only
  "Unexpected Execution Error", and nothing was written on the server; the request's own line said `200`.

## 0.33.0

A minor that fixes a defect in 0.32.0 and earlier: a text column filtered by a value shaped like a number,
an id, a boolean or a date failed with `500`. One addition: an audit entry names who acted for its actor.
No breaking change; the .NET client now sends a string filter value quoted, which every server reads as
text.

### Added

- **An audit entry names who acted for its actor.** A request made with a token obtained by exchange —
  a service acting for a person — carries the token's `act` claim (RFC 8693): the entry keeps the person
  as `actorId` and the service (the outermost `act`'s `sub`) as the new `actedBy`, on the audit log
  endpoints and the .NET client's `AuditLogEntry.ActedBy`. Each project's audit table gains the column
  on the next start; existing entries have none.

### Fixed

- A secret confined to a project that sent no `X-Project-Id` was refused with `403` "This secret is
  confined to a different project." — for its own project's path (`/api/projects/{id}`), for listing
  projects, and on every project-scoped route. A confined secret that names no project now addresses
  the one it is confined to; naming another project, in the header or the path, is still `403`.
- **A filter value is read as the type of the column it compares with.** A REST filter's value used to take
  its type from its text, so a text column filtered by a value shaped like a number, an id, a boolean or a
  date (`code:eq:12345`, a 32-digit hex key, `true`, `2026-10-25`) was compared with that number or id, and
  the read failed with `500`. The value now means what its column says: text against a text column, the
  number against an integer one; `in` and `notin` lists alike. Text that does not read as the column's type
  (`score:eq:ten`) is refused with `400` naming the column. The .NET client quotes a string value, so a
  text value is text to a server before this one too.

## 0.32.0

A minor with one new filter operator: `notexists`, the negation of `exists` — the rows with no related
row the conditions keep, or with no related row at all. No breaking change; a client that does not send
it behaves as with 0.31.x.

### Added

- **`notexists` — the rows with no related row.** The negation of `exists` (OData's `not any()`, SQL's
  `NOT EXISTS`): it takes the same related-rows value and keeps the rows with no row of the related table
  that holds their value and meets the conditions; with no conditions, the rows with no related row at all.
  Every read that takes `exists` takes it — a row list (`filter=order_no:notexists:{…}`), a query body, an
  aggregate filter, a GraphQL `records` filter — and the .NET client sends it as `FilterOperator.NotExists`.
  It is refused where `exists` is: as a write's filter, nested inside either operator, and on a derived
  related column.

## 0.31.0

A minor that lets a request act as a person. Given an issuer it trusts (`Security__Tokens__Issuer`,
`__Audience`, beside a master secret), the service accepts people's access tokens as well as secrets,
checks them against the issuer and runs each request under row-level security as the person it names —
`sub`, the role claim and every claim fill the policy placeholders; a token never bypasses row-level
security. The .NET client reports a table's relations. A deployment that sets no issuer behaves as
0.30.x.

### Added

- **People's access tokens.** With `Security__Tokens__Issuer` and `Security__Tokens__Audience` set (and a
  master secret injected), a bearer value that parses as a JSON Web Token is checked against the issuer's
  published keys, issuer, audience and lifetime, and the request runs under row-level security as the
  person it names: `sub` fills `{{user_id}}`, the role claim (`Security__Tokens__RoleClaim`, default
  `role`) fills `{{role}}`, and each top-level claim fills `{{claims.x}}`. A request acting for a person
  no longer has to borrow a shared secret's identity. A token that fails a check is refused rather than
  read as anonymous, a token claiming `master` or `service` is refused, and an issuer without a master
  secret or an audience stops start-up.

- **The .NET client reports a table's relations**: `TableInfo.Relations`, each `RelationInfo` with the
  ids of its two tables and columns (`SourceTableId`, `SourceColumnId`, `TargetTableId`,
  `TargetColumnId`). The service has always returned them with the table; the client dropped them, so a
  caller could not find what refers to a table without going to HTTP.

### Changed

- A request with no credential while enforcement is on is told to send a secret or a token
  (`This request presented no credential.`).
- `MorphDB.Npgsql` no longer depends on `System.IdentityModel.Tokens.Jwt`, which nothing in it used.

## 0.30.0

A minor that adds a filter for related rows and gives the .NET client every documented route. `exists`
keeps the rows that have a related row meeting conditions — the orders with a line over four. The client
presents a secret and reaches security policies, hierarchies, the audit log, schema history and bulk jobs.
Batch inserts send their rows together. Breaking: a view read takes repeated `filter` parameters (it split
one on `" AND "` and dropped what it could not read), a bulk update needs a filter, `POST /api/schema/batch`
and an operation's `filter` in `POST /api/batch/data` are removed, and the client's unused retry options are
gone. Fixed: a view read's `in` list and value types, the client's `DateOnly` filter values and its validation
reasons, and the request log's status for handled errors.

### Added

- **A filter can ask for a related row: the `exists` operator.** `column:exists:{"table", "column",
  "filter"}` keeps the rows for which a row of another table holds their value of `column` and meets the
  related conditions — the orders with a line over four (`order_no:exists:{"table":"lines","column":
  "order_no","filter":["qty:gt:4"]}`), as OData's `any()` and PostgREST's embedded filters ask. A row list,
  a query body, an aggregate and a GraphQL `records` filter take it; a soft-deleted related row does not
  count and the related table's row-level security applies. It is refused as a write's filter, nested, and
  on a derived related column. The .NET client sends it as `FilterOperator.Exists` with a `RelatedRows`.

- **The .NET client presents a secret.** `MorphDBClientOptions.Secret` is sent as
  `Authorization: Bearer <secret>` on every call and on the real-time connection. The client had no way
  to send one, so against a service started with a master secret every call from a client built on a base
  URL was refused, and the real-time connection could not be opened through it at all.
- **The .NET client manages security policies and secrets**: `client.Security` — `GetPoliciesAsync`,
  `CreatePolicyAsync`, `UpdatePolicyAsync`, `DeletePolicyAsync`, and (with the master secret)
  `IssueSecretAsync`, `GetSecretsAsync`, `RevokeSecretAsync`.
- **The .NET client walks hierarchies**: `client.Hierarchy` — `GetAncestorsAsync`, `GetDescendantsAsync`,
  `GetSubtreeAsync`, `GetPathAsync`, `GetSiblingsAsync` (with `parentColumn`, `maxDepth`, `includeSelf` and
  `orderBy` where the route takes them), `WouldCreateCycleAsync` and `DetectCyclesAsync`.
- **The .NET client reads the audit log and schema history**: `client.Audit` — `QueryLogsAsync` (every
  filter the route takes), `GetLogAsync`, `GetStatsAsync` — and `Schema.GetTableHistoryAsync`,
  `Schema.GetChangelogAsync`.
- **The .NET client renames tables, changes views and reads bulk jobs**: `Schema.UpdateTableAsync`,
  `Views.UpdateAsync`, `Views.GetStalenessAsync`, `Bulk.ListImportJobsAsync`, `Bulk.ListExportJobsAsync`
  and `Bulk.GetJobProgressAsync`. Every documented route is now reachable from the client.
- **The audit log filter takes `category` and `minSeverity` by name** (`?category=data`), the names every
  entry carries; it took only their numbers, so a filter written from what an entry says was a `400`. The
  numbers are still read. The audit routes are now in the API reference.

### Changed

- **Batch inserts send their rows together** — `POST /api/batch/data/{table}/insert`, GraphQL
  `createRecords` and `IMorphDataService.InsertBatchAsync`. Each row still runs the whole write pipeline;
  neighbouring rows that write the same columns then share one `INSERT … VALUES (…), (…) RETURNING`
  statement, and the statements share one round trip. Row-level security checks, row triggers, defaults
  and the returned rows are as before. 5,000 rows of three columns: about 1.1 s → 0.17 s on a local
  server; of eight columns over HTTP, another quarter less. A step that reads stored rows (a uniqueness or
  reference check, a hierarchy's next sort order) first sends the rows queued before it, so a row may
  still reference, or collide with, an earlier row of the same batch exactly as it would one by one.
- **A batch insert names the row it refuses.** A row that fails validation is reported by its position in
  the request, as ASP.NET Core names a collection item's field — `[2].email` in the message and as the key
  under `details` — where the error used to say only which table. A row the database refuses is named the
  same way; when it was sent in one statement with its neighbours, the error names that range
  (`[0]–[499]`), since PostgreSQL refuses the statement as a whole. A refusal by a security policy names no
  row, as before.
- **For embedders** (breaking for implementations of these interfaces): `IWritePipeline.InsertBatchAsync`
  and `IWriteExecutor.ExecuteInsertBatchAsync(contexts, firstIndex)` are new members. A custom `IValidator` or `ITransformer`
  keeps working unchanged; it may implement `ReadsStoredRows` returning `false` when it reads nothing from
  the database, which lets a batch keep queueing past it (the default, `true`, is always correct).
- **A bulk update needs a filter** (breaking), as a bulk delete always has: `PATCH /api/batch/data/{table}`
  with no condition is refused with `400` (`FILTER_REQUIRED`), and `client.Batch.UpdateManyAsync` with no
  filter throws `ArgumentException` before sending. It used to rewrite every row of the table. To change
  every row on purpose, name a condition every row meets (`_id:isnotnull`).
- **A view read takes the table read's filter language** (breaking): `GET /api/views/{name}/data` reads one
  condition per repeated `filter` parameter — `?filter=age:gte:30&filter=score:lt:80` — where it split a
  single parameter on `" AND "`. To migrate, send each condition as its own `filter` parameter; the .NET
  client's `client.Views.QueryAsync` already does. A malformed condition, an operator the view cannot
  answer, or a column the view does not have is refused with `400` (`INVALID_FILTER`); the view endpoint
  used to drop a condition it could not read and answer for every row. `in`/`notin` take a JSON array, and
  `contains`, `startswith` and `endswith` ignore case and match their value literally, as on a table read.

### Fixed

- **.NET client: an operator the client does not map is refused rather than sent as `eq`.** The
  mapping fell back to equality for any operator it did not list — another question than the caller asked.

- **A view read's filter values are bound as values.** A list (`in`) reached the database as the text
  `System.Object[]`, and an unknown operator was read as equality. Values are now sent as parameters the
  database reads as the compared column's type, and a number in a view's stored filter is written in the
  invariant culture (`1.5`, not `1,5`) wherever the service runs.

- **.NET client: a `DateOnly` or `TimeOnly` filter value is sent as an ISO day and a time-of-day span.** A
  row query wrote it in the query string with the invariant culture's short form (`10/21/2026`), which the
  server does not read as a date; it is now written as a request body writes it (`2026-10-21`, `08:30:00`),
  in a list too.
- **`MorphDBValidationException.Errors` carries the server's reasons by field.** The client never read the
  error envelope's `details`, so `Errors` was always empty and a field's reason — or the refused row of a
  batch insert (`[2].email`) — could be read only out of the message.
- **The request log records the status the client received.** It sat inside the exception handler, so
  every error answered with a 4xx (a validation failure, a missing table, a refused secret) was logged as
  `responded 500` at Error level with its stack — client mistakes counted as server failures. A 4xx is now
  logged with its status at Information level; the exception handler still logs every 5xx.
- **The .NET client's real-time connection uses the project set by `SetProjectId`.** It sent the project
  the options held when the client was built, so a client scoped after construction subscribed under no
  project (or the old one) while its REST calls went to the new one. A connection already open keeps the
  project it opened with.

### Removed

- **`POST /api/schema/batch` is removed** (breaking), with `ISchemaManager.ExecuteBatchDdlAsync` and its models for
  embedders. It never did what it said: its operations ran one after another, each committing on its own,
  so a failure left the earlier ones applied — while the reference said the batch is not applied — and an
  added column always failed its version check (`409`, "Expected 0"). Its operations named columns,
  indexes and relations by id where every other schema route takes names. Send each change to its own
  route: `POST /api/schema/tables/{name}/columns`, `PATCH`/`DELETE …/columns/{column}`,
  `POST …/indexes`, `DELETE /api/schema/indexes/{id}`, `POST`/`DELETE /api/schema/relations`.
- **`filter` on an operation of `POST /api/batch/data`** (breaking for a body that sends it). Nothing read
  it — an `UPDATE` or `DELETE` operation acts on its `id` — so a body that sent one is now refused with
  `400` as any unknown field is, rather than ignoring the condition. Use the bulk routes to act on a filter.
- **`MorphDBClientOptions.RetryCount` and `RetryDelay`** (breaking). Nothing read them — the client never
  retried. Delete them from your options; to retry, pass an `HttpClient` with a retry handler to
  `new MorphDBClient(httpClient, options)`.

## 0.29.0

A minor that fixes three wrong answers and fills gaps in the .NET client. A query body's nested filter
group kept no parentheses, so `a AND (b OR c)` matched rows `a` excludes; a seed counted every record as
inserted; and the client's `Data.UpsertAsync` sent a request no route answers. An upsert that creates its
row now answers `201`. `in` and `notin` filters arrive, and the client gains indexes, bulk update, delete
and seed, and filter trees. Embedders of `MorphDB.Core` read `UpsertAsync` as an `UpsertResult`.

### Fixed

- **A group nested in a query body's filter keeps its parentheses.** `POST /api/data/{table}/query` wrote a
  nested group's conditions flat, so `a AND (b OR c)` ran as `a AND b OR c` and matched rows the outer
  condition excludes. Groups now nest at any depth.
- **A seed reports what it did.** `POST /api/batch/data/{table}/seed` counted every record as inserted;
  `updated` is now the records that matched an existing row by their key columns.
- **The .NET client's `Data.UpsertAsync` reaches the upsert route.** It sent `PUT /api/data/{table}`,
  which no route answers, so every call failed. It now takes the key columns to match on and sends
  `PUT /api/batch/data/{table}`: `Data.UpsertAsync(table, data, keyColumns)`.

- **A query-body filter node without `$type`, or with a kind the server does not know, is refused with
  `400`** naming what to write (`"condition"` or `"group"`). It used to fail as a `500`: the serializer
  could not make the abstract node it was asked for.

### Changed

- **An upsert that creates its row answers `201 Created`** (with the record's location); one that updates
  the row its key matched answers `200`, as before. `IMorphDataService.UpsertAsync` returns an
  `UpsertResult` — the record and whether it was inserted — for embedders of `MorphDB.Core`.

- Dependencies: OpenTelemetry 1.20.1 (Prometheus exporter 1.20.1-beta.1), HotChocolate 16.6.9, StackExchange.Redis 3.4.5, Swashbuckle.AspNetCore 10.3.1.
- **The service keeps each connection's most used statements prepared** (`Max Auto Prepare=20`), so a
  read run again is not planned again. The pool's reset on return keeps prepared statements, and the
  security context is still written on every open. Under load, beside PostgREST on the same machine, a
  one-row read serves about a tenth more requests and a short list about a fifth more.
- **A prepared statement is forgotten when a table definition changes.** It is planned against the
  table's columns as they were, and PostgreSQL refuses to run one whose result changed shape; the pool
  now forgets its statements whenever the definition cache is cleared — a schema change made here, a
  notification of one made elsewhere, the listener starting or stopping — so the next read is prepared
  against the table as it is. `MetadataCache.Cleared` is the event.

### Added

- **The .NET client reaches more of the service**: `Schema.CreateIndexAsync(table, CreateIndexRequest)` and
  `Schema.DeleteIndexAsync(id)`, with `TableInfo.Indexes` reporting a table's indexes (columns named
  logically, as for relations); `Batch.UpdateManyAsync` and `Batch.DeleteManyAsync` over filters (a delete
  names at least one, as the service requires); and `Batch.SeedAsync` with `SeedResult`. The routes were
  already served; the client had no method for them.
- **The .NET client sends filter trees: `QueryRequest.Where`** takes conditions combined by
  `FilterGroup.And(…)` and `FilterGroup.Or(…)`, nested as needed (a `Filter` converts to a node). A query
  with one is sent as a body to `POST /api/data/{table}/query`, together with `Filters`; one without is
  sent as before.
- **`IMorphQuery.WhereGroup` and `OrWhereGroup`** — the conditions a builder adds, as one parenthesized
  condition joined by AND or OR.
- **`in` and `notin` filters, with their values as a JSON array** — `status:in:["open","held"]` on
  `GET /api/data/{table}` and the bulk update and delete; `"operator": "in"` with an array `value` in the
  query body (inside an `or` group too) and the aggregate filter. JSON quoting lets a value hold a comma;
  a list written any other way, a single value or a `null` is refused with `400`. The .NET client writes a
  list filter value as that array (it used to write the list's type name), and `IMorphQuery.Where` takes
  `In`/`NotIn` with a list instead of refusing them.
- **`ConnectionPoolOptions.MaxAutoPrepare`** — how many statements each connection keeps prepared; 0
  (the default) prepares none. Turn it on only where something keeps the definition cache current, as
  the service's metadata listener does.

## 0.28.0

A minor, with breaking changes to list pagination. A list no longer counts its rows unless asked:
`count=true` brings `totalCount` and `totalPages` back, and `hasNext` is answered either way. Under
load a one-row read through the list route serves about half again as many requests. The .NET client
changes with it — `QueryRequest.Count`, nullable `TotalCount` — and its next/previous-page flags, which
were always `false`, now read the server's.

### Changed

- **A list counts its rows only when asked.** `GET /api/data/{table}`, `POST /api/data/{table}/query`
  and `GET /api/projects` ran a second statement on every request to count every matching row, and
  most reads never look at the number. Ask with `count=true` (`"count": true` in the query body) and
  `pagination` carries `totalCount` and `totalPages` as before; without it both are absent. `hasNext`
  is answered either way — the page is read one row past its size. PostgREST and OData count only when
  asked too. `pagination.offset` is now absent when the request gave none, as documented (it was
  written as `null`).
- **GraphQL `records` counts only when `totalCount` is selected** — on the connection, on `pageInfo`,
  or both, and then once; `hasNextPage` no longer needs the count. The schema marks both `totalCount`
  fields `@cost(weight: "10")`, the weight HotChocolate gives a field that runs its own resolver.
- **.NET client** — `QueryRequest.Count` asks for the count; `PaginationInfo.TotalCount` and
  `TotalPages` are null when it was not asked. `PaginationInfo.HasNextPage` and `HasPreviousPage` are
  renamed `HasNext` and `HasPrevious`, the names the server writes — under the old names they were
  never read and were always `false`.

## 0.27.0

A minor, with breaking changes to rate limiting. Out of the box the service no longer answers `429`:
rate limiting is off unless configured, and a per-project limit set in configuration now takes
effect. A `429` is the documented error envelope. Table definitions are kept in memory, so a request
no longer reads its table's definition from the database first. The .NET client is unchanged; a
`0.26.x` client works against this server. `MorphDB.Core` (for embedders) changes `RateLimitConfig`.

### Changed

- **A table's definition is kept in memory.** Every request that reads or writes a table read the
  table's definition first — four statements, planned anew each time — and on a one-row read that was
  most of the request's cost: under load, a one-row read now takes less than half as long. A trigger on
  each definition table notifies every change on the `morphdb_metadata` channel, whoever makes it; an
  instance forgets the definitions of that change's project, and the instance that made the change
  does so as soon as it commits, so the next request reads the new definition. Another instance on the
  same database follows as soon as the notification reaches it. While an instance is not listening —
  starting, or after losing that connection — it keeps nothing and reads every definition from the
  database, as before. A definition that is read is read in one round trip.
- **Rate limiting is off unless configured** (`RateLimiting__Enabled=true` turns it on). It was on by
  default at 1,000 requests a minute — and it is a quota per project, shared by every caller of that
  project, so out of the box a whole deployment's traffic to one project was capped at about 17
  requests a second, answered `429` beyond that, with nothing in the documentation saying so. The
  settings, headers and scope are now documented (`docs/API.md`, "Rate limiting").
- A `429` is the documented error envelope — `{"error": "TooManyRequests", "message": …, "code":
  "RATE_LIMIT_EXCEEDED"}`, in OData's error shape on OData routes — and `RATE_LIMIT_EXCEEDED` is in the
  error table. The body's `retryAfter` member is gone; the `Retry-After` header carries the seconds.

### Fixed

- A per-project limit set in configuration (`RateLimiting__ProjectLimits__<project id>`) is applied. The
  setting was keyed by `Guid`, which configuration does not bind, so it was silently empty. It is now
  keyed by the id as written (`Dictionary<string, int>` — a code-side caller writes the id as a string), and a key that is not a project id stops the service at start.

### Removed

- `RateLimitConfig.EndpointMultipliers` — nothing read it.

## 0.26.1

A patch. A record read and a real-time change cost fewer statements, and a real-time change to one
table no longer waits behind another table's. The .NET client is unchanged; a `0.25.x` or `0.26.0`
client works against this server.

### Fixed

- **Reading a record reads its table's definition once, on one connection.** A read by id loaded the
  table definition twice (once to find the key column, again inside the query), and each of its four
  parts — table, columns, relations, indexes — on a connection of its own, each open writing the session
  context: 18 statements for one row. It is now 7. Every definition read (by name, by id, a project's
  table list) reads its parts on the one connection it opened. A real-time change pays a record read once
  per distinct subscriber, so its fan-out costs less per subscriber by the same margin — and it now reads
  the table's definition once per change rather than once per subscriber, since the definition is the
  same for every caller: each further distinct subscriber costs 2 statements (the session context and
  the row), not 7. The definition is read with the change, so nothing is kept that could go stale.
- **A real-time change to one table no longer waits behind another table's changes.** Changes were
  handled one at a time across every table, and a change is read back once per distinct caller among
  its table's subscribers — so a change to a table with a hundred callers held every other table's
  changes for as long as those reads took (a quarter of a second, measured, for a table with one
  subscriber that is delivered in a few milliseconds on its own). Each table now has its own queue:
  one table's events still arrive in commit order, different tables' events are handled side by side
  (at most eight tables at once), and how many changes may wait unhandled is bounded as before. Events
  of different tables were never promised an order and now have none. A webhook's outbox is signalled
  as soon as a change arrives rather than when its turn comes.

## 0.26.0

A minor. An OData JSON batch applies an `atomicityGroup` all or none, and a later request may name an
entity an earlier one created as `$<id>`. A real-time change reaches only the subscribers that may
read the row under the table's row-level security policies — with the row — instead of every
subscriber with an empty `data`. Underneath, every read and write for a caller's rows leases its
connection from one place, so a read inside a transaction sees its writes. The .NET client is
unchanged: a `0.25.x` client works against this server.

### Added

- **OData JSON batches apply an `atomicityGroup` all or none** (OData JSON Format 4.01 §19). The
  group's requests run in one transaction, so a later one sees what an earlier one wrote; when one
  fails, nothing of the group is kept — it keeps its own answer and the group's other requests are
  answered `424`. `dependsOn` may name a group. Until now a group was refused (`400`).
- **A batch request's `url` may start with `$<id>`** — the entity an earlier request of the batch
  created or read by key (`$h`, `$h?$select=no`); `<id>` must be among the request's `dependsOn`.

### Changed

- **A real-time change reaches only the subscribers that may read the row — with the row.** A
  `RecordCreated`/`RecordUpdated` is read back as each subscriber (the caller its connection was made
  as), once per distinct caller, and sent with `data` to those the table's row-level security
  policies let read it; the others hear nothing of it. Until now the read had no caller, so under a
  policy every subscriber got the event with an empty `data`. A row deleted before it was read is no
  longer sent with an empty `data` — its `RecordDeleted` follows as before, to every subscriber, id only.
- **A JSON batch whose shape breaks the format is refused as a whole (`400`)**: two requests with one
  id, a group named like a request, or a group whose requests do not follow one another. Two requests
  sharing an id used to run.
- Every read and write MorphDB makes for a caller's rows takes its connection from one place, which
  hands out the transaction a unit of work (`IUnitOfWorkFactory`, new in `MorphDB.Core`) is in, so
  reads inside a transaction see its writes. The REST transaction endpoint and batch inserts run on it.

## 0.25.0

A minor. An `arrayAgg` orders by several columns, so rows tied on the first no longer come in the
server's order, nor is which of them a `limit` keeps the server's choice. `TableMetadata` becomes a
record, and the one copy of it that dropped a table's system options is fixed with it. A `0.24.x`
client works against this server unchanged.

### Added

- **`arrayAgg` orders by several columns.** Its `orderBy` takes the grammar every declared order
  takes — comma-separated `column [asc|desc]` terms (`received_at, line_no`) — so rows tied on the
  first column are no longer left in the server's order, nor is which of them a `limit` keeps. A single
  column name reads as before (ascending). A term that is not `column [asc|desc]` is refused (`400`).
  Same on REST, GraphQL and the .NET client (`AggregationColumn.ArrayAgg(…, orderBy: "a, b desc")`).

### Changed

- **`TableMetadata` is a record** (`MorphDB.Core`). A copy that changes one part is now
  `table with { Columns = … }`; the server's own copies used to name every property by hand and
  dropped whichever one was added last. Code that only reads it, or builds it with an object
  initializer, is unchanged. Equality is now by value, as for any record.

### Fixed

- **A new computed column on a soft-delete table is verified with the read it will really get.**
  Before adding a lookup, rollup or formula column the server plans a read that computes it, to refuse
  one that cannot run. That plan was made on a copy of the table holding only its names and columns,
  so on a soft-delete table it left out the filter on deleted rows that every real read applies.

## 0.24.1

A patch. The .NET client no longer reads a deleted project as a missing table: its nullable getters
throw `MorphDBNotFoundException` with `PROJECT_NOT_FOUND` where they answered `null`. The server is
unchanged, and an 0.24.0 client works against it as before. The desktop client, never released, leaves
the repository.

### Removed

- **The desktop client (`desk/`).** It was never released — no installer was ever published — and had
  been parked without upkeep, on an Electron line that is out of support. MorphDB is a service and a
  client library; a database GUI is better served by the general-purpose tools that already speak
  PostgreSQL. Its workflows and the `-SkipDesk` switch of `scripts/start-dev.ps1` go with it. The
  source stays in the repository's history.

### Fixed

- **The client no longer reads a deleted project as a missing table.** A request in a project that
  does not exist answers `404` `PROJECT_NOT_FOUND`, and the client's nullable getters —
  `Schema.GetTableAsync`, `Data.GetByIdAsync`, `Views.GetAsync`, `Webhooks.GetByIdAsync`,
  `Webhooks.GetDeadLetterAsync`, `Bulk.GetImportJobStatusAsync`, `Bulk.GetExportJobStatusAsync` —
  answered it with `null`, as if only the table (row, view, webhook, job) were absent. A caller that
  then created the table failed with an error naming neither. They now throw
  `MorphDBNotFoundException` with `ErrorCode` `PROJECT_NOT_FOUND`; a missing table and the rest still
  read as `null`. `Projects.GetAsync` and `Projects.GetBySlugAsync`, where the project is the thing
  asked for, still answer `null`.

## 0.24.0

A minor about not losing what was committed, and saying plainly what is not there. A webhook is
delivered for every change committed while it subscribes, including those committed while no
instance was listening — the change is recorded in the writing transaction. A rollup over no rows
counts zero and sums nothing (`null`), and a rollup whose target table cannot answer yet may be
declared to read as summarising no rows (`whenTargetMissing: "empty"`), as a lookup already could.
A table carries its creator's notes, so writers sharing a project can tell their tables apart.
Upgrading needs no step: the outbox table and the trigger function are created on start. The one
breaking change is a rollup `sum` over no rows, below.

### Breaking

- **A rollup `sum` over no rows reads `null`, not `0`.** A row no target row points at — or none
  passing the rollup's filter — read `0` for `sum` while `average`, `min` and every other
  aggregation read `null`; a total of nothing is now `null`, as SQL's `SUM` reads over no rows. The
  counts (`count`, `countValues`, `countEmpty`) still read `0`. A client that showed `0` coalesces
  `null` to `0` itself.

### Added

- **A table carries its creator's notes.** `metadata` on table creation — a map of strings stored
  with the table, returned on every table response (`TableInfo.Metadata` in the client) and never read
  by MorphDB. Two writers sharing a project can tell their tables apart by it before one replaces the
  other's. Recorded at creation; bounded to 32 entries, 128-character keys and 1,024-character values.
- **`whenTargetMissing` on a rollup.** `empty` accepts a rollup while its target table does not exist
  or lacks a column the rollup names, and reads it as summarising no rows until the target answers —
  for tables built in an order the writer does not control, or a target rebuilt by dropping and
  recreating it. The default, `fail`, keeps refusing the declaration and failing reads. The
  counterpart of a lookup's `whenTargetMissing: null`; read back on the column's `rollup` object and in
  the client's `RollupConfig`.

### Fixed

- **A webhook no longer loses the changes committed while no instance was listening.** Deliveries
  were queued from the change notification, which PostgreSQL sends only to connections listening at
  commit time: a change committed while the service was down, restarting, or reconnecting its
  listener was never delivered. The data table's trigger now records a change some active webhook
  subscribes to in `morphdb._morph_change_outbox`, inside the writing transaction, and the service
  queues deliveries from there — on hearing the notification, and on a timer when it did not. A
  rolled-back write records nothing; a table without webhooks records nothing. One delivery per
  change per webhook, as before. Upgrading needs no step: the table and the trigger function are
  created on start.

## 0.23.0

A minor about saying the same thing on every door, and refusing what cannot be read. A filter, an
order and an error read and answer alike on REST, GraphQL and OData: GraphQL `records` takes the REST
filter language as a list, GraphQL and OData carry the REST error codes in their own protocols'
error shapes, an OData single entity and `$batch` take the OData JSON forms, and `$count` follows
`$filter`. A value a fixed set of choices does not hold — an operator, an order direction, an index or
relation type, a bulk import's duplicate handling, a row state — is refused instead of read as a
default. Pages hold every row once (a page's order now ends with `_id`, and GraphQL cursors follow
the order asked for), and deleting a row another table still references answers `409 ROW_REFERENCED`.
Upgrading needs no step; the breaking changes are on the wire, listed below.

### Breaking

- **An OData single entity is the entity object, not a `value` wrapper.** A read by key, a create
  and an update answered `{"@odata.context": "…/$entity", "value": {…}}`; they now answer the
  entity's properties beside `@odata.context`, as OData JSON writes a single entity. `value` remains
  the property a collection's members travel in. Clients that read `value` from these three answers
  read the top-level object instead.
- **GraphQL `records(filter:)` is a list of conditions, read by the REST list's code.** One condition
  per entry, every condition applies, and only the first two colons separate, so a value may hold a
  comma (`filter: ["label:eq:a,b"]`). A single string still reads, as a list of one — but a
  comma-packed string is now one condition, not several. The operators are the REST set: `isnull` and
  `isnotnull` work, and the `ne`, `ge` and `le` spellings are gone (`neq`, `gte`, `lte`).

- **OData `$batch` takes a JSON batch** (OData JSON Format 4.01 §19): each request names `method` and a
  `url` relative to the service root (`Customers`, `Customers(<id>)`, `Customers?$filter=…`) instead of
  `entitySet`, `key` and `top`, and is answered by the same route the request would reach on its own —
  query options, the `location` of a create, the entity object. A response carries `headers` and
  `body`; a failure is an OData error object in `body` (there is no `error` member). `dependsOn` is
  honoured (a request whose dependency failed answers `424`); `atomicityGroup` is refused. `PUT` is not
  served, as on the entity route.
- **OData errors are OData error objects.** Every error under `/odata` — an unknown column or entity
  set, a key the set does not hold, a refused write, a missing project or refused secret, a failed
  `$batch` item — answers `{"error": {"code", "message", "details"?}}` with the code of the REST error
  table. Before, some answered the REST envelope and some `{"error": "<text>"}`, and a batch item's
  `error` was a string.

- **GraphQL mutations answer the REST codes.** A missing table is `TABLE_NOT_FOUND` and a missing row
  `RECORD_NOT_FOUND` (both were `NOT_FOUND`); any caller's mistake a mutation meets is answered in its
  result with the REST code, not only validation and not-found ones.
- **Every fixed set of choices refuses what is not in it** (`400 INVALID_ARGUMENT`, naming the set):
  an index type, a relation type (`many-to-one` is accepted as the other end's name for
  `one-to-many`), a view's join type, filter logic, null ordering and refresh policy, a bulk import's
  null handling and duplicate handling, and the REST list's `state`; a written `_row_state` outside
  `valid`/`draft`/`error` is a `VALIDATION_ERROR`. Each read an unknown value as its default — a
  misspelt `many-to-many` declared a one-to-many relation with a physical foreign key, a misspelt
  `skip` imported the duplicates it was meant to skip, and an unknown `state` listed every row.
- **An unknown relation `onDelete` is refused** (`400 INVALID_ARGUMENT`, listing `no-action`, `cascade`,
  `set-null`, `set-default`, `restrict`). It was read as `no-action`, so a misspelt `cascades` declared a
  relation that refuses the delete it was meant to cascade.

### Fixed

- **OData `$count` counts what `$filter` selects.** It counted the whole entity set whatever the filter.
- **An OData read the server cuts says where the next page is.** Without `$top` a read answered the
  first 100 rows and stopped; it now carries `@odata.nextLink`.
- **Deleting a row another table still references answers `409 ROW_REFERENCED`**, saying the row is still
  referenced and what to do — on a delete by id, a bulk delete by filter, OData and GraphQL. It answered
  «a value in this request references a row that does not exist» (the message for the opposite
  direction) with `400`, and a bulk delete answered `500`.
- **A bulk update or delete that a physical constraint refuses answers the caller's mistake**, as a
  single write does (a NULL into a required column, a duplicate, a reference), instead of `500`. A GraphQL
  delete answers «not found» only when the row is not there.
- **An OData delete answers `404` only when the row is not there.** Any failed delete (and any failed
  `$batch` delete) was reported as «not found», whatever the write pipeline said; another refusal now
  answers with its own status and code.
- **A validation failure names its field under `details`** on the REST envelope (and as an OData
  `details` entry with `target`), not only inside the message.
- **GraphQL `records` pages follow the order asked for.** A cursor held the row's id and the next page
  was read as «ids greater than it» whatever the order — so the default newest-first list answered its
  second page with rows newer than the first page's last, i.e. the first page again, and any `orderBy`
  paged by id instead. A cursor is now the row's position in the requested order, and `hasNextPage` is
  false exactly on the last page (it was true on a full last page). Cursors issued before are refused
  as `INVALID_CURSOR`.
- **Consecutive pages hold every row once on every read.** A page's order now ends with `_id`, so rows
  that tie on the requested keys — or every row, when no order is given — keep their place across
  pages; PostgreSQL could answer ties in a different order page by page. A REST list without
  `orderBy` reads earliest first.
- **A GraphQL filter the server cannot read is refused, not changed.** `records` skipped a condition
  that did not parse and read an unknown operator as `eq`; `aggregate` read an unknown filter or
  having operator as `eq`. Each answered a question wider than, or different from, the one asked.
  They are now errors with `extensions.code` `INVALID_FILTER` (`records`) or `INVALID_ARGUMENT`
  (`aggregate`). Values are read the same on every server — numbers with the invariant culture, an
  instant as UTC.
- **An order direction other than `asc` or `desc` is refused** on the REST list, `POST …/query`,
  `POST …/aggregate` and both GraphQL reads. It was read as ascending.
- **A caller's mistake in a GraphQL resolver carries the code REST answers with.** An unknown column,
  table or argument reached the client as an unexplained «Unexpected Execution Error» outside
  Development; it now carries its message, `extensions.code` (`COLUMN_NOT_FOUND`, `TABLE_NOT_FOUND`,
  `INVALID_ARGUMENT`, …) and `extensions.status`. A service defect stays unexplained.

## 0.22.0

A minor, mostly security. Routes that name an object by id — a schema index, relation or batch
table, a webhook dead letter — reached other projects' objects, and with secrets enforced any issued
secret could read and reset the service's diagnostics; all of them now answer only within the
caller's project or to the master secret. A webhook receives one delivery per change however many
instances run, and a bulk import enforces every constraint a single write does. Columns are changed and dropped by table and name, the id routes are gone, and
`MorphDB.Client`'s webhook models and xlsx export options take the service's shapes — the client's
webhook calls, column changes and xlsx exports never reached the service before — and the client
gains the rest of the webhook surface: changing a webhook, replacing its secret, and the dead-letter
queue. Upgrading needs no step: the service adds what it needs to the control plane when it starts.

### Added

- **`MorphDB.Client` covers the whole webhook surface.** `WebhookClient.UpdateAsync` (a member left
  null is left as it is) and `RegenerateSecretAsync`, and the dead-letter queue: `GetDeadLettersAsync`
  (by webhook and `WebhookDeadLetterStatus`), `GetDeadLetterAsync`, `GetDeadLetterStatisticsAsync`,
  `ResolveDeadLetterAsync`, `ReplayDeadLetterAsync` — how a failed delivery is retried — and
  `ArchiveDeadLettersAsync`.

### Security

- **Schema routes that take an id reach only the caller's project.** Deleting an index or a relation
  by id, and a schema batch naming a table by id, acted on whatever the id named — a caller of one
  project could drop another project's index or relation, or run a batch against another project's
  table. Such an id is now answered `404`, as an id never issued is, and nothing is changed. A batch's
  operations must also all belong to the batch's table (a column, an index or a relation of it, and a
  new relation only towards a table of the same project); the whole batch is checked before any
  operation runs.
- **The webhook dead-letter queue is per project.** Listing dead letters without a `webhookId`
  returned every project's, payloads included, and archiving without one archived every project's;
  a dead letter could be read, resolved or replayed by id from any project. Listing and archiving
  now cover the caller's project only, and another project's dead letter is answered `404`.

- **Service diagnostics answer the master secret only** when secrets are enforced. Any issued
  secret — one confined to a project included — could read every project's query statistics and slow
  queries, the database connection the service uses (host, database, user) and reset the statistics.
  Without an injected master secret nothing changes.

### Breaking

- **Columns are updated and deleted by table and name:** `PATCH` and `DELETE`
  `/api/schema/tables/{name}/columns/{col}`, like tables. The id routes `/api/schema/columns/{id}` are
  removed — they did not check the caller's project either. A column's `Location` after creation
  names the new route. To migrate, address the column by its table and name instead of its id.
- **`MorphDB.Client` webhook models use the service's field names.** `CreateWebhookRequest.TableName`
  is now `Table`, and `Filter` is a field-to-value map rather than a string; `WebhookInfo.WebhookId`
  and `TableName` are now `Id` and `Table`, and it gains `Secret` (present in the create response
  only), `Filter` and `Headers`; `WebhookDelivery.DeliveryId` is now `Id`, and its `WebhookId`, which
  the service never sent, is gone. `WebhookClient.RetryDeliveryAsync` is removed — the service has no
  such route; a failed delivery is retried by replaying its dead letter.
- **`MorphDB.Client` export options match the service.** `XlsxExportOptions.DateFormat`, which the
  service does not take, is replaced by `IncludeHeader`, and the sheet is named `Data` by default, as
  the service names it. `ExportJobStatus.DownloadUrl`, which the service never sent, is removed —
  `DownloadExportAsync` reads the file.

### Fixed

- **`MorphDB.Client`'s `AlterColumnAsync` and `DropColumnAsync` work.** They called the name routes
  above, which the service did not have, so neither could succeed.
- **A bulk import enforces every constraint a single write does.** Imported rows were written with
  CHECK and foreign-key validation off — for a deferred validation nothing ran — so a row that broke
  a `check` or a relation was imported where a single insert refused it, and a repeated unique value
  was reported with no column named. Each row is now validated as a single insert is, and refused in
  the job's `errorDetails` by the column's name. Its system columns are applied as a single insert
  applies them.
- **An upsert or seed keyed on columns no unique constraint covers is a `400`**, naming the key
  columns. It was a `500` (and, in a seed, «An unexpected error occurred» per record).
- **`MorphDB.Client` exports to xlsx.** Every xlsx export request carried a `dateFormat` member,
  which the service refuses (`400`), so none could be requested.
- **`MorphDB.Client` creates and lists webhooks.** Its request named the table `tableName` where the
  service requires `table`, so every create was refused, and `GetByTableAsync` sent a filter the
  service ignores, so it listed every webhook of the project.
- **Dead letters can be read.** Every read of a dead letter failed on its stored status, and listing by
  `status` matched nothing. `status` accepts the names `PendingReview`, `Resolved`, `Archived`,
  `Replayed` (any case, `pending_review` too); another value is a `400`.
- **A webhook receives one delivery per change, however many instances run.** Every service instance
  hears every change notification, and each recorded its own delivery — with two instances on one
  database, each insert reached a webhook twice. A change notification now names its transaction, and
  a webhook records one delivery per change. The notification function is replaced when the service
  starts; while instances of an earlier version still run beside a new one, they can still add a
  duplicate.
- **Security policies refuse a project that does not exist or was deleted**, as every other
  project-scoped route does. A deleted project's policies could still be read and changed.
- **A table's indexes are read back.** `GET /api/schema/tables/{name}` and the table list returned
  `indexes: []` for every table, whatever indexes it had.

## 0.21.0

A minor, mostly fixes to what earlier releases got wrong about soft delete, bulk jobs and the write
doors. On a soft-delete table a deleted row is now gone for every read and write, and its unique
values are free again — a table created by an earlier version is converted when the service starts,
with no step to run. An upsert that updates a row keeps the row's id. Bulk jobs stay cancelled when
cancelled, export files expire, and `MorphDB.Client`'s bulk imports and cancellations reach the
service. Reads change for any caller of a soft-delete table: rows a delete marked are no longer
returned (`includeDeleted` asks for them). `MorphDB.Client` drops `JsonImportOptions.JsonPath`,
which nothing read.

### Breaking

- **`MorphDB.Client`: `JsonImportOptions.JsonPath` is removed.** The service has no such option — an
  import's JSON is an array of objects — so the value was never read. No working call changes.

### Fixed

- **`MorphDB.Client` imports bulk files.** `BulkClient.ImportCsvAsync`, `ImportJsonAsync` and
  `ImportNdjsonAsync` sent a multipart form, which the import routes refuse (`415`), so no import
  could be requested through the client. The file is now the request body under its format's media
  type (`text/csv`, `application/json`, `application/x-ndjson`), with the options in the query.
- **A soft-deleted row is no longer read back.** On a table created with `systemColumns.softDelete`,
  a delete marked the row and every read went on returning it — a list and its total, a filter, a
  single record, the complex query, an aggregate, a hierarchy walk and an export all counted marked
  rows as live. Every read of such a table now sees only unmarked rows, and a marked row read by id
  answers `404`, as the soft-delete documentation always said. The reads that reach such a table
  from another one follow suit: a lookup whose target row is marked reads `null`, a rollup does not
  count a marked child, and a view leaves marked rows of its base table out and does not join marked
  rows of a joined one.
- **An upsert that updates a row keeps the row's id.** When `PUT /api/batch/data/{table}` (or a
  transaction's upsert) landed on an existing row, it set every non-key column from the insert it
  had prepared — `_id` and `_created_at` included — so the row came back under a new id and a new
  creation time, and anything holding the old id lost it. The update now leaves `_id`,
  `_created_at` and `_created_by` as they were.
- **A soft-deleted row is not written either.** An update or a delete by id of a marked row answers
  `404`, as reading it does — a second delete used to answer `204` and mark the row again — and a
  bulk update by filter leaves marked rows as they were and does not count them.
- **A value a soft-deleted row held can be written again.** A unique column of a soft-delete table
  was made unique by a table constraint, which counts marked rows: once a row was deleted its value
  was refused for every new row, and an upsert on that value landed on the marked row, updated it
  and left it marked — the documentation always said uniqueness covers live rows only. Uniqueness on
  such a table is now a unique index over unmarked rows, and an upsert targets it, so a deleted row's
  value is written as a new row. A table created by an earlier version is converted on start-up
  (each constraint replaced in place by the index of the same name; a second start changes nothing).
- **A materialized view over a table whose policies bind only writes can be built.** The guard that
  keeps materialized views off tables with row-level security counted every policy, though a policy
  for `Insert`, `Update` or `Delete` alone leaves every row of the table readable — so the copy hands
  out nothing a caller could not read directly. Only a `Select` or `All` policy now stands in the way.
- **`MorphDB.Client` cancels bulk jobs.** `BulkClient.CancelImportJobAsync` and `CancelExportJobAsync`
  posted to `/api/bulk/import/{id}/cancel` and `/api/bulk/export/{id}/cancel`, which the service does
  not serve, so every call failed with `404`. Both now post to `/api/bulk/jobs/{id}/cancel`.
- **A cancelled bulk job stays cancelled.** The processor set a job it picked up to `processing`
  whatever its state, and a job that finished to `completed` whatever had happened to it meanwhile —
  so a cancelled job ran anyway and was reported completed, and a running one could not be stopped.
  A job now starts only from `pending`; one cancelled while it runs stops at its next progress report
  (an import keeps the rows it already wrote; an export stores no file); and nothing marks a
  cancelled job completed or failed afterwards. An export's progress is now recorded as it runs, and
  downloading a completed export that has no stored file reads the table again without moving the
  job back through `processing`.
- **A transaction's `UPSERT` upserts.** `POST /api/batch/transaction` ran an `UPSERT` operation as an
  insert, so an upsert on a key that already existed failed validation and rolled the transaction
  back. It now runs the same upsert as `PUT /api/batch/data/{table}`: the row holding the key is
  updated, and keeps its id.
- **A bulk import refuses a mistyped value by its column's name.** A CSV cell or JSON value that
  could not be read as its column's type reached PostgreSQL as text, and the job's `errorDetails`
  carried PostgreSQL's own error — the column's physical name and a statement position — where a
  single or batch write answers `Field 'qty' holds integer values; …`. The type check now covers a
  plain string as it covers a JSON value, so every write door refuses the same value the same way,
  and a row's error never repeats PostgreSQL's text.
- **A JSON or NDJSON import writes date and id columns.** The import converted each value by its JSON
  kind before the write, so a date or a uuid arrived as a string and PostgreSQL refused it — the same
  row posted to `POST /api/data/{table}` was written. An import row now reaches the pipeline as a JSON
  row from that endpoint does, and is converted by the same rule.
- **A view with two or more filters can be created.** The filters' `AND`/`OR` operators were written
  ahead of the conditions instead of between them, so any view declaring more than one filter was
  refused by the database. The declared filters are now one group, so an `OR` among them cannot
  reach past the conditions MorphDB adds.

### Added

- **Export files expire.** A finished export's file is kept until the job's `expiresAt` (24 hours
  after it was requested, by default — the value every job has always carried, and nothing acted
  on). After it, `GET /api/bulk/export/{jobId}/download` answers `410 EXPORT_EXPIRED` and the job
  processor removes the stored copy; the job's status stays readable. `IBulkJobExecutor` gains
  `DeleteExpiredExportFilesAsync`, which the processor calls on every poll.
- **`includeDeleted`** — `GET /api/data/{table}?includeDeleted=true` and `"includeDeleted": true` in
  the `POST /api/data/{table}/query` body return marked rows too; `IMorphQuery.IncludeDeleted()` does
  the same for a query built in process, and `MorphDB.Client`'s `QueryRequest.IncludeDeleted` sends it.

### Removed

- **`ColumnMetadata.UniqueCondition`** (`MorphDB.Core`). No request set it and nothing stored it, so it
  was always empty; uniqueness on a soft-delete table covers unmarked rows on its own (see Fixed).

## 0.20.0

A minor, mostly fixes to what 0.19.0 and earlier releases got wrong. The server's wire and its
database roles are unchanged from 0.19.0. The breaking changes are `MorphDB.Client`'s: its view and
transaction requests now take the shape the service reads — the earlier shapes were refused by every
server, so no working call changes. Changing a column's type, nullability or uniqueness, which failed
in 0.19.0, works.

### Breaking

- **`MorphDB.Client` view requests take the service's shape.** `CreateViewRequest.Columns` is a list
  of `ViewColumn` (source or expression, under an alias); `Filter` and `IsMaterialized` are replaced
  by `Filters` (`ViewFilter`) and `Materialized`, beside `Joins`, `GroupBy`, `OrderBy`, `Limit`,
  `Distinct`, `RefreshPolicy`, `RefreshSchedule` and `Description`. `ViewClient.QueryAsync` returns
  `ViewRows` (`Data` · `TotalCount` · `HasMore`) instead of `PagedResponse<DataRecord>`.
- **`MorphDB.Client` transactions take the service's shape.** `TransactionOperation.Operation` is
  `Method` (a `BatchMethod` value), `Id` is a string so it can be a `$ref`, and `KeyColumns`, `Mode`,
  `TimeoutMs` and `ReturnFullRecords` are added. A result carries `Index`, `Id`, `AffectedRows`,
  `Error` and `ValidationErrors`. `FinalizeResponse` is `Results` (`FinalizeResult` — record, new
  state, failed columns) with `ValidCount` and `ErrorCount`, replacing `Success`, `FinalizedCount` and
  `Errors`.

### Fixed

- **Views can be created and read through `MorphDB.Client`.** The create request sent columns as
  names, a `filter` string and `isMaterialized`, none of which the service reads — it refuses a member
  it does not know, so every `ViewClient.CreateAsync` failed. A view read sent `page`/`pageSize`,
  which the view endpoint ignores, and expected a paged response the endpoint does not return. A view
  read now applies `QueryRequest`'s selection, filters, order and paging, and `ViewInfo` carries the
  view's joins, filters, grouping, order, limit and refresh policy.
- **Transactions and finalization work through `MorphDB.Client`.** An operation named its kind
  `operation` where the service reads `method`, so every `TransactionClient.ExecuteAsync` was
  refused; a finalization read counts the service does not send and reported nothing finalized.

- **Two schema refusals answer the code the API reference documents.** Changing the type or
  constraints of a system column answers `400 SYSTEM_COLUMN`, and a column type change whose values
  cannot be converted (without `forceCast`) answers `400 UNSAFE_TYPE_CAST` — both answered
  `VALIDATION_ERROR` with a message naming the code as if it were a field. A batch DDL operation of
  an unknown type still answers `VALIDATION_ERROR`, now naming its `type` field.
- **A subtree includes its root, and `includeSelf` keeps the record a walk starts from.** The walks
  began one step away from the record, so `/subtree` returned only the descendants and
  `includeSelf=true` on `/ancestors` and `/descendants` returned nothing more. The record is now
  depth 0, added only when the caller may read it; the walk itself is unchanged. `reachedMaxDepth` on
  `/ancestors` counts steps, not rows.
- **Changing a column's type, nullability or uniqueness works.** The metadata update named a column
  the catalog table does not have (`check_expression`, and an `updated_at` it lacks), so every such
  `PATCH /api/schema/columns/{columnId}` failed after the DDL ran and was rolled back.
- **System columns are recognized when a table is read back.** The flag was not stored and read as
  `false`, so the refusal to alter a system column never fired, and full-text `search` also looked in
  system text columns.
- **A hierarchy `parentColumn` the table does not have is `400 VALIDATION_ERROR`**, a system column's
  name included — it reached the query and answered `500`.
- **A column cannot be added under a name a row-level security policy uses for something else.**
  Renaming a column to such a name was already refused; adding one was not, so a policy that called
  `lower(...)` would afterwards read a new `lower` column instead — or, for a lookup, rollup or
  formula column, could no longer be translated, closing the table to every caller. The request is
  now `400 COLUMN_USED_BY_POLICY`, naming the policy. Writing a policy also reads the table's
  columns after it waits for the table's policy lock, so a column renamed or added meanwhile is the
  one the policy is checked against.
- **Root records are siblings of each other.** `/siblings` compared parents with `=`, so a record
  without a parent had none; a record that does not exist still has none.
- **A child row can be inserted into a hierarchy table over HTTP.** Inserting a row that names its
  parent (`_parent_id`) through `POST /api/data/{table}` failed with `500` (`operator does not exist:
  uuid = jsonb`) before anything was written: numbering the row among its siblings (`_sort_order`)
  compared the parent column with the request's JSON value as given. The value is now read as the
  id it is, as the foreign-key and unique checks already read theirs; a parent that is not an id is
  refused as a bad value (`400`). Roots, and writes through in-process services, were not affected.
- **A value that cannot be read as its column's type is a `400`, not a `500`.** Every insert or
  update over HTTP binds each value as its column's type, and a value that did not convert — text
  in an `integer` column, a word in a `uuid` column — failed there as an unhandled error. It is now
  a validation error (`VALIDATION_ERROR`) naming each such column, reported together, before
  anything is written.
- **A bulk delete on a soft-delete table marks the rows, as a delete by id does.**
  `DELETE /api/batch/data/{table}?filter=…` removed the rows outright even on a table created with
  `systemColumns.softDelete`, where `DELETE /api/data/{table}/{id}` marks them (`_deleted_at`, and
  `_deleted_by` with audit fields). It now marks them too; a row already marked is not marked again,
  so `affectedRows` counts the rows this request deleted. A table without soft delete is unchanged.
- **An import job that fails part-way is marked `failed` with the reason.** When processing an
  import threw — stored data cut off mid-row, data that is not the format named — the job stayed
  `processing` for good, so a caller polling it could not tell it from a job still running. It now
  ends `failed` with `errorMessage` and `completedAt`, as an export job does.

### Docs

- **The hierarchy routes are in the API reference** — routes, query parameters, the response, and how
  a walk meets a row-level security policy.

## 0.19.0

Row-level security moves into PostgreSQL. A policy used to be a condition MorphDB added to three
of its reads; it is now a PostgreSQL policy on the table, applied to every statement — reads,
writes, bulk jobs — whichever part of MorphDB issued it. Three things follow that an operator
meets first: MorphDB must connect as a role PostgreSQL applies policies to — not a superuser, and a
member of a second role, `morphdb_bypass`, that the master secret's requests switch to — on
PostgreSQL 15 or later; policies restrict more than they did, including writes; and work done
without a caller reads nothing a policy protects. Read Breaking, then Migration, before upgrading:
`scripts/migrate-to-service-role.sql` creates both roles for a database the earlier compose files
made.

### Security

- **A row-level security policy is enforced by PostgreSQL, on every statement.** A `Select` policy
  used to be a condition MorphDB added to three reads: listing or querying a table, aggregating it,
  and the single-record read built on them. Nothing else consulted it. Hierarchy routes, views, bulk
  exports, the record read a `finalize` request makes, and the table a lookup or rollup reads
  through all returned rows the policy was meant to hide, and an update or delete by id reached a
  row its caller could not read. Every stored policy is now also a native PostgreSQL policy on its
  table, reading the caller from the settings MorphDB writes to each connection, so a hidden row is
  hidden from every statement whichever component built it: those reads return only the rows the
  caller may read, a lookup of a hidden row reads `null`, and an update or delete of a hidden row
  finds no row (`404`, or zero rows affected). The master secret, and an in-process caller whose
  `SecurityContext.BypassRls` is set, are exempt as before.
  (Verified-by: NativeRowLevelSecurityTests.A_walk_down_a_hierarchy_does_not_pass_through_a_hidden_row)
- **A materialized view and a policy cannot be combined.** A materialized view is a stored copy of
  its query's result, filled when the view is created or refreshed, and PostgreSQL reads the copy
  without the base table's policies — every caller would see every row it holds. The combination is
  refused from both sides with `400 INVALID_OPERATION`: a materialized view cannot be created,
  redefined or refreshed if its query reads a table that has an active policy (directly, through a
  join, or through another view), and a policy cannot be created — or switched back on — for a
  table a materialized view reads; the message names the view. Use a plain (non-materialized) view,
  which is covered. A database that already holds such a pair keeps it, and the view cannot be read
  until one of the two is gone — see Migration.
- **The `orderBy` of the hierarchy routes is parsed, not pasted.** `descendants` and `subtree` put
  the `orderBy` query parameter into the statement's `ORDER BY` as written, so a caller could add
  SQL of its own to the query. It is now read as a list of `column [asc|desc]` over the table's
  stored columns, in the names the table declares, and anything else is refused with `400
  VALIDATION_ERROR` before a statement is built. `parentColumn` and the columns an in-process
  request names are resolved the same way: a declared column name works where only a physical name
  did, and a name the table does not store is refused by name. (`0.18.1` already parses `orderBy`,
  and also accepts a column's stored name there; from this release an order names declared columns
  only.)
- **A bulk job exists only for its project and the caller that requested it.** The routes that take
  a job id — its status, its progress, cancelling it, downloading an export — found the job by that
  id alone (`0.18.1` already confines a job to its project; the requester is new here). Anyone who
  knew a job id could read the job, cancel it and download its file, whatever project the request
  named and whoever had requested the job, and the two job listings returned
  every job of the project to every caller of it. An export's file holds the rows its requester may
  read (see Breaking), so the download handed those rows to callers a policy hides them from. A job
  is now there only for a request that names the job's project and comes from the caller that
  requested it, or presents the master secret. Where secrets are enforced the caller is the secret
  it presents; where they are not, every caller of a project is the same anonymous caller, and a job
  stays reachable from inside its project. To anyone else the job is answered exactly as an id that
  was never issued — `404 JOB_NOT_FOUND` — and is absent from the listings. The master secret does
  not reach across projects either: its request has to name the job's project. A job requested with
  the master secret is there for the master secret alone. When a completed export has no stored
  file, the download reads the table as the caller that requested the job, whoever downloads it.
  (Verified-by: BulkJobAccessTests.A_stored_export_file_is_served_only_to_its_requester_or_the_master_secret_and_holds_the_requesters_rows)

### Breaking

- **MorphDB refuses to start on a database role exempt from row-level security.** If the role it
  connects as is a superuser or has `BYPASSRLS`, start-up stops with `INSECURE_DATABASE_ROLE`
  before anything is created. PostgreSQL applies no row-level security to such a role — not even
  with `FORCE ROW LEVEL SECURITY` — so security policies would be stored and never enforced, and a
  superuser connection could drop the database. An in-process (embedded) host meets the same check
  in `EnsureGlobalSchemaAsync`. Connect as a role created `NOSUPERUSER NOBYPASSRLS` that owns the
  database.
- **The login role has to be a member of `morphdb_bypass`, or MorphDB refuses to start**
  (`MISSING_BYPASS_ROLE`). Policies restrict the login role; a request that bypasses them — the
  master secret — has its connection switched to `morphdb_bypass`, a `NOLOGIN` role with no special
  attributes that no policy names. Only an administrator can create it:
  `CREATE ROLE morphdb_bypass NOLOGIN; GRANT morphdb_bypass TO <login role>;` — `scripts/init.sql`
  and `scripts/migrate-to-service-role.sql` do both (see Migration). MorphDB grants it access to its
  schemas and tables at start-up and gives it no right to create anything. The name can be changed
  with `MorphDbNpgsqlOptions.RowLevelSecurityBypassRole`.
- **PostgreSQL 15 or later.** Views are created with `security_invoker`, so a view reads its tables
  as whoever queries it — a view read with the master secret is not held to the policies on its
  owner, the login role. Views an earlier version created are switched at start-up.
- **`ConnectionPoolOptions.Multiplexing` is removed, and a connection string that sets
  `Multiplexing=true` or `No Reset On Close=true` is refused at start-up.** MorphDB writes the
  caller's security context to the session of each connection it opens. A multiplexed command runs
  on whichever physical connection is free, and a connection that is not reset when it goes back to
  the pool keeps what its last caller wrote — either way one caller's context could reach another
  caller's statement. Neither setting was on by default. With one of them set, the first MorphDB
  service to be resolved throws an `ArgumentException` that names it; remove the setting from the
  connection string.
- **A write is refused when its caller could not read the row it would leave.** A write returns the
  row it wrote, and PostgreSQL does not hand a caller a row a policy hides from it. On a table with
  an active policy, an insert, an update that changes a row so the policy no longer admits it, or
  an upsert that lands on a hidden row is answered `403 FORBIDDEN` (`ForbiddenException` in
  process), and nothing is written. Before, the insert succeeded and the caller simply could not
  read the row back. A write whose result the caller may read is unchanged, and so is every write
  to a table without a policy. For the same reason a relation cannot be pointed at a row its writer
  may not read: the reference check reads the target as the writer and answers that the row does not
  exist (`400 VALIDATION_ERROR`).
- **Work done without a caller meets a policy as nobody.** A policy that compares with the caller
  admits no row when there is no caller — to be read, or to be written. That is the case for:
  - **Change notifications and webhook deliveries.** The row behind an event is read back by the
    service itself, which has no caller. For a table with a policy that compares with the caller,
    a subscriber still receives the event — the table, the record id and the operation — but its
    `data` is empty: it learns that the record changed, not what it holds. Every subscriber gets
    the same, whoever it is; notifications are not filtered per subscriber. A webhook with a
    `filter` has nothing to match against and is not delivered.
  - **An in-process host that sets no `SecurityContext`.** It used to skip policies altogether and
    read every row; it now reads none. Set `SecurityContext.Service(projectId)` for work that is
    meant to bypass policies.
  - **A bulk job that was requested before the upgrade** — see the next entry.
- **A bulk export or import job runs as the caller that requested it.** A job is carried out in the
  background, after the request that created it has been answered. The caller of that request is
  stored with the job, and the job reads the table (an export) or writes each row (an import) as
  that caller. An export therefore holds exactly the rows its requester may read — the rows its
  `totalRows` counted — and an import writes the rows its requester may write and lists every other
  row in `errorDetails` (`Row-level security on table … refuses this write`). A job requested with
  the master secret is exempt from policies, as the request was. Before, a job read and wrote the
  table past every policy, whoever asked for it. In process the same holds: `StreamExportAsync` and
  `ProcessImportAsync` work as the `SecurityContext` that was ambient when the job was started, not
  the one ambient where they are called. A job requested before the upgrade and not yet carried out
  has no caller stored and runs as nobody: on a table with a policy that compares with the caller
  its export is empty and every row of its import is refused. Such a job answers the master secret
  only (see Security): cancel it with the master secret (`POST /api/bulk/jobs/{jobId}/cancel`) and
  request it again.
  (Verified-by: NativeRowLevelSecurityTests.An_export_job_reads_the_table_as_the_caller_that_requested_it)
- **A column a policy reads cannot be deleted or given another type.** PostgreSQL refuses to drop or
  retype a column a policy depends on; the request is answered `400 COLUMN_USED_BY_POLICY`, naming
  the policy. Change the policy's expression or delete the policy first.
- **A policy expression with a placeholder inside quotes is refused.** `owner = '{{user_id}}'` was
  accepted, and then failed every read of the table made by a caller with an id: the value arrived
  wrapped in a second pair of quotes. It is now `400 INVALID_EXPRESSION` when the policy is created
  or updated. Write a placeholder unquoted: `owner = {{user_id}}`.
- **A host that constructs `MorphDB.Npgsql` services by hand passes a `MorphConnectionFactory`
  where it passed an `NpgsqlDataSource`.** Every service constructor that took the data source —
  the repositories, the schema manager, the data service, the write pipeline's executor and
  validators, and the rest — takes the factory instead: build one with
  `new MorphConnectionFactory(dataSource, securityContextAccessor)` and pass that. A host that
  registers through `AddMorphDbNpgsql` changes nothing; the factory is registered there, next to
  the `NpgsqlDataSource` it opens from. `PostgresDataService`, `PostgresAggregationService` and
  `MorphQueryBuilder` also no longer take an `ISecurityPolicyService` and an
  `ISecurityContextAccessor`: drop those two arguments. `PostgresBulkOperationService` gains one:
  it takes the `ISecurityContextAccessor` after the data service, to store a job's requester and
  to carry the job out as that caller.
- **`IBulkOperationService` answers a caller; carrying jobs out moved to `IBulkJobExecutor`.** For a
  host that calls the bulk service in process. The members that reach an existing job take the
  project the caller works in — `GetImportJobAsync(projectId, jobId)`,
  `GetExportJobAsync(projectId, jobId)`, `CancelJobAsync(projectId, jobId)`,
  `GetJobProgressAsync(projectId, jobId)` — and answer for the ambient `SecurityContext` by the rule
  described under Security: `null` or `false` for a job of another project or of another caller.
  `ListImportJobsAsync` and `ListExportJobsAsync` return the jobs the caller could fetch, not every
  job of the project. With no ambient context no job is found; set
  `SecurityContext.Service(projectId)` for work that is meant to reach every job of a project.
  `GetStoredExportDataAsync` is replaced by `OpenExportFileAsync(projectId, jobId)`, which answers
  the stored file or, when none is stored, reads the table as the job's requester.
  `GetPendingImportJobsAsync`, `GetPendingExportJobsAsync`, `ProcessImportAsync`,
  `StreamExportAsync` and `StoreExportDataAsync` behave as before and are now members of
  `IBulkJobExecutor`: they find a job by its id alone, for whatever carries jobs out, and are not
  for answering a request. `PostgresBulkOperationService` implements both interfaces and
  `AddMorphDbNpgsql` registers both.
- **`ISecurityContextAccessor.SetContext` accepts `null`,** which clears the ambient context: what
  runs next in that flow has no caller. The accessor MorphDB registers already behaved this way. A
  host that implements the interface itself must accept `null` too — a bulk job that was started
  where there is no caller puts "no caller" back through it once the job's rows are written.
- **`ISecurityPolicyService.EvaluatePoliciesAsync` is removed.** It returned a table's policies as a
  SQL condition for the caller to add to a statement, and three reads — listing or querying,
  aggregating, and the single-record read — added it to theirs. PostgreSQL applies the policies to
  every statement now, so nothing adds a condition any more. A host that called the method to filter
  SQL of its own no longer needs to: open the connection through `MorphConnectionFactory`, for the
  caller the statement is run for, and PostgreSQL applies the table's policies to it. One answer
  changes with this: on a table whose stored policy cannot be translated (see Migration), those
  three reads used to fail with an error for a caller that does not bypass row-level security; they
  now return no rows, as every other read of such a table does.
  (Verified-by: NativePolicyProjectionTests.Start_up_closes_a_table_whose_stored_policy_cannot_be_translated)
- **A hierarchy `orderBy` names declared columns only.** `0.18.1` also accepted a column's
  stored name there, as an in-process caller of these queries saw it in their rows; the rows now
  carry declared names, and so must the order. See Security.

### Added

- **Policies for writes.** `policyType` takes `Insert`, `Update`, `Delete` and `All` beside
  `Select`; the four were refused with `400 VALIDATION_ERROR`. Each is enforced by PostgreSQL, as
  a `Select` policy is, and restricts the command it names — and no other:
  - **`Insert`** — a row the policy does not admit cannot be created: `403 FORBIDDEN`.
  - **`Update`** — a row the policy does not admit is not there to be updated, though it can still
    be read: `404` for an update by id, zero rows affected for a filtered one. And a row cannot be
    updated *into* one the policy does not admit: `403 FORBIDDEN`.
  - **`Delete`** — a row the policy does not admit is not there to be deleted: `404`, or zero rows
    affected.
  - **`All`** — all three, and it hides the rows it does not admit from every read, as a `Select`
    policy does.

  Policies of different types on one table hold at once, each for its own command, so a table can
  let a caller read every row and create or change only its own. A write still returns the row it
  wrote, so a `Select` policy goes on deciding what any write may leave (see Breaking). In process
  the answers are `ForbiddenException`, `NotFoundException` from `UpdateAsync`, `false` from
  `DeleteAsync`, and the affected count of a batch. The master secret is exempt, as from every
  policy. Three things follow from how PostgreSQL applies a policy and are worth knowing:
  - An **upsert** answers to both. The row it proposes must pass the `Insert` policy even when the
    upsert ends up updating an existing row; and if the row it lands on is one the `Update` policy
    does not admit, the upsert is refused (`403`), where an update by id would have answered `404`.
  - On a table created with **soft delete** (`systemColumns.softDelete`), deleting a record by id
    marks the row instead of removing it. A `Delete` policy binds that too, but as a refusal: `403`,
    where a table without soft delete answers `404`. (An `Update` policy binds it as it binds any
    update.)
  - A policy of one type leaves the other commands alone: under an `Insert` policy alone, a caller
    that may not create a row for someone else may still update an existing row into one.

  (Verified-by: NativeWritePolicyTests.Each_policy_type_restricts_its_own_command_on_every_write_path)

### Changed

- **The compose files and `scripts/init.sql` create the role MorphDB now has to connect as** (see
  Breaking). The image's bootstrap superuser
  (`POSTGRES_USER`, now the default `postgres`) is for administration only; `init.sql` creates
  `morph` as the service's login, makes it the database owner, and creates `morphdb_bypass` for
  it. The README quick-start carries the same statements inline, so it is still one file.
- **A policy's condition is answered from an index on the column it compares**, as the condition
  MorphDB used to add to its own queries was: the policy holds the condition alone, and who may pass
  it is a matter of role, not of the expression.
  (Verified-by: NativeRowLevelSecurityTests.A_policy_condition_over_an_indexed_column_is_answered_from_the_index)
- **A role you grant access to MorphDB's tables yourself is not restricted by the policies.** They
  name the login role only. A connection that logs in as the login role without going through
  MorphDB sees nothing a policy guards.
- **A placeholder takes its type from where it stands, as before.** A placeholder used to be
  substituted as a quoted literal, which PostgreSQL typed by its position; it is now read from the
  connection and cast to the type PostgreSQL infers for that same position. `owner_id = {{user_id}}`
  therefore works for a `uuid` column and a `text` column alike, and a placeholder nothing types
  (`{{user_id}} IS NOT NULL`) is text. An absent value is still `NULL`, so a comparison with it
  admits no row.
- **Creating, changing or deleting a policy changes the table in the same transaction.** The stored
  policy and PostgreSQL's policy are written together or not at all, and a policy PostgreSQL cannot
  enforce is refused (`400 INVALID_EXPRESSION`) before anything is stored. Deactivating or deleting
  a table's last policy turns row-level security on that table off again.

- **Renaming a column a policy reads renames it in the policy.** A policy's expression is stored in
  the table's column names. When a column is renamed — by updating its name, or through
  `RenameColumnAsync` — every policy of the table that names it is rewritten to the new name in the
  same transaction, as an identifier: a string literal or a `{{placeholder}}` that reads the same is
  left alone. The rows each caller may read do not change, and the policy can be reconciled and
  updated afterwards like any other. A column cannot be renamed *to* a name a policy of the table
  already uses for something that is not a column — a function, say — because the policy would
  then read that name as the column; the request is answered `400 COLUMN_USED_BY_POLICY`.
  (Verified-by: NativePolicyProjectionTests.Renaming_a_column_a_policy_reads_renames_it_in_the_stored_policy_and_changes_nothing_in_PostgreSQL)

### Fixed

- **Two schema changes to one table run one after the other.** Creating or deleting a table, a
  column, an index or a relation takes a lock on the table, which another change to it waits for.
  The lock was taken in a way PostgreSQL released at once, so concurrent changes to one table were
  never serialized; it is now held until the change is done. A relation locks both of its tables in
  a fixed order, and a table related to itself once.
  (Verified-by: AdvisoryLockManagerTests.A_held_lock_is_not_taken_again_until_its_handle_is_disposed)
- **A hierarchy query that names no columns returns rows.** The `ancestors`, `descendants`,
  `subtree` and `path` routes — which never name columns — and an in-process
  `HierarchyQueryRequest` with `Columns` left unset failed with `An item with the same key has
  already been added. Key: depth` (`400 INVALID_ARGUMENT` over HTTP): the query returned its
  computed `depth` column twice, and `path` twice for the path to the root. Naming the columns was
  the only way to get an answer. The computed columns are now returned once either way, and a
  record's `data` — on these routes and on `siblings` — carries the table's logical column names
  and no `project_id`, as a row read through any other route does.
- **Renaming a column is one transaction.** `RenameColumnAsync` renamed the physical column and
  then updated its metadata in separate steps, so a failure in between left the metadata naming a
  column PostgreSQL no longer had. The physical rename, the metadata and the policies that name the
  column now change together or not at all.
- **Redefining a materialized view keeps its unique index.** Changing the definition of a
  materialized view dropped and recreated it without the unique index it was created with, so a
  later concurrent refresh failed. The view is replaced in one transaction, index included; if the
  new definition is refused, the old view is still there.
- **An update that finds no record answers "not found" on every route.** `PATCH
  /api/data/{table}/{id}` and GraphQL `updateRecord` read the record first and answer not-found
  when the read finds nothing — but when the update itself then found no row, they answered `400
  VALIDATION_ERROR`. That took a record deleted between the two steps; with an `Update` policy it is
  the ordinary answer for a row the caller may read and not change. Both now answer as for a record
  that does not exist (`404 RECORD_NOT_FOUND`; `errorCode` `NOT_FOUND`). OData `PATCH` answered
  `400` for any entity that was not there, and now answers `404`, as its `GET` and `DELETE` do. A
  `finalize` of such a row answers `not_found` as well.

### Migration

In order, for a deployment coming from 0.18:

1. **Before upgrading**, list each table's policies and delete or deactivate any `Insert`,
   `Update`, `Delete` or `All` policy that was never meant to hold — they start to (below). If
   backups run `pg_dump` as the role MorphDB connects as, move them to an administrative role.
2. **Give MorphDB a role of its own** if it connects as a superuser — it will not start as one
   (below) — and remove `Multiplexing=true` and `No Reset On Close=true` from the connection
   string if either is set.
3. **Start the new version and read the log of the first start.** It names any stored policy
   that could not be handed to PostgreSQL, and any materialized view that reads a table with a
   policy; both leave something closed until dealt with (below).
4. **Afterwards**, request again any bulk job that was pending or unfinished across the upgrade.

A database created from the compose files before this release was reached through the bootstrap
superuser (`POSTGRES_USER: morph`), which PostgreSQL does not let you demote. Hand it to a service
role once, with the new [`scripts/migrate-to-service-role.sql`](scripts/migrate-to-service-role.sql)
— it changes ownership only, touches no data, and is safe to run again:

```bash
docker compose exec -T postgres psql -U morph -d morphdb \
  -v service_role=morphdb_service -v service_password='<password>' \
  < migrate-to-service-role.sql
```

Then set `ConnectionStrings__MorphDB` to `Username=morphdb_service;Password=<password>`, keep
`POSTGRES_USER` as it was, and start the new image. The script also creates `morphdb_bypass` and
grants it to the service role. A development volume can instead be recreated with
`docker compose down -v`. For a database you provision yourself — already on a role of its own, or
on a managed PostgreSQL — run `CREATE ROLE morphdb_bypass NOLOGIN; GRANT morphdb_bypass TO <login
role>;` as an administrator; see "Database role" in the README.

**Policies already stored are handed to PostgreSQL on the first start.** Nothing has to be run. For
every table that has a stored policy, start-up creates the matching PostgreSQL policies; later
starts find them in place and change nothing. A stored policy that cannot be translated — one that
names a column the table no longer has, for instance — does not stop the service and is not left
unenforced: it admits no row, so what it applies to is refused to everyone but the master secret
until the policy is corrected or deleted — the whole table, to be read or written, for a `Select`
or `All` policy; the one command for an `Insert`, `Update` or `Delete` policy — and a warning naming
the table, the policy and PostgreSQL's reason is logged at every start. Check the log of the first
start for such warnings.

**Policies for writes that are already stored start to hold.** Versions before 0.17 accepted
`Insert`, `Update`, `Delete` and `All` policies and enforced none of them on a write; 0.17 and 0.18
refused new ones and left the stored ones in place. All of them are handed to PostgreSQL on the
first start with the rest, and from then on they restrict what their type names (see Added). Before
upgrading, list each table's policies (`GET /api/security/policies/{tableName}`) and delete or
deactivate any that was never meant to be enforced.

**Bulk jobs.** Start-up adds a `requested_by` column to the two tables that hold bulk jobs; nothing
has to be run. A job created before the upgrade has no requester recorded. If it is still pending
it runs as nobody — see Breaking. Pending or finished, it can be reached only with the master
secret: for every other caller its status, its cancellation and the download of its file answer
`404 JOB_NOT_FOUND`, and it is absent from the listings. Request it again. A deployment that
enforces no secrets has no caller that can reach such a job over the API; one that is still pending
is carried out all the same.

**A materialized view over a table that has a policy.** Earlier versions let one be created, and
its copy was filled past the policy. Start-up drops nothing, but logs a warning for each such pair —
naming the view, the table and the policy — at every start for as long as the pair exists, and
reading or refreshing that view is refused (`400 INVALID_OPERATION`). Check the log of the first
start. To clear a pair, delete the materialized view and, if its rows are still wanted, create a
plain view with the same definition, which shows each caller only the rows that caller may read; or
delete or deactivate the policy, if the table was not meant to have one — the view can then be read
and refreshed again.

**Connecting to the database directly.** PostgreSQL now applies policies to the service role itself,
so a `psql` session logged in as that role sees no row of a table that has a policy. For
maintenance in such a session, run `SET ROLE morphdb_bypass;` first. `pg_dump` and a restore of
its output do not work as the service role on a table that has a policy (`query would be affected
by row-level security policy`), with or without that role: run both as an administrative role —
a superuser, or a role with `BYPASSRLS` — which is the kind of role MorphDB itself must not be.

### Internal

- Every connection is opened through one factory, which writes a security context to the
  connection's session before handing it out: `morphdb.project_id`, `morphdb.user_id`,
  `morphdb.role`, `morphdb.email`, `morphdb.is_authenticated` and `morphdb.claims`, and — in the
  same statement — the role: `morphdb_bypass` for a caller that bypasses row-level security, the
  login role otherwise. A statement run for a caller carries that caller's context; one run for
  MorphDB's own bookkeeping — metadata, schema changes, jobs, audit — carries no caller and stays
  the login role, which owns everything it creates. The PostgreSQL policies described under
  Security read these settings. The
  triggers behind change notifications are now installed over the service's connection pool rather
  than a data source built per call.
- On a table with a policy MorphDB sets `ENABLE` and `FORCE ROW LEVEL SECURITY` and creates one
  permissive policy, `morphdb_allow`, and one restrictive policy per stored policy `TO` the login
  role, named `morphdb_p_<policy id>_<hash>`; the hash follows the command, the role and the
  expression, so a changed policy — or a deployment moved to another login role — gets new native
  policies at the next start. The stored policy's type is the command: `FOR SELECT USING (…)`,
  `FOR INSERT WITH CHECK (…)`, `FOR UPDATE USING (…) WITH CHECK (…)`, `FOR DELETE USING (…)`, and
  `FOR ALL USING (…) WITH CHECK (…)`, each with the same expression in every clause it has. A
  `Delete` policy on a table with soft delete has a second native policy, `FOR UPDATE`, that checks
  a row left marked as deleted. These are derived from the stored policies and rebuilt from them at
  start-up — a change made to them by hand does not last. A policy of your own on the same table, under any other
  name, is left alone. The hash is taken over the physical column names: after `RenameColumnAsync`,
  which renames the physical column too, PostgreSQL's policy goes on enforcing unchanged, and the
  next reconcile of the table (its next policy change, or start-up) replaces it with the same policy
  under its new name.
- The reads that used to add a policy to their own WHERE clause no longer do. PostgreSQL's
  enforcement is the only one, and it is the same for every statement.
- The two bulk job tables have a `requested_by` column: the security context of the request that
  created the job — project, user id, role, e-mail, whether it was authenticated, whether it
  bypasses row-level security, and claims — as JSON, or `NULL` for a job requested without a caller.
  It is what the job's connections carry while the table is read or written, and what a request for
  the job is compared with; a job's status and listing do not return it.

## 0.18.1

A hotfix on `0.18.0`, carrying only the fixes below. Upgrade from `0.18.0` by changing the image tag
or package version; nothing else changes.

### Security

- **The hierarchy routes' `orderBy` reached SQL as written.** `GET /api/hierarchy/{table}/{id}/descendants`
  and `.../subtree` appended the `orderBy` query parameter to the query's `ORDER BY` unparsed, so the
  text a caller sent ran as SQL — with the service's database role. It is now read as comma-separated
  `column [asc|desc]` terms over the table's stored columns (by declared name, or by the stored name
  these routes return) and system columns, the same parser lookups and rollups use; anything else is
  a `400` naming the problem. An order over columns keeps working.
- **A bulk job was reachable from any project by its id.** Job status, progress, cancel and export
  download looked a job up by its id alone, so a request naming another project could read, cancel or
  download it — and an export's file holds that table's rows. A job is now reached only from the
  project it belongs to; from any other project it is answered as an unknown id (`404`).

### Fixed

- **The hierarchy routes' table metadata now carries its columns**, which the `orderBy` check reads.

### Dependencies

- **ASP.NET Core packages `10.0.12` → `10.0.13`** (`Microsoft.AspNetCore.SignalR.Client`,
  `Microsoft.AspNetCore.Authentication.JwtBearer`, `Microsoft.Extensions.Caching.StackExchangeRedis`,
  and the test host). `10.0.12`'s `Microsoft.AspNetCore.SignalR.Common` carries a high-severity
  denial-of-service advisory (CVE-2026-70159), which `MorphDB.Client` passed on to every consumer —
  a build that treats audit warnings as errors stopped restoring. The image's runtime comes from the
  `aspnet:10.0` base and is rebuilt with it.

## 0.18.0

A minor release for writers that build or rebuild a lookup's target table. A lookup may now name a target
that cannot answer it yet (`"whenTargetMissing": "null"`) — a table not created, or without the columns
the lookup names: it reads `null` until the target answers, and a target dropped and created again reads
`null` in between instead of failing the read. The default
is unchanged. Also: an unknown rollup aggregation is refused instead of counting, and the `0.17.0`
client's `null` derived-column settings are no longer sent.

### Added

- **A lookup may name a target that cannot answer it yet.** With `"whenTargetMissing": "null"` the
  lookup is accepted while its target table is absent — or present without the read, matched or ordering
  column — and reads `null` until the target answers, then reads it as usual; a target dropped and
  created again reads `null` in between instead of failing the read. The default, `fail`, keeps the
  `0.17.0` behaviour. A relation column the table lacks, or an order that is not a column list, is
  refused either way. The client's `LookupConfig` carries `WhenTargetMissing`, and a lookup
  read back names it (`"fail"` when not set).

### Fixed

- **An unknown rollup aggregation is refused.** A name outside the documented list used to be stored
  as `count`, so a typo declared a column that silently counted rows; it is now a `400` naming the
  value.

- **A column request without a derived column sends the same body as before.** The `0.17.0` client wrote
  `"lookup": null`, `"rollup": null` and `"formula": null` into every column it declared; unset ones are
  now left out.

## 0.17.0

A minor release about derived columns and the reads around them. A lookup, rollup or formula column now
reads like a stored column through every route — filtered, ordered, grouped, aggregated, and carried by a
single-record read — and a formula produces a value for the first time. A lookup matches any target column
(`matchColumn`) and chooses among several matches (`orderBy`). A derived column is checked when declared by
planning the read that computes it. Row-level security now binds single-record reads and policies that name
columns. Breaking: lookup `onDelete`/`allowMultiple`, write-type policies and column encryption are removed,
`policyType` answers as a name, and a rollup's target must exist when the rollup is declared (see Changed).

### Changed

- **Column encryption is removed.** It never round-tripped — a non-text column could not hold the
  ciphertext, reads returned it undecrypted, and rotation saw no encrypted column — and since `0.16.0`
  a configuration that would encrypt was refused at startup. Gone: the five
  `/api/security/encryption/*` routes, the `Encryption` settings, the encryption and key-rotation
  services, and the column metadata's `is_encrypted` flag (dropped from an existing control plane at
  start). Encrypt storage at the PostgreSQL or disk level; a service still configured with
  `Encryption:MasterKey` refuses to start and says why.

- **A lookup matches any target column and reads one row.** The new `matchColumn` names the target
  column the relation column's value is matched against (default: the target column of the relation
  declared on the relation column, else `_id`), and `orderBy` chooses among several matches (default:
  `_id asc`). A lookup is computed as a subquery, so several matches never repeat a row. The relation
  column no longer has to be a `uuid` or integer — the two columns only have to be comparable.
- **Lookup `onDelete` and `allowMultiple` are removed.** Both were stored and never read by anything.
- **The .NET client declares and reads derived columns**: `CreateColumnRequest`/`AddColumnRequest` take
  `Lookup`, `Rollup` and `Formula`, and `ColumnInfo` carries them.

- **A lookup or rollup column is checked when declared**, by planning the read that computes it (as a
  formula already is): a target table or column that does not exist, a rollup filter or order naming
  something the target lacks, an order that is not a `column [asc|desc]` list, or a filter value with
  no literal form is refused with `400 INVALID_EXPRESSION`. A rollup's target must therefore exist
  before the rollup is declared. A table may name itself as a lookup's or rollup's target.

- **A formula that cannot be computed is refused when declared.** Its expression is parsed, translated
  and planned against the table at declaration; an unknown column or function, a reference to another
  lookup, rollup or formula column, or an expression PostgreSQL cannot type is refused with
  `400 INVALID_EXPRESSION` (a table declared with one is not created). A formula stored before this
  check that cannot be computed fails the read that needs it, naming the column, instead of reading
  as `NULL`.
- **A lookup, rollup or formula column cannot narrow a bulk update or delete** — it is computed by
  reads; such a filter is refused with `400 VALIDATION_ERROR` instead of failing in the database.

- **Only `Select` row-level security policies can be created.** `Insert`, `Update`, `Delete` and `All`
  are refused with `400 VALIDATION_ERROR`: no insert, update or delete has ever consulted a policy, so
  such a policy was stored and silently never applied. Policies already stored keep their current
  effect (an `All` policy restricts reads).
- **`policyType` travels as its name.** Requests may send `"Select"`, as the documentation always
  showed (the number is still read); responses now carry the name instead of the number.

### Fixed

- **A relation's target names are read back.** Loading a table's relations never selected the target
  table's and column's names, so every relation read as targeting `_id` of a table named by its id —
  a lookup over a declared relation therefore matched the wrong column.

- **A rollup's order and filter value no longer reach SQL as the declared text.** The `orderBy` of a
  `stringConcat`/`arrayValues` rollup was pasted into the statement verbatim, and a filter value was
  written as raw text — a string sent as JSON arrived unquoted. The order is now parsed into columns
  and directions, and a value is rendered as a literal of its type or refused.
- **A filtered rollup works.** The filter's column was emitted in its declared name instead of the
  table's column name, so a rollup with a filter failed every read of its table.
- **A lookup or rollup that cannot be computed is no longer dropped silently.** One whose target did
  not resolve was skipped, so the column vanished from every row without a word; it is refused when
  declared, and one stored before this check fails the read that needs it, naming the column.

- **A single-record read honours row-level security.** `GET /api/data/{table}/{id}`, GraphQL `record`
  and OData `/{entitySet}({key})` read a row by its own statement and never applied the table's
  policies, so a row a policy hid from every list was returned by id. A single record is now the query
  narrowed to its id: a hidden row answers `404` (GraphQL `null`), and the row also carries its lookup,
  rollup and formula values, which the single read used to leave out.
- **A policy that names a column works.** Policies are written in the table's own column names, and
  those reached SQL unchanged while the table's columns have generated physical names — so any policy
  naming a column made every list and aggregate of the table answer `500`. Policies are now rewritten
  to the physical names, qualified by the name the query gives the table.
- **A policy that cannot run is refused when registered.** A predicate naming a column the table lacks,
  a missing function, or an untypeable comparison is checked against the table when the policy is
  created or updated and refused with `400 INVALID_EXPRESSION`, instead of being stored and failing
  every read.

- **A table with a lookup or rollup column can be read.** Every read of such a table answered `500`: the
  lookup JOIN and the rollup expression name the queried table `base_table`, and the query never gave the
  table that alias in `FROM`, so PostgreSQL refused the statement — declaring a single lookup or rollup
  column made the whole table unreadable. Rows now carry the derived value (a lookup reads null when the
  row references nothing).
- **A lookup, rollup or formula column filters, orders, groups and aggregates like a stored column.**
  These columns were computed only where a SELECT list named them, so a filter, an order, a grouping or
  an aggregate on one — on a list, `POST /query`, `POST /aggregate`, or an OData `$filter`/`$orderby` —
  answered `500`. A table with derived columns is now read through a derived table that computes them
  by name, and every clause reads them from it.
- **A formula column has a value.** No formula ever produced one: its syntax tree lost every child on
  the way to the SQL translator, which then emitted `NULL` without a word, and the expression named
  the table by an alias the query did not use. A table whose only derived column was a formula could
  not be listed at all (`500`).

## 0.16.0

A minor release. The data routes take `offset`, so a query can start at any row. `MorphDB.Client` is trim and
Native AOT compatible — every request and response goes through generated serialization metadata, with request bodies
unchanged. Two behavior changes: a record value of a type that is not JSON-shaped now throws `NotSupportedException`
in the client, and a server configuration that would encrypt columns is refused at startup, because column encryption
does not round-trip (see Fixed).

### Added

- **A query can start at any row.** The data routes (`GET /api/data/{table}`, `POST
  /api/data/{table}/query`) take `offset` — rows to skip — instead of `page`, so a slice need not start on a
  page boundary; the engine always skipped by count, and only the routes did not let a caller say so. The
  response's `pagination` carries `offset` when the request gave one, and `hasNext`/`hasPrevious` follow
  it. Below zero, or beside a `page` other than 1, it is refused (`400 VALIDATION_ERROR`).
  `QueryRequest.Offset` in the client.
- **`MorphDB.Client` is trim and Native AOT compatible.** The package declares `IsAotCompatible`, and
  every request and response is serialized through compile-time generated metadata instead of reflection,
  so a host that trims or publishes as Native AOT gets no trim or AOT warnings from the client and the
  same behavior as any other host. The real-time hub's payloads go through the same metadata. Request
  bodies are byte-for-byte what they were.

### Changed

- **A record value must be a JSON-shaped value.** Values in a record dictionary, a batch or transaction
  operation's `Data`, and an aggregate filter's or having condition's `Value` are written as before when
  they are strings, characters, booleans, numbers (any integral or floating-point type, `decimal`, and
  enums as their underlying number), `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `TimeSpan`,
  `Guid`, `byte[]` (base64), `JsonElement`, `JsonDocument`, `JsonNode`, dictionaries with string keys,
  or lists of these. Any other type — an arbitrary object, whose public properties used to be
  serialized by reflection, or a dictionary whose keys are not strings — now throws
  `NotSupportedException` naming the type.

### Fixed

- **A configuration that would encrypt columns is refused at startup instead of failing every write.**
  Column encryption does not round-trip: with a master key and `EncryptAllByDefault` (the default), every
  write to a table with a non-text column — the system `_version` column included — answered `500`, a text
  column read back as ciphertext, a filter on it matched nothing, and rotation and validation reported no
  encrypted column. The service now refuses that configuration when it starts, naming the reason. A key
  with `EncryptAllByDefault` off encrypts nothing and is still accepted. The API reference's "Column
  encryption" section now says the feature is not available rather than describing it as working.

## 0.15.0

A minor release. The aggregate query gains `ARRAY_AGG` — which rows a count is made of, in the same
statement as the count — and the client's descending aggregate order now reaches the server. Packages
carry the license text, and the release workflow can recover a release push that failed before
publishing. No breaking change.

### Added

- **`ARRAY_AGG`: which rows a count is made of.** The aggregate query (REST `arrayAgg`, GraphQL
  `ARRAY_AGG`, `AggregationColumn.ArrayAgg` in the client) returns each group's values of a column as one
  array in ascending order — of the column itself, or of another column named in `orderBy` — optionally
  only the first `limit` of them. Read in the same statement as a `COUNT` beside it, the count and its
  rows cannot disagree. `limit` or `orderBy` on another function, `orderBy` with `distinct`, or
  `ARRAY_AGG` without a column, is refused with `400`.

### Fixed

- **A descending aggregate order from the client is descending.** `DataClient.AggregateAsync` sent
  `AggregationOrderBy.Descending` as `descending`, a field the service does not read, so every ordered
  aggregate came back ascending. It now sends `direction`.
- **The client refuses an aggregate function it cannot send.** `DataClient.AggregateAsync` mapped an
  unknown `AggregateFunction` to `count` and sent that; it now throws. The server-side query builder's
  aggregate expression did the same with the bare column; it now throws too.
- **Packages carry the license text.** `MorphDB.Client`, `MorphDB.Core` and `MorphDB.Npgsql` now ship
  `LICENSE` at their root beside the `Apache-2.0` license expression, so redistributing a package carries
  the license copy the license requires and tooling that collects third-party notices finds the text.

## 0.14.0

A minor release with breaking changes. A request scoped to a project that was never created or has been
deleted is now refused with `404 PROJECT_NOT_FOUND` on every project-scoped surface — until now a mistyped
or deleted project id could still create tables and read and write rows. The schema history and changelog
routes, which answered `500` on every call, work again. A custom implementation of `IProjectRepository` or
`IChangeLogger` has to follow their signature changes.

### Changed

- **Projects**: every project-scoped request — the schema, data, views, webhooks, aggregation, batch,
  bulk, hierarchy and transaction routes, GraphQL, and OData — answers `404 PROJECT_NOT_FOUND` when
  `X-Project-Id` names a project that was never created or has been deleted, before the request does
  anything (on GraphQL, an error with that code and no data), and the real-time hub refuses such a
  connection. Until now only a request
  that failed to find a table was answered that way; creating a table did not look the project up, so a
  mistyped or deleted project id could still create tables and read and write rows. Create a project
  with `POST /api/projects` before scoping requests to it. A delete takes effect at once on the instance
  that handled it, and within ten seconds on any other instance serving the same database.
  (Verified-by: ProjectScopeContractTests.A_deleted_project_is_refused_on_the_routes_it_used_to_answer)
- **`MorphDB.Npgsql`**: `IChangeLogger.GetChangelogAsync` takes the project id as its first argument and
  returns that project's changes only. A custom implementation of the interface has to add it.

### Added

- **`MorphDB.Core`**: `IProjectRepository.ExistsAsync` — whether a project exists and has not been
  deleted. A custom implementation of the interface has to add it.

### Fixed

- **Schema**: `GET /api/schema/tables/{name}/history` and `GET /api/schema/changelog` answered `500` on
  every call. Both now answer. The changelog lists the current project's changes only — it read the log
  across every project — and no change carries a physical table or column name any more, including
  changes recorded by earlier releases.
  (Verified-by: SchemaChangelogApiTests.The_changelog_lists_this_projects_changes_and_no_other_projects)
- **Docs**: `docs/ARCHITECTURE.md` described each project as a PostgreSQL schema holding its own tables.
  Project tables live in one shared schema, told apart by a `project_id` column and row-level security;
  the per-project schemas hold the audit log, and the data schema is created but unused.

## 0.13.1

A patch: `isnull` and `isnotnull` filters, which the .NET client already offered, now work against the
server, and `IMorphQuery.Where` no longer drops a condition it does not apply.

### Fixed

- **Data**: `isnull` and `isnotnull` are accepted as filter operators (`?filter=closedAt:isnull`), on the data
  query, bulk delete and bulk update, and in aggregation and rollup filters. `MorphDB.Client` has offered
  `FilterOperator.IsNull` and `IsNotNull` all along, but the server answered them `400`. Both take no value;
  a value after them is refused with `400`.
- **`MorphDB.Core`**: `IMorphQuery.Where` dropped a condition whose operator it did not apply (`IsNull`,
  `IsNotNull`, `In`, `NotIn`, `Between`), so the query returned more rows than asked. `IsNull` and `IsNotNull`
  now apply; `In`, `NotIn` and `Between` throw `NotSupportedException` — use `WhereIn`/`WhereNotIn`. A
  `HAVING` condition with an operator it did not know was compared with `=` instead; it now applies `isnull`
  and `isnotnull` and refuses the rest.

## 0.13.0

A minor release with breaking changes, and fixes that change what earlier releases wrote. Check your data
if you used either of these on 0.12.3 or earlier: a bulk delete (`DELETE /api/batch/data/{table}`) with
more than one filter condition removed every row the **first** condition selected; a bulk update
(`PATCH /api/batch/data/{table}`) with a filter could write the filter's value instead of the one in
`data`. A query with several conditions answered wider than asked, and a secret confined to one project
could manage other projects through routes that name the project in their path. `filter` now takes one
condition per parameter, and `MorphDB.Core`'s `ISchemaNameResolver` names schemas for new projects only.

### Security

- A secret confined to one project could reach other projects through the routes that take the
  project from their path rather than the `X-Project-Id` header: it could read, rename and delete
  another project, read its statistics, health and audit log, list every project, and create new
  ones. Confinement now holds on those routes too — another project's id or slug is answered
  `403 FORBIDDEN`, and listing returns only the secret's own project. Creating, renaming and deleting
  projects now takes the master secret: an issued secret that created or managed projects is answered
  `403 FORBIDDEN`. Deployments without a master secret are unaffected.

### Fixed

- **Data**: a query with several `filter` parameters applied only the first. The .NET client — and so
  every caller using it — sends one parameter per condition, and the endpoint read a single string, so
  every further condition was dropped and the answer came back wider than asked, with `200`. Every
  condition now applies. The same held for `DELETE /api/batch/data/{table}`: a bulk delete with two
  conditions deleted every row the first one selected.
- **Data**: a bulk update (`PATCH /api/batch/data/{table}`) wrote the value its filter compared against
  instead of the value in `data` whenever the two shared a parameter slot — its SET and WHERE
  parameters were numbered from the same counter. They are now named apart.
- **Data**: `contains`, `startswith` and `endswith` matched `%` and `_` in the value as wildcards, so
  `contains:a_b` also found "axb". They now match the value literally on the data, aggregate and view
  endpoints, and on views they now ignore case as they already did elsewhere.
- **Data**: a malformed condition in a bulk update or delete was skipped, widening what was written; it
  is now refused with `400`, as the data query already did. Filter values are read with the invariant
  culture on the server, and the .NET client writes them the same way (instants with their offset), so
  a decimal or an instant means the same whatever culture either side runs in.
- The service no longer exits at startup when it reaches a PostgreSQL that is still starting up. The
  startup wait retried an unreachable database but treated every answer from the server as final,
  including `57P03` ("the database system is starting up"), which a server gives while it restarts —
  as the official image does once after running its init scripts. That answer, and the other answers
  Npgsql marks transient, are now waited out within the same 60-second window; bad credentials, a
  missing database and schema faults still stop startup at once.
- The PostgreSQL health checks in `docker-compose.yml`, `docker-compose.test.yml`, the README's compose
  example and `scripts/start-dev.ps1` ask over TCP. Asked over the Unix socket they reported the
  database ready while the image was still running its init scripts on a socket-only server that
  restarts afterwards.

### Changed

- `filter` is one condition per parameter: a comma no longer separates conditions inside one value
  (it could not be told apart from a comma in the value). Repeat the parameter instead — which is what
  the .NET client already sends. `PATCH /api/batch/data/{table}` takes `filter` as a list of conditions
  instead of one string.
- A new project's schemas are named from its whole id (`p_<32 hex digits>_sys` / `_dat`) instead of
  its first eight hex digits, so ids that share those digits — UUIDv7 ids created within about a minute
  of each other, for one — are separate projects rather than a failed create. Existing projects keep
  their schemas: every operation (provisioning, deletion, statistics, health, audit) now reads the names
  recorded with the project instead of recomputing them from the id, so nothing in a deployed database
  is renamed.
- **Breaking (`MorphDB.Core`)**: `ISchemaNameResolver` names schemas for a new project only —
  `GetSchemaNames` becomes `NameSchemasForNewProject`, and `GetSystemSchema`, `GetDataSchema`,
  `QualifyDataTable` and `QualifySystemTable` are gone, since a name computed from an existing project's
  id can be wrong for it. Read a project's schemas with the new `IProjectRepository.GetSchemaNamesAsync`.
  `TryParseSchemaName` now recovers an id only from a whole-id name; for an eight-digit name it returns
  `false` instead of a made-up id. `ISchemaLayerService.ListManagedSchemasAsync` reports each schema's
  real project id from the project records. `PostgresSchemaLayerService` takes an `IProjectRepository`,
  and `PostgresAuditService` no longer takes an `ISchemaNameResolver`.
- `MorphDB.Client` no longer packs on every build (`GeneratePackageOnBuild`); like `MorphDB.Core` and
  `MorphDB.Npgsql`, it is packed only by `dotnet pack`, which the release workflow runs after the
  build. The package's contents are unchanged. Packing on build left a package in `bin/` on every
  `dotnet build` and `dotnet test`, and made a single `dotnet pack -o` on a clean tree fail with NU5026.

## 0.12.3

A patch: no surface moves. The packages now carry their XML documentation (and `MorphDB.Core` and
`MorphDB.Npgsql` a readme), the client quick start compiles as written, and the Docker release no longer
republishes a version already in the registry.

### Added

- The packages carry their XML documentation, so an IDE shows each member's comment from the package.
  `MorphDB.Core` and `MorphDB.Npgsql` also carry a readme, so their registry pages say what they are
  for (embedding the engine) and point a server client to `MorphDB.Client`.

### Fixed

- The `MorphDB.Client` quick start compiles as written: it now imports `MorphDB.Client.Models`, names
  the unique-column flag `Unique` (the property is not `IsUnique`), and its subscription example awaits
  work of its own instead of an undefined `store`. CI compiles it against freshly packed packages.

### Changed

- The Docker release no longer republishes a version that is already in the registry. A push that
  changed `Directory.Build.props` without changing `<Version>` used to rebuild that version from the
  pushed commit and move its image tags onto code never released under that number; the release now
  checks the registry first, publishes nothing when the tag exists, and fails rather than guesses when
  the registry cannot be asked. The NuGet release was already idempotent.
- The GraphQL schema no longer takes descriptions from XML documentation files. None came from there
  before, because no documentation file was produced; with the packages now carrying one, leaving it on
  would have added a description to the published schema. The served schema is unchanged.

### Dependencies

- `HotChocolate.AspNetCore` and `HotChocolate.Data` to 16.6.7 (patch). The served schema is unchanged.
- `Moq` to 4.21.0 (tests only; its only dependency is still `Castle.Core`).

## 0.12.2

A patch: no surface moves. It states in the README and the architecture notes that PostgreSQL is
the only engine the embedded mode runs against, and carries a round of dependency patches with no
behavior change.

### Docs

- README ("Which package") and `docs/ARCHITECTURE.md` now say what "embedded" means: running the
  engine in-process with no server in front, against PostgreSQL. The previous wording ("with no
  provider", "against its own database") read as if `MorphDB.Core` were an interface for plugging in
  another storage engine. It is not: PostgreSQL is the only engine, by design.

### Dependencies

- `StackExchange.Redis` to 3.3.1. 3.2.15's behavior changes are to connection groups, Sentinel and
  cluster topologies, and `IServer.Execute`; 3.3.0 adds server-native maintenance notifications,
  which the release states are opt-in and which nothing here opts into; 3.3.1 changes which host
  name is sent for TLS SNI to endpoints discovered at runtime in a cluster. The schema cache holds a
  single `ConnectionMultiplexer` to one configured endpoint and uses none of it. No behavior change.
- The OpenTelemetry packages to 1.19.1 where the core line has it — the API, the hosting extensions
  and the OTLP exporter — and the Prometheus exporter to its matching `1.19.1-beta.1`; the three
  instrumentation packages ship on their own line and stay at 1.19.0. The 1.19.0 round is allocation
  reductions, an added `AlwaysRecordSampler`, and fixes to histogram bucket scaling, wildcard name
  matching, lazy logger-provider builds and `tracestate` parsing; 1.19.1 fixes an exception, and a
  related memory exhaustion, when a provider is built with many wildcard source or meter patterns.
  No instrumentation this project registers changes shape.
- `Dapper` to 2.1.89. The release fully strong-name signs the assemblies on every platform and suppresses
  trim and AOT diagnostics in its fallback paths; no query path changes.
- `System.IdentityModel.Tokens.Jwt` to 8.23.0. A minor of the same line; token validation here uses
  the standard parameters and the suite passes unchanged.
- `Microsoft.NET.Test.Sdk` to 18.10.1 (tests only).

## 0.12.1

A patch: no surface moves. It carries two dependency patches and runs the Node.js 24 majors of the
actions the workflows already used. The downstream pair line now names Formbase `0.10.1`, whose
release moved that project onto the `0.12.x` line.

### Dependencies

- `Polly` to 8.8.0 and `StackExchange.Redis` to 3.2.1. Polly's release adds
  `EnableReloadsWithMonitor()` and changes what `FaultGenerator` returns when it generates no fault —
  neither is used here. The Redis patch fixes a buffer-size assumption in its writer. No behavior
  change.

### Internal

- The CI and release workflows run the Node.js 24 majors of the actions they use (`actions/checkout`
  v7, `actions/setup-dotnet` v6, `actions/setup-node` v7, `actions/upload-artifact` v7,
  `codecov/codecov-action` v7, `docker/build-push-action` v7, `docker/login-action` v4,
  `docker/setup-buildx-action` v4). The Node.js 20 majors ran only because the runner forced them
  onto Node.js 24; no input any step passes changed meaning.

## 0.12.0

A minor on the `0.11.x` line — the first release cut from `main` since `0.11.1` shipped as a
hotfix, so `main`'s declared version catches up with what is published. Four things break, all on
the real-time and export surfaces, and each removes a member that no code path ever honoured: a
webhook delivery is camelCase like every other response, an export request has no `filter` or
`orderBy`, the `Subscribe` hub method takes one argument, and the .NET client's
`ChangeNotification` drops the never-set `OldData`. The larger share of the release is fixes to
the real-time path — a row wider than a NOTIFY payload, out-of-order broadcast, the .NET client's
subscription that never fired — and to the reference, which now describes the surface the server
actually has. What a `0.11.x` client can still do against this server is in `docs/COMPATIBILITY.md`.

### Breaking

- **A webhook delivery's fields are camelCase.** The delivery payload was the one surface in this
  API that serialized `snake_case`; a receiver read `record_id` where every other response names
  `recordId`. The naming was explained by the receiver being a third-party endpoint rather than a
  client of this API, which is true and still does not make one API worth two conventions. The
  payload now serializes with the same camelCase policy as the rest of the surface — `record_id`
  becomes `recordId`, and the other four field names are unchanged because they are single words.
  **Wire change**: a receiver that reads `record_id` must read `recordId`. It lands in the same
  release as the `previous` removal below, so a receiver adjusts to the payload once rather than
  twice.
- **An export request has no `filter` or `orderBy`.** The three export request bodies (CSV, JSON,
  XLSX), the .NET client's option types and the core option records declared both members, and no
  export ever applied either — an export was always the whole table in storage order, so a caller
  who sent a filter received an unfiltered file and no signal. The members are gone; a body that
  still names one is refused at the request as an unknown member (`400`, listing the supported
  members), which is the same answer every other request body already gives. An export is the
  whole table; there is no export-shaped replacement for a subset. To work with a subset, page it
  through `GET /api/data/{table}?filter=...` and assemble the file yourself — that route does
  filter, and always has (Verified-by: DataApiTests.Query_WithFilter_ShouldReturnFilteredResults).
- **The `Subscribe` hub method takes one argument.** It declared a second, optional
  `SubscriptionOptions` — a filter, a field list and an include-data flag — that every subscribe
  call stored and no broadcast ever read. SignalR binds an invocation by argument *count*, and no
  wire protocol carries a C# default, so the only effect the parameter ever had was to make the
  one-argument call every client SDK and this project's own documentation describe fail at the
  binder. The parameter and the options type are gone from the hub and from the .NET, TypeScript
  and Python clients; `subscribe` there now takes a table name and a callback. A subscription was
  already per table and nothing narrower — no filtering behaviour is lost, because none existed.
- **`ChangeNotification` in the .NET client loses `OldData`, and its `RecordId` is nullable.** `OldData`
  was documented as the row before an update and was never set — no event carries a before-image —
  so a consumer reading it always saw `null`; it is gone rather than kept as a field that lies.
  `RecordId` is `Guid?`, as it is on the event, instead of a `Guid` that read `Guid.Empty` whenever
  no id was carried. Code that references `OldData`, or assigns `RecordId` to a non-nullable `Guid`,
  stops compiling until it is adjusted; nothing that compiled ever observed a different value, since
  the client's real-time callback had never been invoked (see Fixed).

### Added

- **`RealtimeClient.SubscribeAsync` accepts a task-returning callback.** A second overload takes
  `Func<ChangeNotification, Task>` alongside the existing `Action<ChangeNotification>`, the same
  pair SignalR's own `HubConnection.On` offers. An `async` lambda now binds to it, and the client
  awaits each delivery before dispatching the next — so a callback that writes each change
  somewhere can await that write and rely on the order, and an exception it throws is observed
  rather than lost. The `MorphDB.Client` README's real-time example, which passed an `async`
  lambda to the `Action` overload and so compiled as `async void`, now shows both forms
  (Verified-by: RealtimeClientTests.An_async_callback_is_awaited_before_the_next_change_is_delivered).

### Deprecated

- **The Python and TypeScript clients under `sdk/` are archived.** They were reference
  implementations that no workflow ran; measured against the server they document, 4 of their 11
  documented methods worked. Rather than carry a second and third client contract that nothing
  verifies, the source stays in the repository at the `0.11.x` contract, marked archived in each
  README, and is not maintained, tested, or published — except for this release's own `Subscribe`
  signature change (above), applied here because leaving it would have made the one call both
  clients document fail at the binder. Neither client is updated for any other contract change.
  The supported clients are the API itself and `MorphDB.Client` (.NET) — `docs/COMPATIBILITY.md`
  and `docs/TESTING.md` say so.

### Removed

- **The GraphQL subscription root — `onRecordCreated`, `onRecordUpdated`, `onRecordDeleted` and
  `onRecordChanged`.** The schema served them, `docs/API.md` documented them with examples, and a
  sender for them was registered — and nothing ever called it: no write, through any door, published
  a single event, so a documented subscription connected and then received nothing, with no error
  to explain it. The fields, the type, the in-memory subscription provider and the sender are gone,
  and with them the last real-time surface that was not the SignalR hub. Nothing that worked
  changes: no event was ever delivered through them
  (Verified-by: GraphQlSchemaContractTests.The_operations_clients_call_are_all_present).
- **The real-time hub's `OnError` client event.** `IMorphHubClient` declared it and `docs/API.md`
  documented it with a `code`/`message` payload, and the server never sent it: no code path called
  it, and no client — this project's own included — listened for it. A hub method that fails
  answers the caller's invocation with the failure, and a connection that cannot be scoped to a
  project is refused at connect, so there was nothing for an out-of-band error event to carry. The
  interface method, its message type, and the documentation row are gone; a client that registered
  a handler for it loses a handler that never fired.
- The `FluentValidation.AspNetCore` dependency of the service, which no code used and which its
  authors have deprecated, along with three package pins nothing referenced (`FluentValidation`,
  `Humanizer.Core`, `CsvHelper`). No behaviour changes; the container image simply carries less.
- The three `AspNetCore.HealthChecks.*` packages (NpgSql, Redis, UI.Client), whose line stopped at
  9.0.0. The database and Redis checks are now the service's own, and they probe the connection the
  service itself holds — the `NpgsqlDataSource` and the Redis multiplexer — rather than a
  connection string of their own, so a probe cannot report on a database the service is not using.
  The health endpoints answer the same JSON document as before (`status`, `totalDuration`, and one
  `entries` member per check with `status`, `duration`, `tags`, `data`, and, when set,
  `description` and `exception`); it is now written by the service and pinned by tests.

### Fixed

- **A row wider than a NOTIFY payload could not be written.** The change-notification trigger put
  the whole row into the `pg_notify` payload, and PostgreSQL caps a payload at 8,000 bytes — the
  error raised inside the AFTER ROW trigger and aborted the statement, so a `text` value of a few
  thousand characters answered `500` and was never stored, subscribers or not. The trigger now
  sends only the row's key and the service reads the row back when it handles the notification,
  through the same door `GET /api/data/{table}/{id}` uses — so `data` in a `RecordCreated` /
  `RecordUpdated` event and in a webhook delivery now carries exactly what that request would
  return (logical names, system columns, decrypted values), and there is no width at which a
  write starts failing. Two consequences are documented under WebSocket: `data` is the row as it
  stands when read back, not the image the notifying statement wrote, and a row deleted before
  the read arrives with an empty `data`. A webhook `filter` is compared against that row as it
  would appear on the wire, so a filter written from a REST response matches the row it was
  written from — the matcher used to compare only the payload's own JSON values and would have
  matched nothing once the row was read back
  (Verified-by: MorphHubTests.A_row_wider_than_a_notify_payload_is_stored_and_broadcast_whole,
  WebhookFilterMatcherTests.Matches_RowReadBackAsClrValues_ComparesAsItWouldOnTheWire).
- **Consecutive changes could be broadcast out of commit order.** Notifications were handled inside
  the database driver's event handler — an `async void` — so the handlers for two commits overlapped
  on their awaits and either could reach subscribers and webhooks first. PostgreSQL delivers
  notifications in commit order and a subscriber has nothing else to tell two changes to one row
  apart; the service now hands every notification to a bounded queue and one consumer handles them
  in that order, which also puts backpressure on a bulk write instead of starting a handler per
  row. The listener's connection now sends a keepalive after 30 idle seconds, so an idle drop is
  noticed and repaired before the next change instead of by it
  (Verified-by: MorphHubTests.Consecutive_changes_to_one_row_are_broadcast_in_commit_order).
- **`docs/API.md` promised every subscriber every change; delivery is at most once.** The
  WebSocket section now states the delivery contract as it is — commit order, at most once, no
  redelivery across a listener or connection reconnect, no gap signal — and how to catch up
  (`_updated_at`; deletions leave nothing to catch up from).
- **The .NET client's real-time subscription never received a change.** `MorphDB.Client`'s
  `RealtimeClient` listened for a `ReceiveChange` event carrying three strings, which the hub has
  never sent — it broadcasts `RecordCreated`, `RecordUpdated` and `RecordDeleted`, one message
  object each, as `docs/API.md` has said all along. `Subscribe` succeeded and then nothing arrived,
  with no error, and no test drove the client's side of this door. The client now listens for the
  three events the hub sends, the change kind comes from the event rather than from parsing a
  string, `Data` values arrive as .NET values the same way every REST response's do, and the
  event's own timestamp and record id are passed through instead of being reconstructed on
  arrival. A test now drives the whole path against a running server, and a second one holds the
  event names the client registers to the hub's client interface
  (Verified-by: RealtimeClientTests.An_insert_reaches_the_subscriber_with_the_row_it_created).
  The two `ChangeNotification` model changes that ride along are listed under Breaking.
- **The client's `HttpMessageHandler` option did not reach the real-time connection.** It is
  documented for proxy and test scenarios and every REST call honoured it; the hub connection built
  its own handler and went around whatever the option named. It now uses the same handler, without
  taking over its lifetime.
- **An `X-Project-Id` that failed to parse was answered as if it had never been sent.** The header
  and an authenticated claim both collapsed into the same `Guid?`, so "no project id" and "a project
  id that is not a GUID" produced the identical `400 MISSING_PROJECT` — a caller who mistyped their
  project id was told to send a header it had already sent. A header that fails to parse now answers
  `400 INVALID_PROJECT_ID`, naming what was sent.
- **The real-time hub made the same misdiagnosis at connect time.** `MorphHub` parsed
  `X-Project-Id` on its own instead of sharing the rule above, so a connection whose header failed to
  parse was refused with the same generic "no project" message as a connection that sent no header
  at all. It now shares the one resolution rule REST/GraphQL use and reports the same distinction —
  the two duplicate implementations were exactly how this drifted apart the first time
  (Verified-by: MorphHubTests.Connect_WithMalformedProjectHeader_ShouldBeRefused).
- **A data or schema request against a project that does not exist answered `TABLE_NOT_FOUND`.**
  `ProjectNotFoundException` already existed but was only thrown from the project-management routes;
  every other project-scoped route resolved a table inside a schema that was never there and reported
  the table missing. It now answers `404 PROJECT_NOT_FOUND` — checked only on that error path, so a
  request whose project and table both exist pays no extra query.
- **That `404`'s own message echoed the project id.** `ProjectNotFoundException` quoted it in text
  (`Project with ID '…' not found.`), which the hidden-layer principle this codebase already applies
  to table and column names does not allow for an id a caller must never forward from an end user.
  The message now says only `Project not found.`; the id is still on the exception's `ProjectId`
  property for a caller or a log that needs it
  (Verified-by: ErrorSurfaceContractTests.Query_AgainstNonexistentProject_IsA404_WithoutEchoingTheGuid).
- **The batch example was not valid JSON.** The `POST /api/batch/data` body in the reference showed
  an upsert's `data` as `{...}` — shorthand a reader can see through but a parser cannot, so the
  example could not be sent as written even after filling in the elided id. It now shows a real
  object. Found by a gate that now sends every documented request to a running server, rather than
  by a reader who copied it.

- **Formula columns and the encryption routes were undocumented.** A column declaration has taken a
  `formula` object (expression, return type) since the feature shipped, and five routes under
  `/api/security/encryption/*` report and rotate encryption keys, but `docs/API.md` mentioned
  neither: a consumer could not learn the expression syntax, the function set, that a formula
  column is virtual, or that the rotation routes answer `503` until a master key is configured. Both
  now have a section. The encryption section also states plainly that no request field marks a
  single column as encrypted — the choice is the service-wide `EncryptAllByDefault` setting.
- **A schema update that omitted `version` was answered `409 SCHEMA_VERSION_CONFLICT`.** `version` is
  documented as the one required field of `PATCH /api/schema/tables/{name}`, `PATCH
  /api/schema/columns/{id}` and `POST /api/schema/batch`, but it was bound as a plain integer, so an
  omitted version was compared as version 0 and refused with the same code as a real lost race. It
  is required at binding now: a request without it is `400 INVALID_ARGUMENT` naming the member.
- **A malformed request body was described in .NET terms.** The binding error for an unknown member,
  a missing required member or a value of the wrong kind quoted the implementation's type names
  (`MorphDB.Service.Models.Api.…`, `System.Int32`) — identifiers a consumer cannot act on. The same
  `400 INVALID_ARGUMENT` now says what was sent and what is accepted, in the words of the wire
  contract: `Unknown member 'filters' (at $.filters). Supported members: filter, orderBy, …`.
- **The development `docker-compose.yml` collided with anything else on the machine.** Its four
  services carried fixed `container_name`s, so a second checkout (or `docker compose -p`) could not
  start beside the first, and its host ports were hard-wired, so a Redis or PostgreSQL already on
  5432/6379 failed the whole `up`. Names are gone and the host ports read `MORPHDB_PORT`,
  `MORPHDB_PG_PORT`, `MORPHDB_REDIS_PORT` and `MORPHDB_PGADMIN_PORT`. The file now says what it is —
  the source-build development bundle — and the README says which compose to copy to run the
  published image, that the Kestrel development port (5400) is not the container port (8080), and
  that a project name is slugged and must be unique. The column type catalog moved from
  `docs/ARCHITECTURE.md`, where it listed eight of the twenty-five accepted types, to
  `docs/API.md`, complete.
- **A row read with a `select` that left out `_id` was answered with an all-zero id.** REST's
  `GET /api/data/{table}?select=…` and `POST …/query` built the envelope `id` from the row and, when
  the projection did not carry `_id`, filled it with `00000000-0000-0000-0000-000000000000` — three
  distinct rows came back with the same well-formed id, and nothing said so. `_id` is now always
  fetched, so every row's `id` is its own. The same fill-in stood behind the batch, upsert, OData and
  GraphQL record ids and the GraphQL page cursor, where the row always carries `_id` but a missing one
  would have been hidden the same way; those now fail loudly instead of answering with a placeholder.
  A GraphQL `after` cursor the server did not issue is refused with `INVALID_CURSOR` instead of being
  read as the empty id and silently restarting the page.
- **The documented real-time subscribe call was refused by the server.** `docs/API.md` opens the
  WebSocket section with `connection.invoke("Subscribe", "customers")`, and running it as written
  answered `Invocation provides 1 argument(s) but target expects 2` — the first thing a real-time
  consumer does, and it could not be done. Two gates now hold that path: one compares the argument
  count of every invocation in the documented example to the parameters the named hub method binds,
  and one makes the documented call itself, as written, against a live hub.

- **Real-time change events carried physical column names and `project_id`.** Every other surface
  (REST, GraphQL, export, views) speaks logical column names only; the SignalR broadcast and
  webhook payload/filter matching used the trigger's raw row (`to_jsonb(NEW)`, physical names) with
  no translation step. A subscriber had no way to map `col_e9d8c7b6` back to the column it declared,
  and a webhook `Filter` written in the same logical vocabulary the registration API itself uses
  could never match anything, so a filtered webhook silently never fired. Both paths now translate
  through the same table metadata every other surface already reads. **Wire change**: `data` in
  `RecordCreated`/`RecordUpdated` and a webhook payload's `data` are now keyed by logical column
  name and no longer carry `project_id`; no known consumer relied on the physical keys.
- **A webhook delivery carried a `previous` field that nothing ever populated.** No code path set
  it, so every delivery ever sent carried `"previous": null` — a field a receiver could branch on
  and never see a value from. It is gone. **Wire change**: `previous` no longer appears in a
  delivery body.
- **The delivered payload's record id was not documented.** The Webhook section showed a
  four-field example while a delivery carries five, and the field it left out is the one naming the
  row an event is about — a receiver had to inspect a live delivery to find it. The example now
  shows what is actually sent (the field ships as `recordId` — see the camelCase entry above) and
  names the values `events` accepts. A parity gate now derives all three — request fields,
  event vocabulary, payload fields — from the binding model, the enum, and the delivery
  serializer, so the documentation cannot drift from them again.

- **The delivery section now states that a subscription can receive a change committed before it
  was made.** Subscribers are resolved when a change is delivered, not when it committed, so a
  subscription made while the service is working through a backlog receives what is still in it.
  The documented order (read first, subscribe second) was previously written as if the two could
  not overlap.

### Dependencies

- `Dapper` to 2.1.86 and `xunit.v3` to 4.0.1 — patch releases; no behavior change.
- ASP.NET Core packages to 10.0.12 (JWT bearer, SignalR client, MVC testing, Redis cache),
  `Microsoft.NET.Test.Sdk` to 18.10.0, and `StackExchange.Redis` to 3.2.0 — the last carries a
  security fix (CVE-2026-62900) and moves cluster discovery from `CLUSTER NODES` to `CLUSTER SLOTS`;
  the cache is an optional dependency and no code here touches either. No behavior change.
- `HotChocolate.AspNetCore` and `HotChocolate.Data` to 16.6.6. Two patches on the same line; the
  only listed change is a diagnostics span on the persisted-operation endpoint, which this server
  does not expose. No behavior change.

### Internal

- **`scripts/start-dev.ps1 -Headless` and a `stop-dev.ps1` that stops only what was started.**
  A headless run brings PostgreSQL up in a compose project of its own, runs the Release build of
  the service in the background on a port of its own, and records the process id, project and
  ports in `.dev-state.json`; `stop-dev.ps1` stops that process by id and that project, and
  nothing else. It used to stop every `dotnet` process whose command line looked like the
  service or a watcher, which also matches the build servers a concurrent `dotnet build` is
  using. Driving the service from a script no longer needs the setup to be assembled by hand.
  Two leftovers went with it: the scripts still called `POST /api/dev/bootstrap`, an endpoint
  removed with the authentication machinery, and waited for PostgreSQL by a container name compose
  no longer assigns, so that wait always ran its 30 seconds out.

- **A gate on every declared real-time event having a publisher.** The hub's client interface is
  what the documentation and the supported .NET client are written against, and a method on it
  with no `Clients….X(…)` call site anywhere in the service compiles perfectly while the event it
  declares can never arrive. Four contracts of that shape had been found by hand; a test now
  relates the declared events to the publishing call sites, so the next one fails the build
  instead of waiting for a subscriber to notice the silence.

## 0.11.1

A hotfix on `0.11.0`, carrying only the fixes below.

### Fixed

- **A bulk export's column selection reached SQL unvalidated.** The `columns` an export request
  names were spliced verbatim into the export's `SELECT` list — a name that matched no column was
  passed through as written, so the string a caller sent was executed as SQL. Every export now
  resolves its selection against the table's exposed columns before any SQL exists, at the request
  (answered `400 COLUMN_NOT_FOUND`, the same error the query surface gives) and again when the job
  streams; only the quoted physical names of matched columns reach the statement. `filter` and
  `orderBy` on an export request were accepted and never applied; that is unchanged and now said
  in the code — see the API reference.
- **The internal `project_id` column leaked through two more surfaces.** The GraphQL `tables` and
  `table` queries listed it among a table's columns, and a bulk export with no column selection
  wrote it as a column of the file. REST, row mapping and the available-columns error text each
  excluded it by their own hand-written comparison; all of those, and the two surfaces that had
  none, now go through one predicate (`SystemColumns.IsInternal`), so the surfaces cannot drift
  apart again. An export that names `project_id` explicitly is refused as an unknown column.
- **A view's join condition and computed-column expression reached SQL without the
  inline-expression gate.** Both are caller-authored text spliced verbatim into the view's SELECT
  (identifiers translated, everything else passed through), the same category as an index predicate
  or a policy expression — but only those two paths called the gate that refuses a statement
  separator, a comment opener, or a parenthesis that closes a clause it never opened. A view
  definition is now checked before any metadata is read and answered with `400 INVALID_EXPRESSION`,
  quoting the offending text. Well-formed expressions are unaffected.

## 0.11.0

### Breaking

- **`ILookupResolver.ResolveLookupValuesAsync` and `IRollupResolver.ResolveRollupValuesAsync` are
  removed.** Lookup and rollup values resolve through JOINs and correlated subqueries built at
  query time; these two methods queried target-table metadata, built the enriched records, and
  then discarded the result, returning their input unchanged — nothing called them. An
  implementation of either interface that still overrides these methods needs to drop them;
  nothing else in the public surface changes.

### Added

- **A failed bulk CSV import row now says why.** The import job response carries `errorDetails` —
  up to 100 per-row failure messages, with `errorDetailsTruncated` past the cap. Previously a
  job's `errorCount` was the only signal; the write pipeline already computed a real per-row
  error, but the import loop tallied it and threw it away.

### Fixed

- **A bulk CSV import failed on every non-text column.** CSV cells are text-only, and the value
  coercion that already handled JSON/NDJSON input never ran for CSV-parsed rows — so an integer,
  decimal, boolean, date, or UUID column failed a database type check on every row; only an
  all-text table's import ever fully succeeded. Values now convert to the declared column type
  before insert; a value that still can't parse is left as-is so only that row is rejected instead
  of the whole import.
- **`/export/xlsx` produced a corrupted file.** The endpoint wrote tab-separated text into a file
  declared as `.xlsx` with the OOXML spreadsheet content type — Excel, `openpyxl`, and the client
  SDKs all failed to open the result. It now writes a real workbook.
- **A project list's `TotalCount` reported the current page's row count, not the true total.** A
  caller computing page count from it saw exactly one page as soon as the project count passed the
  page size; a real count query now backs the field, matching every other paginated endpoint in
  the service.
- **A computed default only matched a bare field name.** Its own documentation and the schema both
  describe arithmetic expressions (`field1 + field2`, `field1 * 0.1`), but only an exact match
  against a single field name ever resolved — any expression containing an operator silently
  returned null. A minimal evaluator now covers one binary `+ - * /` between two operands, each a
  field reference or a numeric literal; anything outside that grammar still returns null, as
  before.
- **A view's join conditions and computed expressions passed logical column and table names
  straight through into SQL**, unlike the rest of a view definition, which already translated them
  to physical names. Fixing that surfaced a second, deeper bug shared with the parts that already
  translated: a dotted `table.column` reference resolved its SQL qualifier to the table's *logical*
  name rather than the alias or physical name the query's `FROM`/`JOIN` clause actually introduces
  — correct only by coincidence when a join's alias matched its logical name, and a Postgres
  "missing FROM-clause entry" error otherwise. Every translated surface of a view now resolves
  through one logical-name-to-SQL-qualifier map built from the view's base table and joins.
- **`RedisSchemaCache`'s invalidate-all operation logged a warning and deleted nothing** —
  `IDistributedCache` has no clear-by-prefix primitive. It now scans and deletes every key under
  the cache's namespace through the underlying connection.
- **A webhook's `filter` was stored and returned but never applied.** Every registered webhook fired
  on every change to its table and event, whatever the filter said — the delivery path read the
  subscription list without ever consulting the field, so the 0.10.0 note that a filter "is still
  not evaluated" no longer holds from this release on. Deliveries are now matched against the filter
  before they are queued. The grammar is flat, AND-combined equality against scalar literals; a
  filter value that is an object or an array is rejected at registration with
  `400 INVALID_WEBHOOK_FILTER` instead of silently never matching; and a filter never matches a
  `delete` event, which carries no row data to compare against.

### Changed

- Dependencies brought current across the board, including `StackExchange.Redis` 2.8.16 → 3.1.31
  (major — verified against its only direct consumer's tests and the full suite, both green).
- A published package's license, tags, and project URL are now set consistently for every package;
  one package was previously missing a project URL.

## 0.10.0

### Breaking

- **Three kinds of GraphQL type change names in the served schema, and nothing about the change
  reaches a compiler.** The subscription root is now served as `Subscription`; it had taken its name
  from the class carrying the resolvers and read as `DynamicSubscription`. The three mutation
  envelopes are now `RecordMutationResult`, `RecordListMutationResult` and `BooleanMutationResult`;
  each had been named after its closed CLR generic — `MutationResultOfRecordNode`,
  `MutationResultOfIReadOnlyListOfRecordNode`, and the same construction for the boolean one —
  which put .NET shapes, including an interface name, into a published schema. A schema is a
  contract even though it does not travel through NuGet, so introspection output, generated
  clients and any document naming these types have to be regenerated; a client that only names
  fields is unaffected. The names are now stated by the schema rather than inherited from whatever
  class implements it, so renaming a class can no longer move them, and a test holds the served
  schema to them.

### Changed

- **The GraphQL server runs on HotChocolate 16, and a row written over GraphQL is now read by this
  service rather than by the server.** No package references HotChocolate, so a package consumer's
  restore graph does not move, and the schema still says `Any` for a row — which is why this change
  is invisible to introspection and to a schema diff. What moved is underneath: a mutation used to
  receive the row already materialised by the GraphQL server, and now receives the JSON the caller
  sent and narrows it here, in one place. The rules are stated once and apply in both directions:
  a number takes the smallest integer type that holds it and otherwise a decimal; a string that
  reads as a UUID or a timestamp becomes one; an object or array is kept as JSON text rather than
  re-materialised, since that is what the column stores. The reason to do it here is that the HTTP
  door reads the same JSON by the same rules — two doors that coerce differently are two contracts,
  and they now agree. **A client that wrote rows over GraphQL and depended on the previous
  coercion should check values that are numeric, UUID-shaped or timestamp-shaped**; a client that
  wrote over HTTP is unaffected, and one that used both gets the same row from either. The mapping
  is now held by a test, which it was not before.
  The 16.x line also carries forward the fix for the advisory that had been closed in the
  transitive `HotChocolate.Language`.
- **Four scalars carry the descriptions and specification links their current definitions give
  them.** `Any` now states a specification URL where it previously stated none, `UUID` points at
  the scalar specification rather than at RFC 4122 and describes itself against RFC 9562, and
  `DateTime`, `Long` and `UUID` read differently in generated documentation. Nothing about their
  shape or their use changes — a document that was valid stays valid — but a tool that reads
  `@specifiedBy` to pick a client-side representation sees new values, and generated docs change
  wording. The whole served schema is now recorded in the repository and compared on every build,
  so a difference of this kind is a release note rather than a discovery.
- **A relation states whether it is enforced, and a project can state it once for all of them.**
  Enforcement is no longer implied: a relation that says nothing resolves against the project's
  `defaultEnforceOnWrite`, which is true unless the project says otherwise, and a relation that
  states its own value overrides it. A non-enforced relation gets no physical constraint either —
  turning one of the two off while leaving the other on leaves the database still refusing writes,
  which is an option that only pretends to be off.

### Added

- **Connection secrets, with roles, and a boundary that is enforced before it is advertised.**
  A project can issue secrets that carry a role, and the surface refuses what the role does not
  cover rather than documenting a restriction it does not apply.
- **A client can declare relations.** `SchemaClient.CreateRelationAsync` creates a relation by
  logical names rather than internal identifiers, and takes the optional `EnforceOnWrite` described
  above.
- **A client can manage projects, not only work inside one.** `MorphDBClient.Projects` answers the
  eight project endpoints the server already served — create, list, get, get-by-slug, update,
  delete, stats and health — one to one, with no convenience method composing several of them.
  Until now the SDK could work inside a project but could not create, read or configure one, so
  that half of the API required dropping to HTTP.
- **A caller can choose the id a project is created under.** Creating the same project twice
  answers `409 DUPLICATE_PROJECT_ID`, which is enough for a start-up step to be safe to re-run.
- **A project decides how much of its own audit history it keeps** through
  `auditLogRetentionDays`.
- **A reverse proxy can be named as trusted**, through `TrustedProxies` configuration
  (`KnownProxies`/`KnownNetworks`). Unconfigured is a deliberate no-op — see Fixed.

### Fixed

- **`EnforceOnWrite` was a switch wired to nothing** — the value was accepted and then had no
  effect on whether writes were checked.
- **An error response always carries the code callers are told to branch on.** The envelope
  documented a `code` for every failure, and a large number of throw sites were leaving it null,
  so a client following the documented shape saw `null` where it had been promised a string. The
  field is now required, which makes the compiler the gate, and a test reads real responses rather
  than the type that produces them.
- **A retention window that cannot be applied is refused rather than stored**, so a project's
  settings cannot record a promise the service will not keep.
- **A race for a chosen project id answers as a conflict rather than an internal error.**
- **A data type that is declared but not implemented is refused as such, not as unknown.** Two
  members of the type vocabulary have no storage behind them; naming one produced "Unknown data
  type", which sent the caller looking for a spelling mistake in a value that is spelled correctly
  and parses. The refusal now says the type is unimplemented and what to do instead.
- **The list of types a caller is offered is the set a column can actually be created with.** It
  was written by hand and named fifteen of the thirty members the vocabulary has — worse than
  naming none, because a reader takes it for the whole answer — and it is now derived, which also
  keeps the two unimplemented members out of it.
- **A registered webhook was never triggered.** Every management endpoint for webhooks worked —
  register, list, delete, replay from the dead-letter queue — but no code path ever called the one
  method that queues a delivery, so a webhook could be created and inspected while nothing was ever
  sent to it. The realtime listener that already turns a row change into a broadcast now offers the
  same event to subscribed webhooks, matched by table and event. A webhook's `filter` is still not
  evaluated at delivery time — a subscription with a filter fires for every row on its table and
  event, not only the ones the filter would admit — which is tracked separately.
- **A held-open realtime connection could call `Subscribe`/`Unsubscribe` without limit.** The rate
  limiter only ever saw the HTTP handshake that opened the connection; every message after that
  travelled the open WebSocket and never re-entered the pipeline the limit was checked against. The
  same limiter, keyed the same way (`project:{id}`) HTTP requests already are, now runs on hub
  method calls too, so a caller cannot outrun its quota by switching transport. A denied call fails
  the caller's `invoke()` with a `HubException`.
- **`X-Forwarded-For` was trusted unconditionally for the IP used in rate-limit keys and audit
  entries**, with no reverse-proxy allowlist anywhere in the service — a caller could set and
  rotate an arbitrary value to defeat rate limiting or forge the IP its own actions were recorded
  under. The header is now consulted only when at least one proxy or network is named under
  `TrustedProxies`; an unconfigured deployment (the default) never reads the header and always uses
  the raw TCP peer address.

### Docs

- The API document says where the error envelope stops: it covers routed requests, and a request
  that matches no route gets the framework's own empty 404. Held to that by a test.
- The constraint boundary said the application layer enforces what the database enforces.
- The package document says which of the three packages to reach for, and the settings contract is
  held to a test rather than to prose.
- The OData surface says which clients can reach it and which cannot: a project is addressed by
  header, and a connector dialog that offers only a URL and an authentication kind cannot send one,
  so that path needs the advanced editor. The document now says so, and says what to write there.
- The constitution records that relations declare their own enforcement, and that matching an
  already-shipped surface is not the same as proposing a new primitive.
- The architecture document says who owns backup and disaster recovery: MorphDB covers schema and
  data operations, not the PostgreSQL instance's persistence lifecycle. Backup, point-in-time
  recovery and DR tooling sit below the storage layer, in the deployment itself — none of the
  reference deployment manifests in this repository configure backups, which is the boundary
  rather than a gap.

## 0.9.1

### Docs

- **`docs/API.md` no longer promises six endpoints the server does not serve.** Column update and
  delete are addressed by column id (`/api/schema/columns/{columnId}`), not by table and column
  name; index creation lives under its table; bulk import and export name the format in the path
  and run as asynchronous jobs returning `202 Accepted`, which the document described as synchronous
  single calls. A documented dry-run validation endpoint was removed — no such endpoint exists, and
  the response example named an error code the server never answers. A route in the API document is
  now held to the routes the controllers actually declare, so this class of drift fails the build
  instead of a consumer's integration.
- **The architecture document no longer describes GraphQL types being generated per table.** The
  schema's shape is fixed and comes from CLR types; tables and rows are served as data by resolvers
  that read metadata per request, which is why creating a table changes no GraphQL type and why
  building the schema needs no database. The diagram also drew an endpoint-generator component that
  does not exist — there is nothing to generate.

### Removed

- Two unused data-type-to-GraphQL-type mapping helpers on the schema builder. They had no callers
  and were the only apparent evidence for the per-table type generation the docs described.

### Dependencies

- `coverlet.collector` to 10.0.1, verified by collecting coverage rather than by tests passing —
  a passing suite does not exercise the collector at all.

- ASP.NET Core packages to 10.0.10 (JWT bearer, SignalR client, MVC testing, Redis cache),
  the OpenTelemetry family to 1.17.0 in lockstep (Prometheus tracks it on its `-beta.1` line,
  the only line it has ever had), plus `Npgsql` 10.0.3, `Dapper` 2.1.79, `Polly` 8.7.0,
  `System.IdentityModel.Tokens.Jwt` 8.22.0, `BCrypt.Net-Next` 4.2.0,
  `Microsoft.AspNetCore.OData` 9.5.0, and the test packages. Patch and minor only; no
  vulnerability advisories were open against the previous set.

### Internal

- The release workflow creates the GitHub release itself instead of relying on someone doing it by
  hand, and refuses to publish a version this changelog does not describe.

## 0.9.0

### Changed

- **CHECK has one grammar, and it is the enforced one.** A CHECK expression is accepted at
  declaration only when the app-layer evaluator can enforce it: comparisons (`> >= < <= = == !=
  <>` against a literal or another field), `MATCHES '<regex>'`, combined with `AND`/`OR` and
  parentheses. Previously the declaration accepted any inline-safe SQL predicate, stored it, and
  the evaluator silently skipped what it could not parse — enforcement fell to a physical CHECK
  constraint that the ALTER path could never update (a redeclared rule left the old one physically
  enforced). No physical CHECK is emitted anymore (the constitution's "only CHECK is virtual"
  boundary now holds in code); expressions like `name ~ '...'` or `length(name) > 3` are refused
  with `400 INVALID_ARGUMENT` listing the supported forms — use `MATCHES` for regex. Tables created
  by earlier versions keep their existing physical CHECK constraints; they enforce the same
  declared rule and may be dropped manually.

- **`project_id` no longer appears on any consumption surface.** The project is an internal
  operating unit and every request is already scoped by `X-Project-Id`, so the GUID carried zero
  information — yet it leaked into every data row (REST, complex query, OData, write responses),
  the schema column list, and the "Available columns" error text. All three surfaces now exclude
  it; the physical column and scope isolation are unchanged server-side. Consumers that read the
  leaked value must stop — it was never part of the row contract. (The four private copies of the
  physical-row→logical-dictionary mapping converged into one `RowMapper` on the way.)

- **Request envelopes are strict.** A JSON member a request DTO does not declare is refused with
  `400 INVALID_ARGUMENT` naming the member and listing the supported ones — previously it was
  silently dropped by default deserialization, so a typo'd `filters` against
  `POST /api/data/{table}/query` answered 200 with every row, the filter ignored (a confidently
  wrong answer), and a `colums` typo created a table with zero columns. Applies to every API model,
  nested nodes included; row-data dictionary bodies are unaffected (their unknown-field policy is
  the write pipeline's `UNKNOWN_COLUMN`). Model-binding failures now answer the standard
  `{error, message, code}` envelope instead of the framework's ProblemDetails — one error shape on
  every path.

- **Write-failure error codes are now the documented ones.** A write refused because it named
  undeclared columns answers `400 UNKNOWN_COLUMN` (exactly what docs/API.md always promised); every
  other validation failure — and any mix of causes — answers `400 VALIDATION_ERROR`, the same code
  physical constraint violations translate to. The previous `VALIDATION_FAILED` appeared in no
  documentation and is retired, on the REST and GraphQL write surfaces alike.
- **The Errors table in docs/API.md now lists every code the server can answer** (17 codes were
  produced but undocumented — job/view/audit lookups, batch preconditions, and more), and a parity
  test (`DocsErrorCodeParityTests`) holds the table and the server inventory equal from now on: a
  code added on either side without the other fails the suite.
- **`POST /api/data/{table}/query` is now documented** — filter-tree (`$type`
  condition/group), `select`, `orderBy`, paging, and the paged response envelope — and its examples
  run verbatim as contract tests (`ComplexQueryApiTests`). The docs' claim that `in`/`isnull` are
  available on this endpoint was false and is corrected: the 11-operator vocabulary is the whole
  set, on every surface.

### Docs

- `docs/SYSTEM_COLUMNS.md` is now in English, and its constraint matrix no longer contradicts the
  constitution's amended boundary (it still described FK/NOT NULL/UNIQUE as virtual; they are
  physical with pipeline pre-checks, and only CHECK is virtual). The stale "to implement" list was
  replaced with the actual implementation map.

### Fixed

- **A failed transaction now tells you why.** The failed operation's result — with its
  `validationErrors` (field + machine-readable code) — is included in the transaction response's
  `results`; previously it was dropped, reducing the whole failure to an opaque `"Validation
  failed"` string with a `failedOperationIndex`. The transaction door's write contract is now
  pinned by equivalence tests (`TransactionWriteContractTests`): the same bad row is refused for
  the same code as REST (`UNKNOWN_COLUMN`, `CHECK_VIOLATION`), a transactional row carries the same
  pipeline-applied system columns, and the pipeline write demonstrably runs inside the
  transaction's connection scope (removing the scope sends the rollback test red).
- **The C# SDK now delivers the server's error contract.** Every client (`Schema`, `Data`, `Batch`,
  `Bulk`, `Transactions`, `Views`, `Webhooks`) parses the server's `{error, message, code}` envelope
  into the exception it throws: `Message` is the server's message (what went wrong and what to do),
  `ErrorCode` is the server's code (the machine-readable contract `docs/API.md` says to branch on).
  Previously all seven surfaces threw fixed strings — `"Validation failed"` — and `ErrorCode` was
  always null, so the 0.8.0 error contract never reached SDK consumers. A response body that is not
  an envelope (a proxy's HTML error page) falls back to the legacy fixed messages and per-type
  default codes. The seven per-client copies of the status-to-exception mapping converged into one
  shared helper.
- **An OData `$filter` the handler cannot parse is refused (400 `VALIDATION_ERROR`), not silently
  ignored.** Previously an unparseable filter expression (e.g. `$filter=name eq`) answered 200 with
  every row, letting the caller believe the predicate matched. The OData error surface is now pinned
  by contract tests alongside REST, GraphQL and the C# SDK: unknown column in
  `$filter`/`$orderby`/`$select` answers 400 `COLUMN_NOT_FOUND`, an unknown entity set answers 404
  `NOT_FOUND`, all with the standard envelope.

## 0.8.0

### Removed — the authentication machinery

- **The service no longer carries authentication it never enforced.** A production image had no way
  to mint an API key — the only issuing endpoint was Development-mode-only, and the key-management
  endpoints demanded a role only an existing key could grant — so every working deployment already
  ran unauthenticated, and the machinery's only effect was to advertise a boundary that did not
  exist. Removed: the `X-API-Key` / JWT `Authorization` authentication handler, the
  `/api/security/keys` endpoints, the Development-only `POST /api/dev/bootstrap`, the
  `_morph_api_keys` control-plane table (existing databases drop it on start), the `Jwt`
  configuration section, and the client options and methods that carried credentials
  (`MorphDBClientOptions.ApiKey`/`JwtToken`, `SetApiKey`, `SetJwtToken`). Access control is the
  deployment's job: bind the service privately, or put an authenticating proxy in front. Desk's
  credential storage (the connection dialog's API-key field and the encrypted store behind it),
  its API-keys management tab, and the credential options of the TypeScript and Python reference
  SDKs went with it.
- **The role gates fell with it.** The security-policy, encryption-rotation and diagnostics
  endpoints — previously `[Authorize]`-gated behind a role no production caller could hold, and so
  unreachable — now answer like every other endpoint. Row-level security still evaluates: an HTTP
  request runs in its project's anonymous context, so `{{is_authenticated}}` is `false` and the
  user-bearing placeholders substitute `NULL` (fail-closed; a `{{user_id}}` policy matches no rows
  over HTTP).

### Changed — safe defaults

- **The composes bind to loopback.** The README quick-start and the repository's development
  compose publish every port on `127.0.0.1` — an unauthenticated service must not land on all
  interfaces by default. To serve other machines, front it with a reverse proxy (or your app) and
  bind that.
- **The service states its posture once per start**: a single startup log line says that nothing
  authenticates and access control belongs to the deployment. Ghost references to `X-API-Key` in
  the API reference, client README, desk user guide and philosophy docs left with the machinery.

### Changed — the contract is served, not shipped dark

- **`/swagger` (OpenAPI document and UI) is served in every environment.** It was registered
  unconditionally but exposed only in Development, so the deployed image answered 404 for its own
  machine-readable contract.

### Changed — error and write contracts

- **`PROJECT_NOT_FOUND` and `DUPLICATE_SLUG` are typed exceptions** (`ProjectNotFoundException`,
  `DuplicateSlugException`) instead of code-string matches on the base exception, and the global
  handler maps them (404 / 409). Wire responses on the project endpoints are unchanged; the floor
  improves — these escaping on any other path answered 500, now 404/409.
- **A caller's mistake now answers 4xx with a code and a hint — never a 500, and never an empty
  body.** A global exception handler is the single authority for what an escaped exception becomes
  on the wire; live-probed paths that previously answered `500 INTERNAL_ERROR` (or a bodyless 500)
  now answer: unknown column type on CREATE TABLE → 400 listing the supported types; unknown filter
  column → **400 `COLUMN_NOT_FOUND`** naming it; a project id no project bears → 404; explicit null
  into a `nullable:false` column → 400 naming the column (physical `23502`/`23505` violations
  translate to the same `VALIDATION_ERROR` the app-layer validators produce). Anything genuinely
  unexpected is a logged 500 carrying the fixed `INTERNAL_ERROR` envelope.
- **An unknown filter operator is now a 400 listing the supported operators.** It previously fell
  back to `eq` silently, so a typo became a different query with no signal.
- **Writes naming a column the table does not declare are rejected (400 `UNKNOWN_COLUMN`) instead
  of silently dropped.** This applies to every write door — data insert/update, batch, seed,
  upsert, bulk import rows, and GraphQL mutations — because the write paths that previously built
  their own SQL now all go through the write pipeline (which also means virtual constraints and
  system-column transformers apply uniformly; batch/seed/upsert rows now get UUIDv7 ids,
  timestamps and versions from the pipeline rather than database defaults). Callers that want the
  old dropping behaviour opt in explicitly with `?ignoreUnknown=true`.
- **`MISSING_PROJECT` no longer advertises an API key** the server never asks for; it says to send
  `X-Project-Id`.
- **Error text no longer carries internal identifiers.** CHECK-expression rejections quote the
  expression as the caller wrote it (previously the physically-renamed form), and not-found
  messages no longer embed project GUIDs.

### Fixed

- **A deleted logical name could never be created again.** DELETE drops the physical object and
  keeps the metadata row as a tombstone, but uniqueness was a plain table-level constraint that
  counts tombstones as occupants — while the lookups guarding creation filter `is_active = true`
  and so could not see them. The second declaration of any name therefore died on a raw `23505`
  that escaped as a 500, permanently: drop-and-rebuild, the standard schema-evolution path, was a
  one-way door from the second declaration onward. Uniqueness is now a partial index over the live
  rows on every soft-deleted control-plane table — tables (logical **and** physical name), columns,
  indexes, views and security policies — so a tombstone releases the name it no longer uses while
  two live objects still cannot share one. Existing databases are migrated on start; a control
  plane older than the `is_active` flag gets it before the indexes are built, so the bootstrap
  cannot crash-loop. A unique violation on a control-plane insert now answers **409
  `DUPLICATE_NAME`** rather than a 500.

- **Deleting a table left its columns, indexes and relations marked live.** The delete drops the
  physical table — and with it every index on it — but only the table's own metadata row was
  retired, so the control plane went on describing parts of a table that no longer existed, and a
  relation kept pointing at a table that was gone. A delete now retires the table's columns,
  its indexes, and every relation touching either end, in one statement with the table itself.

- **Deleting a table that another table references answered a bare 500.** The drop carries no
  CASCADE on purpose — tearing down another table's foreign key is not something deleting this one
  should decide — but PostgreSQL's refusal escaped untranslated, quoting a physical table name the
  caller is not meant to know exists. It now answers `TABLE_HAS_DEPENDENTS` naming the table by the
  logical name the caller gave it.

- **A security policy's expression reached the WHERE clause unvalidated.** Policy expressions are
  spliced into ordinary queries, which makes them caller-authored strings that reach SQL verbatim —
  the same category as a CHECK predicate or an index predicate, both of which were already gated
  while this path shipped open. A statement separator, a comment opener, an unbalanced parenthesis
  or an unterminated quote is now refused (400 `INVALID_EXPRESSION`) when the policy is created or
  updated, and again on the substituted text at evaluation time, so a row stored before this
  release fails the read rather than being emitted. The validator itself moved out of `DdlBuilder`
  (it stopped being about DDL) and is now the one gate every such path calls.

- **Security policies never worked at all.** Both name lookups asked `_morph_tables` for a column
  called `name`, which it has never had (`logical_name`), so every create and every by-name read
  answered `42703` as a 500; and the row type was a positional record, which Dapper cannot
  materialise under the assembly's snake_case convention, so every read by id or table failed on
  materialisation. `POST /security/policies` and the policy reads behind it were shipped and
  unreachable. Both name lookups now use `logical_name` and exclude deleted tables, and the row
  type maps by property as the rest of the assembly does. The service has integration coverage for
  the first time.

- **`CURRENT_TIMESTAMP` as a column default failed the CREATE TABLE.** SQL's clock keywords take no
  parentheses, so the function-default check never saw them: they were quoted as string literals —
  `DEFAULT 'CURRENT_TIMESTAMP'` — which no temporal column can cast. The keywords
  (`CURRENT_TIMESTAMP`, `CURRENT_DATE`, `CURRENT_TIME`, `LOCALTIMESTAMP`, `LOCALTIME`) are now
  recognised on date/time/datetime columns; on a text column the same word remains an ordinary
  string literal.

- **`MorphDB.Npgsql`'s snake_case mapping only applied if you booted DI.** The Dapper flag the
  assembly's SQL is written against was set inside `AddMorphDbNpgsql`, so code constructing a
  repository directly read multi-word columns as defaults — `project_id` came back `Guid.Empty`
  with no error, and Dapper's per-query deserializer cache kept the wrong mapping alive even after
  DI later set the flag. The convention is now a module initializer: it holds before the first
  query this assembly issues, whoever issues it. Provisioning also refuses `Guid.Empty` outright
  instead of silently creating `p_00000000` schemas, and a created project that cannot be read
  back is an error rather than a null.

- **Desk described request shapes the server never accepted.** Its lookup, rollup and formula
  column-config types (`relationId`/`sourceColumnName`, `expression`/`outputType`) matched nothing
  in the API — creating any of those columns from desk could not have worked. The types now mirror
  the server's records. Its aggregation-result type was likewise wrong: the panel rendered an
  `executedAt` field the server never sends ("Invalid Date") and hid the `totalGroups` and
  scan-metadata fields it does. The scenario tests' typecheck errors had been pointing at exactly
  this — desk's `vitest` stayed green because mocks accept anything — and a desk typecheck job now
  runs in `ci.yml` on every push, where before it ran only on release tags.

- **The batch-family endpoints reported every failure — including our own — as a 400 whose message
  was the raw exception text.** Batch, bulk, transaction, aggregation and audit actions ended in
  `catch (Exception) { return BadRequest(ex.Message); }`: a caller could not tell a service defect
  from their own bad request (and retrying "their" error retried our bug), and internal exception
  text — driver messages, physical identifiers — was copied onto the wire. These actions now answer
  the way the data endpoints always did: what the service layer legitimately throws keeps its
  documented status (validation → 400, missing table/record → **404, where it was previously a
  400**, bad argument → 400), and anything unexpected is a logged **500 with a fixed message**.
  Per-item errors inside batch/seed responses follow the same rule. The audit endpoints' catch-all
  `AUDIT_QUERY_FAILED` / `AUDIT_STATS_FAILED` 400s are gone with that branch.

- **The schema API's documented 409s were unreachable.** The controller caught exception types
  nothing throws (`DuplicateException`, `ConcurrencyException`), so creating a table or column under
  a taken name came back **400 "SchemaError"** — indistinguishable from a malformed request — and a
  stale-version update escaped as an **unhandled 500**. The catches now name the types the schema
  layer actually throws; a duplicate name is 409 `DuplicateTable`/`DuplicateColumn` and a version
  conflict is 409 `ConcurrencyConflict`, as the endpoints always advertised.

### Removed

- **`POST /api/projects/{id}/archive`.** It promised "read-only mode" and no code anywhere enforced
  it: the endpoint set a status nothing ever read, and its implementation carried a TODO for a
  backup process the constitution rules out (operational orchestration is a non-goal). A dead
  promise is worse than an absent feature. The `Archived`/`Archiving` status values remain readable
  for databases that already carry them.
- **`ISchemaMapping` / `ISchemaMappingCache`** — interfaces nothing implemented or consumed.

### Removed (earlier in this cycle)

- **Exception types no release ever threw**, dead since their introduction:
  `ProjectIsolationException` (error code `PROJECT_ISOLATION_VIOLATION` — nor its pre-0.7.0 name
  `TENANT_ISOLATION_VIOLATION`; the 0.7.0 migration table maps the rename for completeness, but the
  code never appeared in a response), `DataValidationException`, `CircularReferenceException`,
  `DuplicateException`, and `ConcurrencyException`. None of their error codes ever reached the wire.

## 0.7.1

A container-image fix. **The NuGet packages are unchanged in substance** — they carry the new number
only because one version governs the whole repository. If you consume the client library and not the
image, there is nothing here for you.

If you run the image, upgrade: every container built from 0.6.0 or 0.7.0 reports itself unhealthy
forever, and anything waiting on that report waits forever.

### Fixed

- **The image's HEALTHCHECK called `wget`, which is not in the image.** Every container built from
  0.6.0 and 0.7.0 reported `unhealthy` forever while the service was serving normally, because
  `mcr.microsoft.com/dotnet/aspnet` ships neither wget nor curl. `docker compose up --wait` failed,
  and anything waiting on `depends_on: { condition: service_healthy }` waited forever. The service
  now probes itself — `dotnet MorphDB.Service.dll --health-check` — which depends on nothing beyond
  what the image already contains, so it cannot break again when the base image changes.
- **A fatal start-up failure exited 0**, so a container that never started reported a clean shutdown
  and `restart: on-failure` did not fire. It now exits 1.
- The `docker-compose.yml` api service redefined the healthcheck as `curl -f` — the same defect a
  second time. The override is gone; the image's own definition is the single one.

### Changed

- `--start-period` for the container healthcheck is 15s (was 5s). Start-up runs the global schema
  migrations, and 5s was optimistic.
- The Docker release workflow now boots the built image against Postgres and refuses to publish
  unless the container reports `healthy`. Publishing is irreversible; the gate belongs in that path.

## 0.7.0

A cleanup release. MorphDB is a virtual-schema layer, and several surfaces had drifted outside that:
a SaaS control plane it does not run, quotas it never enforced, and a name — *tenant* — promising an
isolation boundary it explicitly does not stand.

**Everything breaking is in this one release, on purpose.** These changes were held back and bundled
so a consumer crosses once rather than four times.

### Migration

**Databases migrate themselves.** The pre-bootstrap DDL renames the scope column and its indexes on
the next start, across the control plane and every per-project system schema. It is idempotent, uses
`RENAME COLUMN` so no data is rewritten, and leaves your data schemas alone — a column you named
`tenant_id` is yours.

**Client code does not.** There is no compatibility shim: the old header and the old option are gone
in this release, not deprecated. The changes are mechanical.

| Before | After |
|---|---|
| `X-Tenant-Id: <id>` | `X-Project-Id: <id>` |
| `new MorphDBClientOptions { TenantId = id }` | `new MorphDBClientOptions { ProjectId = id }` |
| error code `MISSING_TENANT` | `MISSING_PROJECT` |
| error code `TENANT_ISOLATION_VIOLATION` | `PROJECT_ISOLATION_VIOLATION` |

### Breaking

- **`tenant` is now `project`, everywhere.** One concept had carried two names: the domain model,
  the repositories and the REST routes said *project*, while the header, the client option and the
  columns underneath said *tenant*. You had to create a project and then send it as a tenant. The two
  words do not mean the same thing — a project is a schema namespace; a tenant is an isolation
  subject — and only one of them describes what this layer does.

- **The SaaS control plane is gone.** Organizations, memberships, invitations, SSO configuration,
  backup orchestration, quota administration and the platform admin surface have been removed, along
  with their endpoints, their tables and the `org_id` column on projects. They assumed what this
  database is used for, which a virtual-schema layer must not.

- **Per-project quota and rate-limit settings are gone** — `maxTables`, `maxStorageBytes` and
  `rateLimits` are no longer accepted or returned by `/api/projects`. Nothing had ever enforced them:
  they were stored, echoed back, and constrained nothing, so setting `maxTables: 10` still let the
  eleventh table through. Service-level rate limiting is unaffected.

- **`Suspended` is gone**, with `POST /api/projects/{id}/suspend` and `/reactivate`. Suspending set a
  status column and nothing else — requests never read the project row, so a suspended project kept
  serving reads and writes while the API reported success. `Provisioning`, `Archiving` and `Archived`
  remain: those describe the state of the schemas, which is this layer's business.

### Fixed

- **The API reference claimed authentication it does not require.** It opened with "All requests
  require API Key authentication"; the schema and data endpoints have no such requirement and serve a
  request carrying only a project header. A reader who believed it would pass a client-supplied
  project id straight through, and whoever picks that value picks which schemas they read.

  **Read the security note in the API reference before deploying.** A project is a schema namespace,
  not a trust boundary. Run MorphDB where only your application can reach it, and decide there who
  may see what.

- **A request that named no project could be answered as a server fault.** Every endpoint now gives
  the same answer — `400` with `MISSING_PROJECT` — decided before the action runs.

- **Realtime connections without a project are refused** instead of silently joining an empty scope.
  Such a connection used to subscribe successfully and then receive nothing, forever, with no error.

### Changed

- Project settings are stored with an explicit camelCase policy, matching what the REST surface has
  always spoken. Existing rows are read regardless of case, so nothing needs converting.

## Earlier releases

No changelog was kept before 0.7.0. See the git tags and release history.
