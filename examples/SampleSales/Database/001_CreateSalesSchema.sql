/*
    001_CreateSalesSchema.sql
    Idempotent: safe to run any number of times. Never drops or truncates.
*/
SET XACT_ABORT ON;
SET NOCOUNT ON;

IF SCHEMA_ID(N'sales') IS NULL
    EXEC (N'CREATE SCHEMA sales AUTHORIZATION dbo;');
GO

IF OBJECT_ID(N'sales.Customer', N'U') IS NULL
BEGIN
    CREATE TABLE sales.Customer
    (
        CustomerId  INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Customer PRIMARY KEY,
        Name        NVARCHAR(200)      NOT NULL,
        Region      NVARCHAR(20)       NOT NULL
            CONSTRAINT CK_Customer_Region CHECK (Region IN (N'North', N'South', N'East', N'West'))
    );
END;
GO

IF OBJECT_ID(N'sales.SalesOrder', N'U') IS NULL
BEGIN
    CREATE TABLE sales.SalesOrder
    (
        SalesOrderId  INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_SalesOrder PRIMARY KEY,
        CustomerId    INT                NOT NULL
            CONSTRAINT FK_SalesOrder_Customer REFERENCES sales.Customer (CustomerId),
        OrderDateUtc  DATETIME2(0)       NOT NULL,
        TotalAmount   DECIMAL(18, 2)     NOT NULL CONSTRAINT CK_SalesOrder_TotalAmount CHECK (TotalAmount >= 0)
    );
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_SalesOrder_OrderDateUtc' AND object_id = OBJECT_ID(N'sales.SalesOrder'))
    CREATE NONCLUSTERED INDEX IX_SalesOrder_OrderDateUtc ON sales.SalesOrder (OrderDateUtc) INCLUDE (CustomerId, TotalAmount);
GO
