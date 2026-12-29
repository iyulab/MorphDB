# Architecture

## Overview

MorphDB is an abstraction layer over PostgreSQL that enables runtime schema changes while preserving relational database capabilities.

## System Architecture

```
┌─────────────────────────────────────────────────────────────┐
│                     Client Layer                            │
│  REST API    GraphQL    OData    WebSocket    Webhook       │
│  /api/*      /graphql   /odata/* /hubs/morph  (outbound)    │
└─────────────────────────────────────────────────────────────┘
                              │
┌─────────────────────────────────────────────────────────────┐
│                   MorphDB.Service                           │
│  SchemaController    DataController    BatchController      │
│  GraphQL Engine      OData Provider    SignalR Hub          │
│                                                             │
│  ┌───────────────────────────────────────────────────────┐  │
│  │            Table-Agnostic Endpoints                   │  │
│  │  • A new table needs no new endpoint code            │  │
│  │  • GraphQL needs no per-table schema change          │  │
│  │  • Auto-refresh OData $metadata                      │  │
│  └───────────────────────────────────────────────────────┘  │
└─────────────────────────────────────────────────────────────┘
                              │
┌─────────────────────────────────────────────────────────────┐
│                    MorphDB.Npgsql                           │
│  PostgresSchemaManager    PostgresDataService               │
│  MorphQueryBuilder        MetadataRepository                │
└─────────────────────────────────────────────────────────────┘
                              │
┌─────────────────────────────────────────────────────────────┐
│                     MorphDB.Core                            │
│  ISchemaManager    IMorphDataService    IMorphQueryBuilder  │
│  TableMetadata     ColumnMetadata       RelationMetadata    │
└─────────────────────────────────────────────────────────────┘
                              │
                              ▼
┌─────────────────────────────────────────────────────────────┐
│                      PostgreSQL                             │
│                                                             │
│  morphdb schema (System Tables)                             │
│  ├── _morph_tables     Table metadata and mapping           │
│  ├── _morph_columns    Column definitions and types         │
│  ├── _morph_relations  Foreign key relationships            │
│  ├── _morph_indexes    Index definitions                    │
│  └── _morph_changelog  DDL change history                   │
│                                                             │
│  public schema (User Data, every project)                   │
│  └── tbl_* (hash-based names, a project_id column per row)  │
└─────────────────────────────────────────────────────────────┘
```

## Core Concept: Logical vs Physical Names

All user-facing operations use **logical names**. MorphDB translates them to **physical hash-based names** internally.

```
User Query                    Physical Execution
─────────────────────────     ─────────────────────────
SELECT * FROM customers   →   SELECT * FROM tbl_a7f3b2c1
WHERE email = '...'           WHERE col_e9d8c7b6 = '...'
```

Benefits:
- Column/table renames don't require data migration
- Physical names are stable identifiers
- Logical names can change freely

## Layer Responsibilities

### MorphDB.Core
- Interface definitions (`ISchemaManager`, `IMorphDataService`)
- Domain models (`TableMetadata`, `ColumnMetadata`)
- Data type abstractions (`MorphDataType`)
- Not a provider interface: several contracts are defined in PostgreSQL terms (advisory locks,
  notification triggers), and `MorphDB.Npgsql` is the only implementation. PostgreSQL is the engine by
  design, not a default — see the constitution's scope section.

### MorphDB.Npgsql
- PostgreSQL-specific DDL/DML operations
- Name hashing (`Sha256NameHasher`)
- Query building with logical→physical translation
- Advisory locking for concurrent schema changes

### MorphDB.Service
- REST API controllers
- GraphQL (HotChocolate) over a table-agnostic schema — tables and rows are served as data by
  resolvers that read metadata per request, so creating a table changes no GraphQL type
- OData with dynamic EDM model
- SignalR hub for real-time sync

### Backup & Disaster Recovery — deliberately out of scope

MorphDB owns schema and data operations, not the PostgreSQL instance's persistence lifecycle.
Backup, point-in-time recovery, and disaster-recovery tooling sit below `MorphDB.Npgsql`, in the
PostgreSQL deployment itself — the engine assumes a managed provider (bootstrap requires no
`CREATE EXTENSION`, so any PostgreSQL that satisfies that constraint works) and treats
provisioning, including backup/restore policy, as the deployer's responsibility. None of the
reference deployment manifests in this repository configure backups; that absence is the boundary,
not an omission.

## Data Flow

### Schema Creation
```
POST /api/schema/tables
    │
    ▼
SchemaController
    │
    ▼
PostgresSchemaManager
    │
    ├─→ Generate hash-based physical name
    ├─→ Create physical table in PostgreSQL
    └─→ Store mapping in _morph_tables/_morph_columns
```

### Data Query
```
GET /api/data/customers?filter=grade:VIP
    │
    ▼
DataController
    │
    ▼
PostgresDataService
    │
    ├─→ Resolve "customers" → tbl_a7f3b2c1
    ├─→ Build SQL with physical names
    ├─→ Execute query
    └─→ Map results back to logical names
```

## Multi-Tenancy

Projects share one set of physical tables; a project is a column and a set of policies, not a
schema of its own:

```
morphdb (shared control plane)
├── _morph_projects      every project, its recorded schema names and status
├── _morph_tables        table metadata, with the owning project_id
├── _morph_columns
└── ...

public (shared data)
├── tbl_a7f3b2c1         project A's "customers" — rows carry project_id, row-level security reads it
├── tbl_b8c4d5e6         project B's "customers" — physical names are unique across all projects
└── ...

p_<project id>_sys (per project)
└── _audit_logs          the project's audit trail

p_<project id>_dat (per project)
                         created with the project, not used today
```

A request names its project in `X-Project-Id`, and every project-scoped route refuses one that names
no project — never created, or deleted — with `404 PROJECT_NOT_FOUND` before doing anything. The instance that deletes a project stops
serving it at once; another instance on the same database remembers a project's existence for at most
ten seconds, so it follows within that. Deleting
a project drops its two per-project schemas and marks it deleted; its tables in the shared schema
stay, unreachable through the API.

A table's definition — its columns, relations and indexes — is kept in memory, since every request that
reads or writes a table needs it. The database notifies every change to the definition tables, whoever
makes it, on the `morphdb_metadata` channel, and each instance forgets the definitions of the project
the change belongs to. The instance that made a change reads the new definition on the very next
request; another instance on the same database follows as soon as the notification reaches it. While an
instance is not listening — starting up, or after losing that connection — it keeps nothing and reads
every definition from the database.

## Request Scoping

```
X-Project-Id header → SecurityContextMiddleware ─┐
Authorization: Bearer → CredentialAuthenticationMiddleware ─┴→ SecurityContext (ambient) → RLS / write pipeline
                         (secret, or a token → JWT bearer handler)
```

The project header scopes a request to a schema namespace via `IProjectContextAccessor`; **it is
never a credential.** Credentials are separate and opt-in:

- **No master secret injected — the default.** The service carries no authentication of its own;
  access control belongs to the deployment (private binding, or an authenticating proxy in front).
- **`Security__MasterSecret` injected.** `CredentialAuthenticationMiddleware` requires a credential on
  every request but the health and metrics probes, and fills in `SecurityContext.Role` from the secret
  that authenticated — which is what the `{{role}}` placeholder in a policy then resolves to.
- **`Security__Tokens__Issuer` and `__Audience` set as well.** A bearer value that parses as a JSON Web
  Token is checked by ASP.NET Core's JWT bearer handler — signature against the issuer's discovered
  keys, issuer, audience, lifetime — and the request runs as the person it names: `sub` → `{{user_id}}`,
  the role claim (`Security__Tokens__RoleClaim`, default `role`) → `{{role}}`, every top-level claim →
  `{{claims.x}}`. A token never bypasses row-level security: one claiming `master` or `service` is
  refused, and one that fails a check is refused rather than read as anonymous. The context also records
  that the caller came in with a token, and such a caller's statements run as a database role of their own
  that owns no table. Every table has row-level security on, so PostgreSQL shows that role only what a policy
  admits — and no row of a table with no policy — while a secret reads such a table as its owner does, with
  row-level security forced only where there is a policy to hold the owner to. A token changes
  rows only: the routes that change tables, views or policies refuse it, so a person cannot rewrite the policy
  that person is held to. Tokens require the master
  secret — start-up refuses an issuer without one, since a token means nothing while an anonymous request
  may do anything.

The two middlewares are separate deliberately. `SecurityContextMiddleware` only acts when the
project header is present and parses, so enforcement placed inside it could be skipped by omitting
that header; the credential check runs on every non-exempt request regardless of what it carries.

## Virtual Constraint Architecture

Integrity constraints are physically enforced — the database is the final backstop — while the
write pipeline validates the same rules ahead of it, so a caller's mistake answers a clean 4xx
before it ever reaches a physical violation (and a physical violation that does surface is
translated to the same error contract). The one deliberate exception is CHECK: its expressions
live in the logical-name world, so it stays application-layer — materializing it physically would
tie every rename to a constraint rebuild. A CHECK that reads a column the request does not write is judged
on the row the statement returns, inside its transaction: the row is locked by then, so a change made at the
same moment to the other column cannot slip past it, and a refusal undoes the write.

### Physical vs Virtual Constraints

| Constraint Type | Physical | Virtual | Rationale |
|-----------------|----------|---------|-----------|
| Primary Key (PK) | ✅ | | Identity and lookups |
| Index | ✅ | | Query performance |
| Foreign Key (FK) | ✅ | | Referential integrity under concurrency; dropping a referenced table requires releasing the relation first (`TABLE_HAS_DEPENDENTS`). A relation that resolves to `enforceOnWrite=false` — declared on the relation, or taken from the project's `defaultEnforceOnWrite` — gets no physical constraint either, since turning off only one of the two layers would leave the database still rejecting the write. The resolution happens when the relation is created, so the constraint and the metadata are decided together |
| NOT NULL | ✅ | | Required values cannot depend on every writer behaving |
| UNIQUE | ✅ | | Uniqueness is a race unless the database enforces it |
| DEFAULT | ✅ | | Applied by DDL; pipeline transformers add context-based values on top |
| CHECK | | ✅ | Expressions reference logical names; kept virtual for rename flexibility |

### Write Pipeline Architecture

```
┌─────────────────────────────────────────────────────────────┐
│                     Write Request                           │
│              (Insert/Update/Delete)                         │
└─────────────────────────────────────────────────────────────┘
                              │
                              ▼
┌─────────────────────────────────────────────────────────────┐
│                    WritePipeline                            │
│                                                             │
│  Phase 1: TRANSFORMERS (data modification)                  │
│  ├── DefaultValueApplier     (static/computed defaults)     │
│  ├── TimestampApplier        (_created_at, _updated_at)     │
│  ├── VersionApplier          (_version for optimistic lock) │
│  ├── AuditFieldApplier       (_created_by, _updated_by)     │
│  └── SoftDeleteApplier       (_deleted_at for soft delete)  │
│                                                             │
│  Phase 2: VALIDATORS (constraint validation, ahead of DDL)  │
│  ├── RequiredValidator       (NOT NULL, friendly 400)       │
│  ├── UniqueValidator         (with conditional support)     │
│  ├── ForeignKeyValidator     (reference existence check)    │
│  └── CheckValidator          (expression evaluation)        │
│                                                             │
│  Phase 3: EXECUTOR (database write)                         │
│  └── PostgresWriteExecutor   (actual SQL execution)         │
└─────────────────────────────────────────────────────────────┘
                              │
                              ▼
┌─────────────────────────────────────────────────────────────┐
│                      PostgreSQL                             │
└─────────────────────────────────────────────────────────────┘
```

### WriteOptions for Flexibility

```csharp
// Standard write - full validation
WriteOptions.Default

// Bulk import - deferred validation for performance
WriteOptions.BulkImport

// Custom options
new WriteOptions {
    ValidateRequired = true,
    ValidateForeignKeys = false,  // Skip FK checks
    ApplyTimestamps = true,
    ApplyVersion = false
}
```

### Soft Delete Pattern

When `SoftDeleteEnabled = true`:
- DELETE operations become UPDATE (_deleted_at = NOW())
- SELECT queries automatically filter `_deleted_at IS NULL`
- Preserves referential integrity and audit trail

## Data Types

The column type vocabulary — every accepted name, its aliases and the PostgreSQL column it is
stored in — is kept in one place, [API.md · Column types](API.md#column-types), so that it cannot
drift from what the server accepts. This document does not repeat it.
