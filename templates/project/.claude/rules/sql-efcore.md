---
version: 1.0.0
paths:
  - "**/*.sql"
  - "**/Data/**/*.cs"
  - "**/Persistence/**/*.cs"
  - "**/Migrations/**/*.cs"
  - "**/*DbContext*.cs"
---

# SQL Server, T-SQL and EF Core rules

## OWASP: injection and data access (A03:2021)

- All queries are parameterised. In EF Core use LINQ, `FromSqlInterpolated`/`FromSql` (which parameterise),
  or `SqlParameter`. Never use `FromSqlRaw`/`ExecuteSqlRaw` with concatenated or interpolated input.
- In T-SQL, never build dynamic SQL from input. If dynamic SQL is unavoidable, use `sp_executesql` with
  typed parameters and `QUOTENAME` for identifiers.
- Least privilege: application logins get `EXECUTE`/`SELECT` on the schemas they need, never `db_owner`.
- Never log connection strings, passwords or full result sets containing personal data.

## Schema changes

- No `DROP`, `TRUNCATE`, or unfiltered `DELETE`/`UPDATE`. To retire a column, stop reading it and leave it.
- Scripts are idempotent and numbered (`004_Description.sql`): `IF OBJECT_ID(N'schema.Table', N'U') IS NULL`,
  `IF COL_LENGTH(N'schema.Table', N'Column') IS NULL`, `IF NOT EXISTS (SELECT 1 FROM sys.indexes ...)`,
  `CREATE OR ALTER PROCEDURE/VIEW/FUNCTION`.
- New `NOT NULL` columns on existing tables need a default constraint.
- Always schema-qualify objects (`sales.SalesOrder`), never rely on `dbo` defaults.
- Name constraints explicitly: `PK_Table`, `FK_Child_Parent`, `IX_Table_Columns`, `CK_Table_Rule`, `DF_Table_Column`.

## T-SQL style

- `SET NOCOUNT ON;` in procedures; `SET XACT_ABORT ON;` around multi-statement changes.
- Explicit column lists in `SELECT` and `INSERT`; no `SELECT *`.
- Use `DATETIME2` and store UTC in `*Utc` columns; `DECIMAL(18,2)` for money.
- Sargable predicates: no functions on indexed columns in `WHERE` (`OrderDateUtc >= @From`, not `YEAR(OrderDateUtc) = @Y`).
- Optional filters use `(@Region IS NULL OR c.Region = @Region)` with `OPTION (RECOMPILE)` when plans vary widely.

## EF Core

- Configure the model with the Fluent API in `OnModelCreating`; set max lengths and decimal precision.
- Migrations are additive only. Ship them with `dotnet ef migrations script --idempotent`.
- Read paths use `AsNoTracking()`. Use optimistic concurrency tokens on rows edited by people.
- Do not call `EnsureCreated()` outside tests.
