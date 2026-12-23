# What MorphDB costs over direct SQL

The same rows and the same work on one PostgreSQL, done twice: as SQL an application would send (Npgsql, pooled,
prepared statements) and through MorphDB's REST API. The two alternate within one run, so a slower minute of the machine falls on both.

```bash
benchmarks/run.sh [rows=100000] [seconds=4] [clients=8]
```

It starts a throwaway PostgreSQL and a Release build of this checkout on the loopback interface, measures, and removes both.
It needs `initdb` and `pg_ctl` on the `PATH` (or `PG_BIN`) and the .NET SDK, and takes about two minutes.

## Result

MorphDB 0.45.1 · PostgreSQL 18.6 · .NET 11.0.101 · Apple M5 Ultra (30 cores), macOS · 2026-12-23. 100,000 rows, 8 clients at once,
three rounds of 4 seconds each way; in brackets the slowest and fastest round.

| work | direct SQL: per second · p50 · p95 | MorphDB: per second · p50 · p95 | throughput | p50 added |
|---|---|---|---|---|
| read one row by its id | 62,696 (62,236–63,213) · 0.12 ms · 0.18 ms | 16,823 (16,206–17,186) · 0.44 ms · 0.57 ms | 0.27× | 0.32 ms |
| list 20 of about 100 rows, filtered and sorted | 40,464 (40,410–40,499) · 0.19 ms · 0.26 ms | 12,647 (12,555–12,699) · 0.57 ms · 0.74 ms | 0.31× | 0.38 ms |
| write one row | 30,417 (29,947–31,090) · 0.23 ms · 0.32 ms | 9,203 (9,048–9,290) · 0.78 ms · 1.08 ms | 0.30× | 0.56 ms |
| write 500 rows together | 455 (448–462) · 14.07 ms · 38.52 ms | 229 (226–234) · 32.11 ms · 61.01 ms | 0.50× | 18.04 ms |
| add a column (one client) | 2,021 · 0.47 ms · 0.72 ms | 83 · 11.48 ms · 16.92 ms | 0.04× | 11.01 ms |

An HTTP request to the service that reads no database (`/health/live`): 43,044 per second · 0.17 ms · 0.25 ms.

## Reading it

- **A read or a single write costs about a third to half a millisecond more, and a machine carries about a quarter to a third as many of
  them.** Of the time added to a read, about half is the HTTP request itself — what any service in front of the database
  costs — and the rest is MorphDB's: finding what the names mean, setting the caller's identity for row-level
  security, shaping the answer.
- **The more one request does, the smaller the share.** Five hundred rows in one request cost twice the time of one SQL statement, not four.
- **Adding a column is twenty-four times slower, and still about eleven milliseconds.** It takes a lock, changes the table, records what
  the column is, the table's version and a change-log entry in one transaction.

## What it does not say

- Client, service and database share one machine and the loopback interface. A network between them adds its round trip to both sides:
  the ratio shrinks, and MorphDB makes more than one round trip to the database a request, so its added time grows with that distance.
- The log flushes of this machine are fast. Where a commit waits for a slower disk, a single write waits for it on both sides and the ratio shrinks.
- The request audit is on, as in every deployment — there is no switch to measure without it. Rate limiting is off, since it would answer `429` long before
  the service is busy. No policies, relations, validation rules, webhooks or subscriptions are declared; each adds its own work.
- One table of four columns and one shape of row. Compare runs of the same machine only: a figure from another is another figure.
