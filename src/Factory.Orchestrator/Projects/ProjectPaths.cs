using System.Text.RegularExpressions;
using Factory.Orchestrator.Configuration;

namespace Factory.Orchestrator.Projects;

/// <summary>
/// Where things live inside a project repository. A project uses the same layout the factory used to have:
/// <c>backlog/</c>, <c>.claude/agents</c>, <c>.claude/rules</c>, <c>CLAUDE.md</c>, <c>.sdlc/schemas</c>,
/// <c>.sdlc/runs</c> (git-ignored) and <c>.factory/manifest.json</c>, with the codebase at the root.
/// </summary>
public static partial class ProjectPaths
{
    public const string ManifestRelativePath = ".factory/manifest.json";
    public const string RunsRelativePath = ".sdlc/runs";
    public const string SchemasRelativePath = ".sdlc/schemas";
    public const string AgentsRelativePath = ".claude/agents";

    /// <summary>Paths for a project: the repository root is the workspace; tools stay in the factory.</summary>
    public static FactoryPaths For(string projectRoot, string factoryRoot) =>
        new(projectRoot, new FactoryOptions
        {
            BacklogPath = "backlog",
            WorkspacePath = ".",
            RunsPath = RunsRelativePath,
            SchemasPath = SchemasRelativePath,
            AgentsPath = AgentsRelativePath,
        }, factoryRoot);

    public static string ManifestPath(string projectRoot) => Path.Combine(projectRoot, ".factory", "manifest.json");

    /// <summary>Full path without a trailing separator (except for a drive or file-system root).</summary>
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full);
        return full.Length > (root?.Length ?? 0) ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    /// <summary>Path comparison as the OS does it: case-insensitive on Windows and macOS, case-sensitive on Linux.</summary>
    public static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool SamePath(string a, string b) => string.Equals(Normalize(a), Normalize(b), PathComparison);

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or anywhere below it.</summary>
    public static bool IsSameOrInside(string path, string folder)
    {
        var p = Normalize(path);
        var f = Normalize(folder);
        if (string.Equals(p, f, PathComparison))
        {
            return true;
        }

        var prefix = f.EndsWith(Path.DirectorySeparatorChar) ? f : f + Path.DirectorySeparatorChar;
        return p.StartsWith(prefix, PathComparison);
    }

    /// <summary>Turns a display name into a project key: lower case letters, digits and single dashes.</summary>
    public static string ToKey(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var key = NonKeyChars().Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');
        return key.Length > 64 ? key[..64].TrimEnd('-') : key;
    }

    public static bool IsValidKey(string? key) => !string.IsNullOrEmpty(key) && key.Length <= 64 && KeyPattern().IsMatch(key);

    /// <summary>Accepts "owner/repo", "https://github.com/owner/repo(.git)" or "git@github.com:owner/repo.git".</summary>
    public static string? ParseGitHubRepository(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = GitHubPattern().Match(value.Trim());
        return match.Success ? $"{match.Groups["owner"].Value}/{match.Groups["repo"].Value}" : null;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonKeyChars();

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"^(?:(?:https?://|ssh://git@|git@)github\.com[/:])?(?<owner>[A-Za-z0-9](?:[A-Za-z0-9-]{0,38}))/(?<repo>[A-Za-z0-9._-]+?)(?:\.git)?/?$")]
    private static partial Regex GitHubPattern();
}
