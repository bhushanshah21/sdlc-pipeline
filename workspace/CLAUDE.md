# workspace/ – target application

This folder is the codebase the factory agents change. Agents run with this folder as their
working directory. The root `CLAUDE.md` and `.claude/rules/*` still apply.

- `SampleSales.sln` / `SampleApp/` – .NET 10 Blazor Web App (Interactive Server, MudBlazor) with EF Core on SQL Server.
- `Database/` – numbered, idempotent T-SQL scripts. The schema is owned here, not by EF migrations.
- `Reports/SSRS/` – SSRS `.rdl` reports (2016 schema). `Reports/PowerBI/` – Power BI projects (`.pbip` / TMDL).

Build and test from this folder with `dotnet build SampleSales.sln` and `dotnet test SampleSales.sln`.
Times are stored in UTC (`*Utc` columns) and converted only in the UI.
