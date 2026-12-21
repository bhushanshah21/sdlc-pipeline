using Microsoft.EntityFrameworkCore;

namespace SampleApp.Data;

/// <summary>
/// Maps the tables created by workspace/Database/001_CreateSalesSchema.sql.
/// The schema is owned by those idempotent scripts, so this app never calls EnsureCreated or Migrate.
/// </summary>
public sealed class SalesDbContext(DbContextOptions<SalesDbContext> options) : DbContext(options)
{
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<SalesOrder> SalesOrders => Set<SalesOrder>();
    public DbSet<MonthlySalesRow> MonthlySales => Set<MonthlySalesRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("sales");

        modelBuilder.Entity<Customer>(c =>
        {
            c.ToTable("Customer");
            c.Property(x => x.Name).HasMaxLength(200);
            c.Property(x => x.Region).HasMaxLength(20);
        });

        modelBuilder.Entity<SalesOrder>(o =>
        {
            o.ToTable("SalesOrder");
            o.Property(x => x.TotalAmount).HasPrecision(18, 2);
            o.HasOne(x => x.Customer).WithMany(c => c.Orders).HasForeignKey(x => x.CustomerId);
        });

        modelBuilder.Entity<MonthlySalesRow>(r =>
        {
            r.HasNoKey();
            r.ToView(null);
            r.Property(x => x.TotalAmount).HasPrecision(18, 2);
        });
    }

    /// <summary>Calls the reporting procedure with a parameterised query (no string concatenation).</summary>
    public Task<List<MonthlySalesRow>> GetMonthlySalesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default) =>
        MonthlySales
            .FromSqlInterpolated($"EXEC sales.usp_MonthlySalesReport @FromDateUtc = {fromUtc}, @ToDateUtc = {toUtc}")
            .ToListAsync(cancellationToken);
}
