using Factory.Orchestrator.Projects;
using Microsoft.EntityFrameworkCore;

namespace Factory.Orchestrator.Persistence;

public sealed class FactoryDbContext(DbContextOptions<FactoryDbContext> options) : DbContext(options)
{
    public DbSet<FactoryProject> Projects => Set<FactoryProject>();

    public DbSet<WorkflowRun> Runs => Set<WorkflowRun>();

    public DbSet<WorkflowStepLog> StepLogs => Set<WorkflowStepLog>();

    public DbSet<MemoryCuration> MemoryCurations => Set<MemoryCuration>();

    public DbSet<RuleSuggestionRecord> RuleSuggestions => Set<RuleSuggestionRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("factory");

        modelBuilder.Entity<FactoryProject>(project =>
        {
            project.ToTable("Projects");
            project.HasKey(p => p.Id);
            project.Property(p => p.Key).HasMaxLength(64).IsRequired();
            project.Property(p => p.Name).HasMaxLength(128).IsRequired();
            project.Property(p => p.LocalPath).HasMaxLength(1024).IsRequired();
            project.Property(p => p.GitHubRepository).HasMaxLength(256);
            project.Property(p => p.GitRemoteName).HasMaxLength(64).IsRequired();
            project.Property(p => p.DefaultBranch).HasMaxLength(128).IsRequired();
            project.Property(p => p.BuildCommands).HasMaxLength(2000);
            project.Property(p => p.QaAppProject).HasMaxLength(512);
            project.Property(p => p.InstalledFactoryVersion).HasMaxLength(64);
            project.Property(p => p.CreatedBy).HasMaxLength(128).IsRequired();
            project.HasIndex(p => p.Key).IsUnique();
        });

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
            run.Property(r => r.FactoryVersion).HasMaxLength(128);
            run.Property(r => r.PullRequestUrl).HasMaxLength(512);
            run.Property(r => r.PullRequestError).HasMaxLength(2000);
            run.Property(r => r.PausedBy).HasMaxLength(128);
            run.Property(r => r.PauseReason).HasMaxLength(512);

            run.HasIndex(r => r.Stage);
            run.HasIndex(r => r.ItemId);
            run.HasIndex(r => r.UpdatedUtc);
            run.HasIndex(r => new { r.ProjectId, r.ItemId });

            // Restrict: a project with runs cannot be deleted (archive it instead).
            run.HasOne(r => r.Project)
                .WithMany()
                .HasForeignKey(r => r.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);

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
            step.Property(s => s.AgentVersion).HasMaxLength(32);
            step.Property(s => s.AgentSha256).HasMaxLength(64);
            step.Property(s => s.Actor).HasMaxLength(128).IsRequired();
            step.Property(s => s.Message).HasMaxLength(2000);
            step.Property(s => s.AgentSessionId).HasMaxLength(128);
            step.Property(s => s.CostUsd).HasPrecision(18, 6);
            step.HasIndex(s => new { s.RunId, s.Sequence }).IsUnique();
        });

        modelBuilder.Entity<MemoryCuration>(curation =>
        {
            curation.ToTable("MemoryCurations");
            curation.HasKey(c => c.Id);
            curation.Property(c => c.ItemId).HasMaxLength(64).IsRequired();
            curation.Property(c => c.Outcome).HasConversion<string>().HasMaxLength(16);
            curation.Property(c => c.Status).HasConversion<string>().HasMaxLength(16);
            curation.Property(c => c.RequestedBy).HasMaxLength(128).IsRequired();
            curation.Property(c => c.HumanComment).HasMaxLength(4000);
            curation.Property(c => c.Error).HasMaxLength(4000);
            curation.Property(c => c.EmbeddingModel).HasMaxLength(128);
            curation.Property(c => c.CostUsd).HasPrecision(18, 6);
            curation.HasIndex(c => c.Status);
            curation.HasIndex(c => new { c.RunId, c.Sequence }).IsUnique();
            curation.HasOne(c => c.Run)
                .WithMany(r => r.Curations)
                .HasForeignKey(c => c.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RuleSuggestionRecord>(suggestion =>
        {
            suggestion.ToTable("RuleSuggestions");
            suggestion.HasKey(s => s.Id);
            suggestion.Property(s => s.ItemId).HasMaxLength(64).IsRequired();
            suggestion.Property(s => s.TargetFile).HasMaxLength(256).IsRequired();
            suggestion.Property(s => s.Bullet).HasMaxLength(400).IsRequired();
            suggestion.Property(s => s.Rationale).HasMaxLength(600).IsRequired();
            suggestion.Property(s => s.Status).HasConversion<string>().HasMaxLength(16);
            suggestion.Property(s => s.DecidedBy).HasMaxLength(128);
            suggestion.Property(s => s.DecisionNote).HasMaxLength(1000);
            suggestion.HasIndex(s => s.Status);
            suggestion.HasOne(s => s.Curation)
                .WithMany(c => c.RuleSuggestions)
                .HasForeignKey(s => s.CurationId)
                .OnDelete(DeleteBehavior.Cascade);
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

