# SampleSales – project notes

This file is owned by the project, not by the factory: the factory's `CLAUDE.md` template imports it, so put
project-specific notes here and the factory-managed files stay unchanged (and upgradeable).

- `SampleSales.sln` / `SampleApp/` – .NET 10 Blazor Web App (Interactive Server, MudBlazor) with EF Core on SQL Server.
- `Database/` – numbered, idempotent T-SQL scripts. The schema is owned here, not by EF migrations.
- `Reports/SSRS/` – SSRS `.rdl` reports (2016 schema). `Reports/PowerBI/` – Power BI projects (`.pbip` / TMDL).

Build and test from the repository root with `dotnet build SampleSales.sln` and `dotnet test SampleSales.sln`.
Times are stored in UTC (`*Utc` columns) and converted only in the UI.
