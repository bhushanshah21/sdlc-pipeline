using Factory.Orchestrator.Agents;

namespace Factory.Tests.Infrastructure;

/// <summary>Builds throw-away factory roots (with the real master templates) and project repositories for tests.</summary>
internal static class TestProjects
{
    /// <summary>A factory root holding a copy of the real templates/project and .sdlc/schemas.</summary>
    public static TempDirectory CreateFactoryRoot()
    {
        var root = new TempDirectory();
        CopyDirectory(Path.Combine(RepoPaths.Root, "templates", "project"), root.Combine("templates", "project"));
        CopyDirectory(Path.Combine(RepoPaths.Root, ".sdlc", "schemas"), root.Combine(".sdlc", "schemas"));
        CopyDirectory(Path.Combine(RepoPaths.Root, "templates", "design"), root.Combine("templates", "design"));
        File.WriteAllText(root.Combine("EnterpriseFactory.sln"), "");
        return root;
    }

    /// <summary>An empty git repository folder (a .git directory is all the registry checks) with the sample backlog.</summary>
    public static TempDirectory CreateProjectRepository(bool withBacklog = true)
    {
        var project = new TempDirectory();
        Directory.CreateDirectory(project.Combine(".git"));
        if (withBacklog)
        {
            Directory.CreateDirectory(project.Combine("backlog"));
            File.Copy(RepoPaths.SampleBacklog("FEAT-001.md"), project.Combine("backlog", "FEAT-001.md"));
            File.Copy(RepoPaths.SampleBacklog("BUG-001.md"), project.Combine("backlog", "BUG-001.md"));
        }

        return project;
    }

    /// <summary>The version the real master copy of <paramref name="relativePath"/> (under templates/project) declares.</summary>
    public static string TemplateVersion(string relativePath) =>
        Factory.Orchestrator.Projects.AssetFile.ReadVersion(File.ReadAllText(Path.Combine(RepoPaths.Root, "templates", "project", relativePath)))
        ?? throw new InvalidOperationException($"{relativePath} declares no version.");

    public static string AgentVersion(string agent) => TemplateVersion($".claude/agents/{agent}.md");

    public static void CopyDirectory(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }
}

/// <summary>Records every process start and answers from a script (by file name and first arguments) or a queue.</summary>
public sealed class ScriptedProcessRunner : IProcessRunner
{
    private readonly Lock _gate = new();

    public List<ProcessSpec> Specs { get; } = [];

    /// <summary>Optional responder: return null to fall back to the queue or success.</summary>
    public Func<ProcessSpec, ProcessResult?>? Respond { get; set; }

    public Queue<ProcessResult> Results { get; } = new();

    public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Specs.Add(spec);
            var scripted = Respond?.Invoke(spec);
            return Task.FromResult(scripted ?? (Results.TryDequeue(out var r) ? r : Ok("")));
        }
    }

    public static ProcessResult Ok(string stdout) => new(0, stdout, "", TimeSpan.FromMilliseconds(5), false);

    public static ProcessResult Fail(int code, string stderr) => new(code, "", stderr, TimeSpan.FromMilliseconds(5), false);
}
