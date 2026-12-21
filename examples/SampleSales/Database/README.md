# Database scripts

Run in numeric order against the `SampleSales` database. Every script is idempotent
(`IF ... IS NULL`, `CREATE OR ALTER`, `MERGE ... WHEN NOT MATCHED`) and none of them drops or truncates.

```bash
sqlcmd -S localhost,1433 -U sa -P "$MSSQL_SA_PASSWORD" -C -Q "IF DB_ID('SampleSales') IS NULL CREATE DATABASE SampleSales;"
for f in Database/0*.sql; do sqlcmd -S localhost,1433 -U sa -P "$MSSQL_SA_PASSWORD" -C -d SampleSales -i "$f"; done
```

New scripts use the next number (`004_...sql`) and follow `.claude/rules/data-access.md` and `.claude/rules/sqlserver.md`.
