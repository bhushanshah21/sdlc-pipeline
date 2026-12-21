/*
    002_usp_MonthlySalesReport.sql
    Idempotent (CREATE OR ALTER). Used by the Sales page and Reports/SSRS/MonthlySales.rdl.
*/
SET NOCOUNT ON;
GO

CREATE OR ALTER PROCEDURE sales.usp_MonthlySalesReport
    @FromDateUtc DATETIME2(0),
    @ToDateUtc   DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;

    SELECT
        YEAR(o.OrderDateUtc)   AS SalesYear,
        MONTH(o.OrderDateUtc)  AS SalesMonth,
        COUNT_BIG(*)           AS OrderCount,
        SUM(o.TotalAmount)     AS TotalAmount
    FROM sales.SalesOrder AS o
    WHERE o.OrderDateUtc >= @FromDateUtc
      AND o.OrderDateUtc <  @ToDateUtc
    GROUP BY YEAR(o.OrderDateUtc), MONTH(o.OrderDateUtc)
    ORDER BY SalesYear, SalesMonth;
END;
GO
