using Factory.Orchestrator.Configuration;

namespace Factory.Tests.Infrastructure;

internal static class RepoPaths
{
    /// <summary>The real repository root, found by walking up from the test binaries.</summary>
    public static string Root { get; } =
        FactoryPaths.DiscoverRepositoryRoot(AppContext.BaseDirectory)
        ?? throw new InvalidOperationException("Run the tests from inside the EnterpriseFactory repository.");

    public static string SampleBacklog(string fileName) =>
        Path.Combine(AppContext.BaseDirectory, "TestData", "backlog", fileName);
}
