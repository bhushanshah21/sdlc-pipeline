---
version: 1.0.0
database: any
paths:
  - "**/*.sql"
  - "**/*.pgsql"
  - "**/Data/**/*.cs"
  - "**/Persistence/**/*.cs"
  - "**/Migrations/**/*.cs"
  - "**/*DbContext*.cs"
---

# Data access and EF Core rules (every database)

These rules hold for every relational database. The engine-specific rules for this project's database sit next to
this file (`sqlserver.md` for SQL Server, `postgres.md` for PostgreSQL); the factory installs only the ones that match
the project. When this file and an engine file both speak to a point, follow the engine file.

## OWASP: injection and data access (A03:2021)

- All queries are parameterised. In EF Core use LINQ, or `FromSql`/`FromSqlInterpolated`/`ExecuteSql`, which turn
  interpolated values into parameters. Never use `FromSqlRaw`/`ExecuteSqlRaw` with concatenated or interpolated
  input, and never build ADO.NET command text from input.
- Identifiers (table, column, sort column) never come from input unless they are checked against a fixed allow-list
  in code first.
- Least privilege: the application's login or role gets only the rights it needs on the schemas it uses, never
  ownership or administrator rights. Migrations run with a separate, more privileged identity.
- Connection strings and passwords come from user-secrets or environment variables, never from committed config.
- Never log connection strings, passwords or full result sets containing personal data.

## Schema changes

- No `DROP`, `TRUNCATE`, or unfiltered `DELETE`/`UPDATE`. To retire a column, stop reading it and leave it.
- Hand-written scripts are numbered (`004_Description.sql`) and idempotent: running one twice changes nothing.
  Use the existence checks in the engine file.
- New `NOT NULL` columns on existing tables need a default.
- Always schema-qualify objects (`sales.sales_order` / `sales.SalesOrder`), never rely on the default schema.
- Name constraints and indexes explicitly (primary key, foreign key, unique, check, index); the engine file gives
  the naming pattern.

## Query style

- Explicit column lists in `SELECT` and `INSERT`; no `SELECT *`.
- Store instants in UTC in `*Utc` columns (the engine file names the column type). Money is a fixed-point decimal with
  precision 18 and scale 2, never a floating-point type.
- Sargable predicates: no functions on indexed columns in `WHERE` (`OrderDateUtc >= @From`, not
  `YEAR(OrderDateUtc) = @Y`).
- List queries are bounded (`Take`, paging) and ordered by a unique key.

## EF Core

- Configure the model with the Fluent API in `OnModelCreating`; set max lengths and decimal precision.
- Migrations are additive only. Ship them with `dotnet ef migrations script --idempotent`.
- Read paths use `AsNoTracking()`; avoid N+1 with `Include` or a projection. Use optimistic concurrency tokens on rows
  edited by people.
- Do not call `EnsureCreated()` outside tests.
