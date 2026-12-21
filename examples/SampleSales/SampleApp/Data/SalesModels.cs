namespace SampleApp.Data;

public sealed class Customer
{
    public int CustomerId { get; set; }
    public required string Name { get; set; }
    public required string Region { get; set; }
    public List<SalesOrder> Orders { get; set; } = [];
}

public sealed class SalesOrder
{
    public int SalesOrderId { get; set; }
    public int CustomerId { get; set; }
    public Customer? Customer { get; set; }

    /// <summary>Always stored in UTC.</summary>
    public DateTime OrderDateUtc { get; set; }

    public decimal TotalAmount { get; set; }
}

/// <summary>Row returned by sales.usp_MonthlySalesReport.</summary>
public sealed class MonthlySalesRow
{
    public int SalesYear { get; set; }
    public int SalesMonth { get; set; }
    public int OrderCount { get; set; }
    public decimal TotalAmount { get; set; }
}
