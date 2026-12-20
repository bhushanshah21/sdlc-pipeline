using Microsoft.EntityFrameworkCore;

namespace Factory.Orchestrator.Persistence;

public sealed class FactoryDbContext(DbContextOptions<FactoryDbContext> options) : DbContext(options)
{
    public DbSet<WorkflowRun> Runs => Set<WorkflowRun>();

    public DbSet<WorkflowStepLog> StepLogs => Set<WorkflowStepLog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("factory");

        modelBuilder.Entity<WorkflowRun>(run =>
        {
            run.ToTable("WorkflowRuns");
            run.HasKey(r => r.Id);
            run.Property(r => r.ItemId).HasMaxLength(64).IsRequired();
            run.Property(r => r.ItemTitle).HasMaxLength(256).IsRequired();
            run.Property(r => r.ItemType).HasMaxLength(32);
            run.Property(r => r.ItemPriority).HasMaxLength(32);
            run.Property(r => r.Source).HasMaxLength(32).IsRequired();
            run.Property(r => r.SourceReference).HasMaxLength(512);
            run.Property(r => r.Stage).HasConversion<string>().HasMaxLength(32);
            run.Property(r => r.FailedAtStage).HasConversion<string>().HasMaxLength(32);
            run.Property(r => r.CreatedBy).HasMaxLength(128).IsRequired();
            run.Property(r => r.TotalCostUsd).HasPrecision(18, 6);
            run.Property(r => r.ConcurrencyStamp).IsConcurrencyToken();

            run.HasIndex(r => r.Stage);
            run.HasIndex(r => r.ItemId);
            run.HasIndex(r => r.UpdatedUtc);

            run.HasMany(r => r.Steps)
                .WithOne(s => s.Run)
                .HasForeignKey(s => s.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowStepLog>(step =>
        {
            step.ToTable("WorkflowStepLogs");
            step.HasKey(s => s.Id);
            step.Property(s => s.Stage).HasConversion<string>().HasMaxLength(32);
            step.Property(s => s.Outcome).HasConversion<string>().HasMaxLength(32);
            step.Property(s => s.AgentName).HasMaxLength(64);
            step.Property(s => s.Actor).HasMaxLength(128).IsRequired();
            step.Property(s => s.Message).HasMaxLength(2000);
            step.Property(s => s.AgentSessionId).HasMaxLength(128);
            step.Property(s => s.CostUsd).HasPrecision(18, 6);
            step.HasIndex(s => new { s.RunId, s.Sequence }).IsUnique();
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        RefreshConcurrencyStamps();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        RefreshConcurrencyStamps();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void RefreshConcurrencyStamps()
    {
        foreach (var entry in ChangeTracker.Entries<WorkflowRun>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.ConcurrencyStamp = Guid.NewGuid();
            }
        }
    }
}

