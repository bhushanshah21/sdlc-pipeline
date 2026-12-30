using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Agents;

/// <summary>
/// Checks every schema against the real Claude Code CLI. Opt-in: set FACTORY_TEST_CLAUDE_CLI to the CLI to run
/// (e.g. <c>claude</c>, or the full path to claude.exe on Windows). Without it the test returns at once.
/// <para>
/// It costs nothing and needs no sign-in: the CLI is started with an empty prompt, so it compiles the
/// <c>--json-schema</c> argument and then stops with "Input must be provided" before any model call.
/// </para>
/// </summary>
public sealed class ClaudeCliSchemaIntegrationTests
{
    private static readonly string? Cli = Environment.GetEnvironmentVariable("FACTORY_TEST_CLAUDE_CLI");

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheRealCli_AcceptsTheCliCopyOfEverySchema_AndRejectsTheRawDraft202012Text()
    {
        if (string.IsNullOrWhiteSpace(Cli))
        {
            return; // Opt-in only.
        }

        using var dir = new TempDirectory();
        var runner = new ProcessRunner();

        // Control: the unconverted schema reproduces the original failure, so this test can tell the difference.
        var raw = await CompileAsync(runner, dir.Path, SchemaCatalog.GetSchemaText(Factory.Contracts.Artifacts.ArtifactKind.Intake));
        Assert.Contains("is not a valid JSON Schema", raw, StringComparison.Ordinal);

        foreach (var kind in SchemaCatalog.AllKinds)
        {
            var output = await CompileAsync(runner, dir.Path, ClaudeCliSchema.ToCliSchema(SchemaCatalog.GetSchemaText(kind)));
            Assert.DoesNotContain("--json-schema", output, StringComparison.Ordinal);
            Assert.Contains("Input must be provided", output, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheRealCli_AcceptsTheLiveProgressArguments_StreamJsonWithVerbose()
    {
        if (string.IsNullOrWhiteSpace(Cli))
        {
            return; // Opt-in only.
        }

        using var dir = new TempDirectory();
        var runner = new ProcessRunner();
        var schema = ClaudeCliSchema.ToCliSchema(SchemaCatalog.GetSchemaText(Factory.Contracts.Artifacts.ArtifactKind.DevResult));

        // Without --verbose the CLI refuses stream-json in print mode ("requires --verbose"), but only after it has a prompt,
        // so that control is not run here: it could reach the model on a signed-in machine. The empty prompt below cannot.
        var options = new Factory.Orchestrator.Configuration.FactoryOptions();
        var args = ClaudeAgentRunner.BuildArguments("developer", schema, new Factory.Orchestrator.Configuration.FactoryPaths(dir.Path, options), options.Claude)
            .Where(a => a is not ("--agent" or "developer")) // no agent file in this temp folder; the output arguments are under test
            .ToList();
        Assert.Equal(["-p", "--output-format", "stream-json", "--verbose", "--json-schema"], args.Take(5));
        var result = await runner.RunAsync(new ProcessSpec(Cli, args, dir.Path, "", TimeSpan.FromSeconds(60)), default);
        var output = result.StandardOutput + result.StandardError;
        Assert.DoesNotContain("requires --verbose", output, StringComparison.Ordinal);
        Assert.DoesNotContain("--json-schema", output, StringComparison.Ordinal);
        Assert.Contains("Input must be provided", output, StringComparison.Ordinal);
    }

    private static async Task<string> CompileAsync(ProcessRunner runner, string workingDirectory, string schema)
    {
        var result = await runner.RunAsync(
            new ProcessSpec(Cli!, ["-p", "--output-format", "json", "--json-schema", schema], workingDirectory, "", TimeSpan.FromSeconds(60)),
            CancellationToken.None);
        return result.StandardOutput + result.StandardError;
    }
}
