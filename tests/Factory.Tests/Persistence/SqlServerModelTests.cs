using Factory.Contracts.Workflow;
using Factory.Orchestrator.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Factory.Tests.Persistence;

/// <summary>
/// Checks the SQL Server side without a server: the checked-in migration matches the model,
/// and the queries the engine relies on translate to T-SQL.
/// </summary>
public sealed class SqlServerModelTests
{
    private static FactoryDbContext SqlServerContext() => new DesignTimeDbContextFactory().CreateDbContext([]);

    [Fact]
    public void Migrations_AreUpToDateWithTheModel()
    {
        using var db = SqlServerContext();

        Assert.False(db.Database.HasPendingModelChanges(), "Run: dotnet ef migrations add <Name> --project src/Factory.Orchestrator");
        Assert.Contains(db.Database.GetMigrations(), m => m.EndsWith("_InitialCreate", StringComparison.Ordinal));
    }

    [Fact]
    public void Model_UsesTheFactorySchema_AndStoresStagesAsText()
    {
        using var db = SqlServerContext();
        var run = db.Model.FindEntityType(typeof(WorkflowRun))!;

        Assert.Equal("factory", run.GetSchema());
        Assert.Equal("WorkflowRuns", run.GetTableName());
        Assert.Equal("nvarchar(32)", run.FindProperty(nameof(WorkflowRun.Stage))!.GetColumnType());
        Assert.True(run.FindProperty(nameof(WorkflowRun.ConcurrencyStamp))!.IsConcurrencyToken);
    }

    [Fact]
    public void EngineQueries_TranslateToTSql()
    {
        using var db = SqlServerContext();

        var active = db.Runs.Where(r => r.ItemId == "FEAT-001" && r.Stage != WorkflowStage.Completed && r.Stage != WorkflowStage.Failed)
            .Select(r => r.Id).ToQueryString();
        var recovery = db.Runs.Where(r => r.IsExecuting || r.Stage == WorkflowStage.Intake || r.Stage == WorkflowStage.ParallelReview)
            .ToQueryString();
        var detail = db.Runs.Include(r => r.Steps.OrderBy(s => s.Sequence)).Where(r => r.Id == Guid.Empty).ToQueryString();

        Assert.Contains("[factory].[WorkflowRuns]", active, StringComparison.Ordinal);
        Assert.Contains("N'Completed'", active, StringComparison.Ordinal);
        Assert.Contains("N'ParallelReview'", recovery, StringComparison.Ordinal);
        Assert.Contains("[factory].[WorkflowStepLogs]", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void InitialMigration_ContainsNoDestructiveDdl()
    {
        var root = Factory.Tests.Infrastructure.RepoPaths.Root;
        var migration = Directory.GetFiles(Path.Combine(root, "src", "Factory.Orchestrator", "Persistence", "Migrations"), "*_InitialCreate.cs").Single();
        var text = File.ReadAllText(migration);

        Assert.DoesNotContain("DropTable", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DropColumn", text, StringComparison.Ordinal);
        Assert.Contains("forward-only", text, StringComparison.Ordinal);
    }
}
