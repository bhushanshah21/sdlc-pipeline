using Factory.Contracts.Intake;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Intake;
using Factory.Orchestrator.Memory;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Projects;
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

        // Projects: every run belongs to a registered project repository with its own backlog/ (Markdown intake).
        // To move a project off Markdown, give RegistryProjectContextProvider a Jira/Freshdesk MCP-backed IIntakeProvider.
        services.AddSingleton<RegistryProjectContextProvider>();
        services.AddSingleton<IProjectContextProvider>(sp => sp.GetRequiredService<RegistryProjectContextProvider>());
        services.AddSingleton(sp => new FactoryAssetCatalog(sp.GetRequiredService<FactoryPaths>(), sp.GetRequiredService<IOptions<FactoryOptions>>().Value));
        services.AddSingleton(sp => new ProjectAssetService(sp.GetRequiredService<FactoryAssetCatalog>(), sp.GetService<TimeProvider>()));
        services.AddSingleton<ProjectRegistry>();
        services.AddSingleton<GhCliPullRequestPublisher>();
        services.AddSingleton<IPullRequestPublisher>(sp =>
            sp.GetRequiredService<IOptions<FactoryOptions>>().Value.PullRequests.Enabled
                ? sp.GetRequiredService<GhCliPullRequestPublisher>()
                : new DisabledPullRequestPublisher());
        services.AddSingleton<IIntakeProvider>(NullIntakeProvider.Instance);

        services.AddSingleton<IArtifactSchemaValidator, JsonSchemaArtifactValidator>();
        services.AddSingleton<IArtifactStore>(sp => new FileArtifactStore(sp.GetRequiredService<IProjectContextProvider>()));
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        // Live progress for the run page: each agent's latest steps (from the CLI's stream) and what git says it changed.
        services.AddSingleton<IAgentProgressStore, InMemoryAgentProgressStore>();
        services.AddSingleton<IWorkingTreeChanges, GitWorkingTreeChanges>();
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

        // Desktop / Mobile screenshots of the Design stage's mockups (skipped in Simulated mode).
        services.AddSingleton<Design.PlaywrightMockupCapture>();
        services.AddSingleton<Design.IMockupCapture>(sp =>
            sp.GetRequiredService<IOptions<FactoryOptions>>().Value.Claude.Mode == AgentRunnerMode.Simulated
                ? new Design.NoopMockupCapture()
                : sp.GetRequiredService<Design.PlaywrightMockupCapture>());

        AddEpisodicMemory(services);

        services.AddSingleton<IRunQueue, ChannelRunQueue>();
        services.AddSingleton<IRunNotifier, RunNotifier>();
        services.AddSingleton<IWorkflowEngine, WorkflowEngine>();
        services.AddSingleton<WorkflowQueries>();

        services.AddHostedService<DatabaseMigrator>();
        services.AddHostedService<WorkflowWorker>();
        services.AddHostedService<MemoryCurationWorker>();
        return services;
    }

    /// <summary>Embedder, vector store (Qdrant or in-memory), pre-flight recall, the curator and its queue.</summary>
    private static void AddEpisodicMemory(IServiceCollection services)
    {
        services.AddHttpClient(nameof(QdrantMemoryStore));
        services.AddHttpClient(nameof(HttpEmbeddingService));

        services.TryAddSingleton<IEmbeddingService>(sp =>
        {
            var embedding = sp.GetRequiredService<IOptions<FactoryOptions>>().Value.Memory.Embedding;
            return embedding.Provider == EmbeddingProvider.Local
                ? new LocalHashingEmbeddingService(embedding.Dimensions ?? LocalHashingEmbeddingService.DefaultDimensions)
                : new HttpEmbeddingService(sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(HttpEmbeddingService)), embedding);
        });

        services.TryAddSingleton<IMemoryStore>(sp =>
        {
            var memory = sp.GetRequiredService<IOptions<FactoryOptions>>().Value.Memory;
            if (memory.Store == MemoryStoreKind.InMemory)
            {
                var file = string.IsNullOrWhiteSpace(memory.InMemoryFilePath)
                    ? null
                    : Path.IsPathRooted(memory.InMemoryFilePath)
                        ? memory.InMemoryFilePath
                        : Path.Combine(sp.GetRequiredService<FactoryPaths>().RepositoryRoot, memory.InMemoryFilePath);
                return new InMemoryMemoryStore(file);
            }

            return new QdrantMemoryStore(sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(QdrantMemoryStore)), memory.Qdrant);
        });

        services.TryAddSingleton<IMemoryRecall>(sp =>
            sp.GetRequiredService<IOptions<FactoryOptions>>().Value.Memory.Enabled
                ? ActivatorUtilities.CreateInstance<MemoryRecallService>(sp)
                : new NullMemoryRecall());
        services.TryAddSingleton<IMemoryCurationQueue, ChannelMemoryCurationQueue>();
        services.TryAddSingleton<IMemoryCurator, MemoryCurator>();
        services.TryAddSingleton<MemoryExplorer>();
    }
}
