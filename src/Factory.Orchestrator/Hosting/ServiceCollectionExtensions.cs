using Factory.Contracts.Intake;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Intake;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Hosting;

public static class ServiceCollectionExtensions
{
    public const string ConnectionStringName = "FactoryDb";

    /// <summary>Registers the intake provider, agent runner, EF Core state store, workflow engine and background worker.</summary>
    public static IServiceCollection AddFactoryOrchestrator(this IServiceCollection services, IConfiguration configuration, string contentRoot)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<FactoryOptions>().Bind(configuration.GetSection(FactoryOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp => FactoryPaths.FromOptions(sp.GetRequiredService<IOptions<FactoryOptions>>().Value, contentRoot));

        var connection = configuration.GetConnectionString(ConnectionStringName)
            ?? throw new InvalidOperationException($"Connection string '{ConnectionStringName}' is not configured.");
        services.AddDbContextFactory<FactoryDbContext>(db => db.UseSqlServer(connection, sql =>
        {
            sql.MigrationsHistoryTable("__EFMigrationsHistory", "factory");
            sql.EnableRetryOnFailure(maxRetryCount: 5);
        }));

        // Intake: swap this registration for a Jira/Freshdesk MCP-backed IIntakeProvider later.
        services.AddSingleton(sp => new MarkdownIntakeProvider(
            sp.GetRequiredService<FactoryPaths>(),
            sp.GetRequiredService<IOptions<FactoryOptions>>().Value,
            sp.GetRequiredService<ILogger<MarkdownIntakeProvider>>()));
        services.AddSingleton<IIntakeProvider>(sp => sp.GetRequiredService<MarkdownIntakeProvider>());
        services.AddSingleton<IBacklogAuthoring>(sp => sp.GetRequiredService<MarkdownIntakeProvider>());
        services.AddSingleton<IBacklogChangeSource>(sp => sp.GetRequiredService<MarkdownIntakeProvider>());

        services.AddSingleton<IArtifactSchemaValidator, JsonSchemaArtifactValidator>();
        services.AddSingleton<IArtifactStore, FileArtifactStore>();
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton<ClaudeAgentRunner>();
        services.AddSingleton<SimulatedAgentRunner>();
        services.AddSingleton<IAgentRunner>(sp =>
            sp.GetRequiredService<IOptions<FactoryOptions>>().Value.Claude.Mode == AgentRunnerMode.Simulated
                ? sp.GetRequiredService<SimulatedAgentRunner>()
                : sp.GetRequiredService<ClaudeAgentRunner>());

        // Orchestrator-side build/test check of the developer's work (skipped in Simulated mode).
        services.AddSingleton<CommandWorkspaceVerifier>();
        services.AddSingleton<IWorkspaceVerifier>(sp =>
            sp.GetRequiredService<IOptions<FactoryOptions>>().Value.Claude.Mode == AgentRunnerMode.Simulated
                ? new NoopWorkspaceVerifier()
                : sp.GetRequiredService<CommandWorkspaceVerifier>());

        services.AddSingleton<IRunQueue, ChannelRunQueue>();
        services.AddSingleton<IRunNotifier, RunNotifier>();
        services.AddSingleton<IWorkflowEngine, WorkflowEngine>();
        services.AddSingleton<WorkflowQueries>();

        services.AddHostedService<DatabaseMigrator>();
        services.AddHostedService<WorkflowWorker>();
        return services;
    }
}
