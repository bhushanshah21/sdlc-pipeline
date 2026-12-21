---
version: 1.0.0
database: sqlserver
paths:
  - "**/*.sql"
  - "**/Data/**/*.cs"
  - "**/Persistence/**/*.cs"
  - "**/Migrations/**/*.cs"
  - "**/*DbContext*.cs"
---

# SQL Server and T-SQL rules

Applies on top of `data-access.md`. Provider: `Microsoft.EntityFrameworkCore.SqlServer` (`UseSqlServer`), ADO.NET
through `Microsoft.Data.SqlClient`.

## Injection and privileges

- ADO.NET parameters are `SqlParameter` with an explicit `SqlDbType` and size.
- In T-SQL, never build dynamic SQL from input. If dynamic SQL is unavoidable, use `sp_executesql` with typed
  parameters and `QUOTENAME` for identifiers; never `EXEC(@sql)` with concatenated input.
- Application logins get `EXECUTE`/`SELECT` (and the DML they need) on the schemas they use, never `db_owner`.

## Idempotent scripts

- `IF OBJECT_ID(N'schema.Table', N'U') IS NULL` before `CREATE TABLE`.
- `IF COL_LENGTH(N'schema.Table', N'Column') IS NULL` before `ALTER TABLE ... ADD`.
- `IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_...' AND object_id = OBJECT_ID(N'schema.Table'))`
  before `CREATE INDEX`.
- `CREATE OR ALTER PROCEDURE/VIEW/FUNCTION/TRIGGER`.
- Upserts use `MERGE` with `HOLDLOCK`, or `UPDATE` then `INSERT ... WHERE NOT EXISTS` inside one transaction.
- Never rely on `dbo` defaults: schema-qualify every object.

## Naming and types

- Constraints: `PK_Table`, `FK_Child_Parent`, `UQ_Table_Columns`, `IX_Table_Columns`, `CK_Table_Rule`,
  `DF_Table_Column`. A new `NOT NULL` column gets a named default constraint (`DF_Table_Column`).
- `DATETIME2` for UTC instants in `*Utc` columns (`DATETIMEOFFSET` only when the offset itself matters);
  `DECIMAL(18,2)` for money; `NVARCHAR(n)` for text, `NVARCHAR(MAX)` only when needed.

## T-SQL style

- `SET NOCOUNT ON;` in procedures; `SET XACT_ABORT ON;` around multi-statement changes.
- Optional filters use `(@Region IS NULL OR c.Region = @Region)` with `OPTION (RECOMPILE)` when plans vary widely.
- Long-running index builds on large tables: `WITH (ONLINE = ON)` only where the edition supports it; otherwise plan
  the change for a maintenance window and say so in the plan.
