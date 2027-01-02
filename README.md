# MorphDB

[![License: Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](https://opensource.org/licenses/Apache-2.0)
[![.NET](https://img.shields.io/badge/.NET-10.0-blue.svg)](https://dotnet.microsoft.com/)
[![Docker](https://img.shields.io/badge/ghcr.io-morphdb-blue?logo=docker)](https://ghcr.io/iyulab/morphdb)

**Runtime-flexible relational database service**

MorphDB provides runtime schema flexibility while preserving full RDBMS power—ACID transactions, complex queries, and referential integrity. Its design philosophy enables building dynamic data applications—spreadsheet-style databases, form builders, or any system requiring runtime data structures.

## Key Features

- **Dynamic Schema** - Create/modify tables and columns at runtime
- **Multi-Protocol** - REST, GraphQL, OData, WebSocket, Webhook
- **Read-only MCP door** - AI clients read tables and views as the person they act for (off by default; see [API](docs/API.md))
- **Real-time** - Live data sync via SignalR
- **Type Safety** - Native SQL types with logical name mapping

## Philosophy: Virtual DOM for Databases

MorphDB applies the **Virtual DOM pattern** to databases. Just as React abstracts DOM manipulation, MorphDB abstracts database access:

```
React:   [Developer] → [Virtual DOM] → [Real DOM]
MorphDB: [Developer] → [Logical Schema] → [Physical DB]
```

**Core Principles**:

| Principle | Effect |
|-----------|--------|
| **Logical-Physical Separation** | Rename tables/columns without data migration |
| **Physical Integrity, Logical Names** | Integrity constraints are enforced by the database; only CHECK stays app-layer, because its expressions reference logical names |
| **Blocked Access = Security** | No direct SQL = No SQL injection, an audit log of every answered request (written best-effort; losses are [counted](docs/API.md#audit-log)) |
| **Encapsulated Complexity** | Simple API, complex internals hidden |

**Trade-offs**: We sacrifice direct SQL access and some advanced DB features in exchange for security, flexibility, and simplicity.

→ See [Philosophy](docs/PHILOSOPHY.md) for detailed design rationale.

## Quick Start

### Docker (Recommended)

```bash
docker pull ghcr.io/iyulab/morphdb:0.49.0
```

One number covers everything: a release publishes the git tag `vX.Y.Z`, the image `X.Y.Z`, and the
NuGet packages `X.Y.Z` together, so a client and a server that share a version are a compatible pair.
Pin that number rather than `latest` — this is a 0.x line and a minor release may break you. The
newest one is the newest [tag](https://github.com/iyulab/MorphDB/tags).

**The documents in this repository describe `main`, which is ahead of that image.** Anything they
describe that the published version does not serve yet is marked `Since x.y.z`. To read a
reference that matches what you are running, open it at its tag instead of on the default branch —
the tag carries the documents as they were when that version shipped.

### Which package

Three are published, and they answer different questions. **`MorphDB.Client` is the supported entry
point** — if you are talking to a running server, it is the only one you need.

| Package | For | |
|---|---|---|
| **`MorphDB.Client`** | Talking to a MorphDB server over HTTP | **Start here** |
| `MorphDB.Core` | Embedding MorphDB in your own process — the engine's contracts, models and exceptions | Advanced |
| `MorphDB.Npgsql` | The implementation of those contracts, for the same embedded use | Advanced |

The last two exist because the engine is a library before it is a service: they let a .NET host run
schema and data operations in-process against its own PostgreSQL, without a server in front. That is a
narrower path than the client and it is not what the API documentation describes — `docs/API.md` is
the wire contract, which an embedded host does not use.

All three move together on one version, so an embedded host upgrades as one unit.

"Embedded" here means no server process in front, not a different storage engine. PostgreSQL is the
only engine MorphDB runs on, by design: projects are PostgreSQL schemas, change notification is
`LISTEN`/`NOTIFY`, and schema changes are serialized with advisory locks. `MorphDB.Core` is split
from `MorphDB.Npgsql` to keep the engine's contracts apart from their implementation, not as an
interface for plugging in another database.

Run with PostgreSQL using docker-compose:

```yaml
# docker-compose.yml
services:
  morphdb:
    image: ghcr.io/iyulab/morphdb:0.49.0
    ports:
      # Bound to loopback on purpose: this quick-start injects no master secret, so nothing here
      # authenticates. To serve other machines, either set Security__MasterSecret (see
      # docs/API.md#connection-secrets) or put a reverse proxy in front and bind that.
      - "127.0.0.1:8080:8080"
    environment:
      # The service role created below -- not the image's superuser, which MorphDB refuses.
      ConnectionStrings__MorphDB: Host=postgres;Port=5432;Database=morphdb;Username=morph;Password=morph
    depends_on:
      postgres:
        condition: service_healthy

  postgres:
    image: postgres:19-alpine
    environment:
      # The bootstrap superuser (postgres) is for administration only.
      POSTGRES_PASSWORD: postgres
      POSTGRES_DB: morphdb
    configs:
      # Runs once, on an empty volume: creates the roles MorphDB logs in as and switches to.
      - source: morphdb-service-role
        target: /docker-entrypoint-initdb.d/morphdb-service-role.sql
    volumes:
      - postgres_data:/var/lib/postgresql
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -h 127.0.0.1 -U postgres -d morphdb"]
      interval: 10s
      timeout: 5s
      retries: 5

configs:
  morphdb-service-role:
    content: |
      CREATE ROLE morph LOGIN PASSWORD 'morph' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
      ALTER DATABASE morphdb OWNER TO morph;
      CREATE ROLE morphdb_bypass NOLOGIN;
      GRANT morphdb_bypass TO morph;
      CREATE ROLE morphdb_token NOLOGIN;
      GRANT morphdb_token TO morph;

volumes:
  postgres_data:
```

> This is the file to copy — one file, nothing beside it (inline `configs` need Docker Compose
> 2.23.1 or later). The `docker-compose.yml` in the repository is the **development bundle** — it
> builds the service from source and keeps it behind `--profile app` — so `docker compose up -d`
> from a checkout starts the stores and not the server.

```bash
docker compose up -d

# Access
# REST API: http://localhost:8080/api/
# GraphQL:  http://localhost:8080/graphql
# Health:   http://localhost:8080/health
```

Platforms: `linux/amd64`, `linux/arm64`.
Tags: every release publishes `X.Y.Z` and `X.Y`, plus `latest`.

### Database role

MorphDB must connect as a role that is **neither a superuser nor `BYPASSRLS`**, and it refuses to
start otherwise (`INSECURE_DATABASE_ROLE`). PostgreSQL applies no row-level security to either kind
of role — not even with `FORCE ROW LEVEL SECURITY` — so every security policy declared through
MorphDB would be stored and silently ignored; a superuser connection would also let the service drop
the database. The role needs no other privilege than owning its database: MorphDB creates its schemas and
tables there, and it never needs `CREATE EXTENSION`.

It also needs to be a member of two more roles, which log in to nothing and have no special
attributes. Which of the three a statement runs as is how PostgreSQL knows whose request it is:

- `morphdb_bypass` — a request made with the master secret, which bypasses row-level security, has
  its connection switched to this role. Row-level security policies restrict the service role and the
  token role, and none names this one. MorphDB hands it the data tables it creates: PostgreSQL holds
  a table's owner, and a member of the owning role, to row-level security only where it is forced, and
  MorphDB forces it only on a table that has a policy — so on a table with none the master secret and
  an issued secret read as they would with row-level security off, with every index.
- `morphdb_token` — a request authenticated by a [token](docs/API.md#tokens) has its connection
  switched to this role. It owns nothing, so PostgreSQL holds it to row-level security on every
  table: it reads what a policy admits, and no row of a table with no policy.

MorphDB grants both roles access to its tables itself, and refuses to start if a membership is
missing (`MISSING_BYPASS_ROLE`, `MISSING_TOKEN_ROLE`). The role names can be changed with
`MorphDbNpgsqlOptions.RowLevelSecurityBypassRole` and `RowLevelSecurityTokenRole`.

MorphDB needs PostgreSQL 15 or later: views are created with `security_invoker`, so they read their
tables as whoever queries them.
The test suite runs against both ends of that range: PostgreSQL 15 and the newest released major, 19.

**PostgreSQL 18 and later images.** From 18 the official `postgres` image keeps its data in a
directory named for the major version under `/var/lib/postgresql`, and it refuses to start when a
volume is mounted at `/var/lib/postgresql/data`. The quick-start above therefore mounts the volume at
`/var/lib/postgresql`. A deployment made from an earlier quick-start (PostgreSQL 16, volume at
`/var/lib/postgresql/data`) keeps working if you keep its image and mount as they are; changing only
the image tag does not upgrade its data: a database an older major created needs `pg_upgrade`, or a
dump and restore, first — see the image's
[notes on the change](https://github.com/docker-library/postgres/pull/1259).

The official `postgres` image always makes `POSTGRES_USER` a superuser, so that account is for
administration only and the service logs in as a second role. The quick-start above creates it; on
any other PostgreSQL, run this as a superuser, with your own password:

```sql
CREATE ROLE morph LOGIN PASSWORD '<password>' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
ALTER DATABASE morphdb OWNER TO morph;
CREATE ROLE morphdb_bypass NOLOGIN;
GRANT morphdb_bypass TO morph;
CREATE ROLE morphdb_token NOLOGIN;
GRANT morphdb_token TO morph;
```

On a managed PostgreSQL (Azure, Cloud SQL, RDS), create the same roles for MorphDB rather than
pointing it at the administrator account the provider gives you: what that account may do is the
provider's choice, and the start-up check reads `rolsuper` and `rolbypassrls` of whatever role it is
given. The administrator accounts these providers give out can create all three roles — none needs
superuser or `BYPASSRLS`.

**Reaching the database directly.** Security policies are enforced by PostgreSQL against the
service role itself, so a `psql` session logged in as that role sees no row of a table that has a
policy until it runs `SET ROLE morphdb_bypass;`. A role you grant access to MorphDB's tables yourself
is not restricted by the policies — they name the service role and the token role only — but it reads
no row of a table that has no policy, where row-level security is on with nothing to admit it: make it
a member of `morphdb_bypass` to read those. `pg_dump`, and a restore of its output, do not
work as the service role on a table with a policy at all — run backups and restores as an administrative
role (a superuser, or one with `BYPASSRLS`).

**Upgrading a database created before 0.40.0.** Create the token role before starting the new version —
`CREATE ROLE morphdb_token NOLOGIN; GRANT morphdb_token TO <service role>;` as a database administrator.
The first start then hands each data table to `morphdb_bypass` and switches row-level security on for
it; no row is touched.

**Upgrading a database created before 0.19.0.** The compose files before 0.19.0 made the image's
bootstrap superuser — `POSTGRES_USER: morph` — the service's login, so that database has no service
role yet, and PostgreSQL does not let the bootstrap superuser be demoted. Hand the database over to
a new role with [`scripts/migrate-to-service-role.sql`](scripts/migrate-to-service-role.sql), which
changes only ownership — no data is touched — and creates `morphdb_bypass` and `morphdb_token` for it:

```bash
docker compose exec -T postgres psql -U morph -d morphdb \
  -v service_role=morphdb_service -v service_password='<password>' \
  < migrate-to-service-role.sql
```

then set `ConnectionStrings__MorphDB` to `Username=morphdb_service;Password=<password>` and start
the new image. Keep the existing `POSTGRES_USER` value in the compose file: it no longer creates
anything on a volume that is already initialised, and it is still the account you administer with.

### First request: create a project

Every schema and data endpoint is project-scoped, so a bare request is answered with a 400 carrying
`MISSING_PROJECT`. Create a project first, then send its id as `X-Project-Id` on everything else.

> **A project is a schema namespace, not a trust boundary.** It exists so MorphDB can operate physical
> schemas on its own judgement — it is an internal operating unit, not a multi-tenancy feature.
> `X-Project-Id` says *which* schemas a request means, never *whether the caller may have them* —
> so do not pass a client-supplied project id through.
>
> **Out of the box the service does not authenticate any endpoint.** Inject a master secret
> (`Security__MasterSecret`) and it requires `Authorization: Bearer <secret>` on everything but the
> health and metrics probes; you then issue further secrets, each carrying a role. Set an issuer as well
> and it accepts people's access tokens, so row-level security sees the person a request acts for.
> See [Connection secrets](docs/API.md#connection-secrets) and [People's access tokens](docs/API.md#peoples-access-tokens). If you are building something
> multi-user, that boundary is still yours to stand, in front of MorphDB.

```bash
# 1. Create a project. The response carries the id you will scope requests with. The name is
#    slugged and must be unique: creating "my-app" a second time answers 409 DUPLICATE_SLUG.
PROJECT=$(curl -sS -X POST http://localhost:8080/api/projects \
  -H 'Content-Type: application/json' \
  -d '{"name":"my-app"}' | jq -r .id)

# 2. Create a table inside it.
curl -sS -X POST http://localhost:8080/api/schema/tables \
  -H "X-Project-Id: $PROJECT" \
  -H 'Content-Type: application/json' \
  -d '{"name":"customers","columns":[{"name":"email","type":"text","nullable":false}]}'

# 3. Write a row.
curl -sS -X POST http://localhost:8080/api/data/customers \
  -H "X-Project-Id: $PROJECT" \
  -H 'Content-Type: application/json' \
  -d '{"email":"ada@example.com"}'
```

The .NET client takes the same id once, at construction — and, when the service enforces secrets, the
secret it presents on every call and on the real-time connection:

```csharp
var client = new MorphDBClient("http://localhost:8080", new MorphDBClientOptions
{
    ProjectId = projectId,
    Secret = secret, // omit when no master secret is injected
});
```

> **A project's settings are replaced, not merged.** `PATCH /api/projects/{id}` with a `settings`
> object writes that object whole — anything you leave out goes back to its default rather than
> keeping its stored value. Read the project first and send the settings you want it to end up with.
> The client's `Projects.UpdateAsync` sends the same `PATCH`, so the trap is the same there — it is
> described in [the API reference](docs/API.md#audit-retention).

### From Source

```bash
# Prerequisites: .NET SDK 11, Docker

# Start the stores from the development bundle (the repository's docker-compose.yml)
docker compose up -d postgres

# Run
dotnet run --project src/MorphDB.Service

# Access: http://localhost:5400  -- the Kestrel development port (launchSettings.json).
# The container image listens on 8080; that is the port the Docker quick-start above uses.
```

## How It Works

MorphDB maps logical names to hash-based physical names, enabling schema changes without breaking queries:

```
"customers" → tbl_a7f3b2c1
"email"     → col_e9d8c7b6
```

```csharp
// Create table at runtime
await schemaManager.CreateTableAsync(projectId, new CreateTableRequest
{
    LogicalName = "customers",
    Columns = new[]
    {
        new ColumnDefinition { LogicalName = "name", DataType = MorphDataType.Text },
        new ColumnDefinition { LogicalName = "email", DataType = MorphDataType.Text }
    }
});

// Insert data using logical names
await dataService.InsertAsync(projectId, "customers", new Dictionary<string, object?>
{
    ["name"] = "John Doe",
    ["email"] = "john@example.com"
});
```

## Documentation

| Document | Description |
|----------|-------------|
| [Philosophy](docs/PHILOSOPHY.md) | Project vision, principles, and scope |
| [Benchmarks](benchmarks/README.md) | What MorphDB costs over direct SQL, and how to measure it |
| [Architecture](docs/ARCHITECTURE.md) | System design and layer structure |
| [API Reference](docs/API.md) | REST, GraphQL, OData, WebSocket endpoints |
| [Changelog](CHANGELOG.md) | Release history |

## Project Structure

```
MorphDB/
├── src/
│   ├── MorphDB.Core/       # Abstractions and interfaces
│   ├── MorphDB.Npgsql/     # Database provider implementation
│   ├── MorphDB.Service/    # ASP.NET Core API service
│   └── MorphDB.Client/     # .NET client SDK
├── sdk/                    # archived Python/TypeScript clients -- frozen, not published, not maintained
│   ├── typescript/         # TypeScript
│   └── python/             # Python
└── tests/
```

## Use Cases

- **Spreadsheet-style databases** - Runtime schema + relational power
- **Low-code/No-code platforms** - API-first data layer
- **Dynamic form builders** - Schema-on-the-fly
- **CRM/ERP with custom fields** - Schema-isolated customization
- **Backends serving many projects** - One deployment, separate schemas (authorization stays in your app)

## License

Apache License 2.0 - see [LICENSE](./LICENSE).

That is the license of MorphDB itself, and what the server image's `licenses` label names. The image also carries .NET, parts of Ubuntu and NuGet
packages under their own licenses: they are in `/licenses` in the image, and for the images up to `0.48.0`, which have no such folder,
in [docs/image-notices](docs/image-notices/README.md).

---

See [docs/](docs/) for detailed documentation.

Background article: [Store first, decide the table later](https://research.iyulab.com/en/technology/formbase/) ([한국어](https://research.iyulab.com/technology/formbase/))
