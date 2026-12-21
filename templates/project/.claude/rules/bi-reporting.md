---
version: 1.0.0
paths:
  - "**/*.rdl"
  - "**/*.rds"
  - "**/*.rsd"
  - "**/*.pbip"
  - "**/*.tmdl"
  - "**/*.pbir"
  - "**/*.pbism"
  - "**/Reports/**"
---

# SSRS (.rdl) and Power BI (.pbip / TMDL) rules

## SSRS report definitions

- `.rdl` files are XML using the 2016 schema
  (`http://schemas.microsoft.com/sqlserver/reporting/2016/01/reportdefinition`). Keep the file well-formed
  and edit it as XML; preserve `rd:` designer elements and existing `Name` attributes.
- Datasets call stored procedures (`<CommandType>StoredProcedure</CommandType>`); no inline SQL text.
- Every `QueryParameter` maps to a `ReportParameter` with an explicit `DataType` and `Prompt`.
  Optional parameters set `<Nullable>true</Nullable>` and a default.
- Use shared data sources (`DataSourceReference`); never embed credentials or connection strings.
- Element names are unique within the report. Report item names describe their content (`TotalAmount`, not `Textbox12`).
- Currency uses `Format` `C2`; dates use explicit formats. Expressions are in VB syntax (`=Fields!X.Value`).
- When a procedure's result set changes, update `<Fields>` in the same change.

## Power BI projects

- Power BI content is saved as a Power BI Project (`.pbip`) so it is text and diffable:
  `<Name>.SemanticModel/definition/*.tmdl` and `<Name>.Report/`. Never commit `.pbix` binaries.
- TMDL: one table per file under `definition/tables/`; tab indentation; measures with a `formatString`
  and a `displayFolder`; descriptions (`///`) on every measure and table that users see.
- DAX: use `DIVIDE()` instead of `/`; variables (`VAR`/`RETURN`) for repeated expressions; no hard-coded dates.
- Relationships are single-direction unless the plan justifies bidirectional filtering.
- Row-level security roles are defined in TMDL `roles/`; never filter security in report visuals.
- Data sources use parameters for server and database names; no credentials in the model.

## Both

- The SQL objects a report depends on are listed in the plan's `impactedTables`/`impactedReports`.
- Report changes keep existing parameters backward compatible (add optional parameters, do not rename).
