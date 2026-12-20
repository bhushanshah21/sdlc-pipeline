/*
    003_SeedSampleData.sql
    Idempotent seed for local development only. Inserts rows that are missing; never deletes.
*/
SET NOCOUNT ON;

MERGE sales.Customer AS target
USING (VALUES
    (N'Contoso Retail',   N'North'),
    (N'Fabrikam Outlet',  N'South'),
    (N'Northwind Market', N'East'),
    (N'Adventure Works',  N'West')
) AS source (Name, Region)
ON target.Name = source.Name
WHEN NOT MATCHED BY TARGET THEN
    INSERT (Name, Region) VALUES (source.Name, source.Region);

IF NOT EXISTS (SELECT 1 FROM sales.SalesOrder)
BEGIN
    INSERT INTO sales.SalesOrder (CustomerId, OrderDateUtc, TotalAmount)
    SELECT c.CustomerId, v.OrderDateUtc, v.TotalAmount
    FROM (VALUES
        (N'Contoso Retail',   CAST('2026-10-03T17:00:00' AS DATETIME2(0)), 1250.00),
        (N'Fabrikam Outlet',  CAST('2026-10-18T09:30:00' AS DATETIME2(0)),  640.50),
        (N'Northwind Market', CAST('2026-11-07T21:15:00' AS DATETIME2(0)), 2310.75),
        (N'Adventure Works',  CAST('2026-11-30T06:30:00' AS DATETIME2(0)),  980.00),
        (N'Contoso Retail',   CAST('2026-12-02T15:45:00' AS DATETIME2(0)), 1575.25)
    ) AS v (CustomerName, OrderDateUtc, TotalAmount)
    INNER JOIN sales.Customer AS c ON c.Name = v.CustomerName;
END;
GO
