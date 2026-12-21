using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Tests.Infrastructure;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Agents;

public sealed class WorkspaceVerifierTests : IDisposable
{
    private readonly TempDirectory _root = new();
    private readonly FactoryOptions _options = new();
    private readonly ScriptedProcessRunner _process = new();

    public void Dispose() => _root.Dispose();

    private CommandWorkspaceVerifier Verifier() => new(_process, Options.Create(_options));

    private WorkspaceTarget Target => new(new FactoryPaths(_root.Path, _options).WorkspaceDirectory);

    [Fact]
    public async Task RunsBuildThenTest_InWorkspace_WithoutAShell()
    {
        var result = await Verifier().VerifyAsync(Guid.NewGuid(), Target, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(2, _process.Specs.Count);
        Assert.All(_process.Specs, s => Assert.Equal("dotnet", s.FileName));
        Assert.Equal(["build", "--nologo"], _process.Specs[0].Arguments);
        Assert.Equal(["test", "--nologo", "--no-build"], _process.Specs[1].Arguments);
        Assert.All(_process.Specs, s => Assert.Equal(Path.Combine(_root.Path, "workspace"), s.WorkingDirectory));
    }

    [Fact]
    public async Task StopsAtTheFirstFailure_AndKeepsTheCompilerErrors()
    {
        _process.Results.Enqueue(new ProcessResult(1,
            "Restored.\nSales.razor(42,17): error CS0103: The name '_region' does not exist\nBuild FAILED.", "", TimeSpan.FromSeconds(3), false));

        var result = await Verifier().VerifyAsync(Guid.NewGuid(), Target, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("dotnet build --nologo", result.Command);
        Assert.Contains("error CS0103", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Restored.", result.Output, StringComparison.Ordinal);
        Assert.Single(_process.Specs);
    }

    [Fact]
    public async Task Disabled_SkipsEverything()
    {
        _options.Verification.Enabled = false;

        var result = await Verifier().VerifyAsync(Guid.NewGuid(), Target, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Empty(_process.Specs);
    }

    [Fact]
    public async Task Timeout_IsAFailure()
    {
        _process.Results.Enqueue(new ProcessResult(-1, "", "", TimeSpan.FromSeconds(900), TimedOut: true));

        var result = await Verifier().VerifyAsync(Guid.NewGuid(), Target, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("Timed out", result.Output, StringComparison.Ordinal);
    }

    private sealed class ScriptedProcessRunner : IProcessRunner
    {
        public List<ProcessSpec> Specs { get; } = [];

        public Queue<ProcessResult> Results { get; } = new();

        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
        {
            Specs.Add(spec);
            return Task.FromResult(Results.TryDequeue(out var r) ? r : new ProcessResult(0, "ok", "", TimeSpan.FromSeconds(1), false));
        }
    }
}
