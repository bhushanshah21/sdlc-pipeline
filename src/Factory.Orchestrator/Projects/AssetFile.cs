using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Factory.Orchestrator.Projects;

public enum AssetKind
{
    Agent,
    Rule,
    Instructions,
    Schema,
    Other,
}

/// <summary>Reads the version line and the content hash of a file the factory installs into projects.</summary>
public static partial class AssetFile
{
    /// <summary>
    /// SHA-256 (lower-case hex) of the text with line endings normalised to LF and no BOM, so a Windows checkout
    /// with core.autocrlf=true hashes the same as the factory's copy.
    /// </summary>
    public static string Hash(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalised = text.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalised)));
    }

    public static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken) =>
        Hash(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// The semantic version declared in the file: a <c>version:</c> line in YAML frontmatter (agents, rules), a
    /// <c>version: x.y.z</c> inside a leading HTML comment (CLAUDE.md template). Null when the file declares none (schemas:
    /// the manifest then records the factory version that installed them).
    /// </summary>
    public static string? ReadVersion(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalised = text.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalised.StartsWith("---\n", StringComparison.Ordinal))
        {
            var end = normalised.IndexOf("\n---", 4, StringComparison.Ordinal);
            if (end > 0)
            {
                var match = FrontmatterVersion().Match(normalised[4..end]);
                return match.Success ? match.Groups["v"].Value : null;
            }
        }

        var comment = CommentVersion().Match(normalised);
        return comment.Success ? comment.Groups["v"].Value : null;
    }

    /// <summary>The <c>name:</c> line of an agent's frontmatter, or null.</summary>
    public static string? ReadName(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalised = text.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!normalised.StartsWith("---\n", StringComparison.Ordinal))
        {
            return null;
        }

        var end = normalised.IndexOf("\n---", 4, StringComparison.Ordinal);
        var match = end > 0 ? FrontmatterName().Match(normalised[4..end]) : Match.Empty;
        return match.Success ? match.Groups["n"].Value.Trim() : null;
    }

    /// <summary>
    /// The databases a rule applies to, from a <c>database:</c> line in its frontmatter (<c>sqlserver</c>,
    /// <c>postgres</c>, <c>any</c>). Null when the file has no such line: it applies to every project.
    /// </summary>
    public static ProjectDatabases? ReadDatabases(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normalised = text.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!normalised.StartsWith("---\n", StringComparison.Ordinal))
        {
            return null;
        }

        var end = normalised.IndexOf("\n---", 4, StringComparison.Ordinal);
        var match = end > 0 ? FrontmatterDatabase().Match(normalised[4..end]) : Match.Empty;
        if (!match.Success)
        {
            return null;
        }

        return ProjectDatabasesText.ParseRequirement(match.Groups["d"].Value.Trim().Trim('"', '\''))
            ?? throw new InvalidDataException($"Unknown database '{match.Groups["d"].Value.Trim()}' in frontmatter (use sqlserver, postgres or any).");
    }

    /// <summary>What kind of file a project-relative path is.</summary>
    public static AssetKind KindOf(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var path = relativePath.Replace('\\', '/');
        return path switch
        {
            _ when path.StartsWith(".claude/agents/", StringComparison.Ordinal) && path.EndsWith(".md", StringComparison.Ordinal) => AssetKind.Agent,
            _ when path.StartsWith(".claude/rules/", StringComparison.Ordinal) && path.EndsWith(".md", StringComparison.Ordinal) => AssetKind.Rule,
            "CLAUDE.md" => AssetKind.Instructions,
            _ when path.StartsWith(".sdlc/schemas/", StringComparison.Ordinal) => AssetKind.Schema,
            _ => AssetKind.Other,
        };
    }

    /// <summary>
    /// Compares two semantic versions (major.minor.patch, pre-release ignored for ordering beyond the core).
    /// A missing or unreadable version sorts lowest.
    /// </summary>
    public static int CompareVersions(string? a, string? b)
    {
        var x = Parse(a);
        var y = Parse(b);
        for (var i = 0; i < 3; i++)
        {
            var c = x[i].CompareTo(y[i]);
            if (c != 0)
            {
                return c;
            }
        }

        return 0;
    }

    private static int[] Parse(string? version)
    {
        var parts = new[] { -1, -1, -1 };
        if (string.IsNullOrWhiteSpace(version))
        {
            return parts;
        }

        var core = version.Split('+', '-')[0].Split('.');
        for (var i = 0; i < Math.Min(3, core.Length); i++)
        {
            parts[i] = int.TryParse(core[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : -1;
        }

        for (var i = core.Length; i < 3; i++)
        {
            parts[i] = 0;
        }

        return parts;
    }

    [GeneratedRegex(@"^version:\s*[""']?(?<v>[0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.-]+)?)[""']?\s*$", RegexOptions.Multiline)]
    private static partial Regex FrontmatterVersion();

    [GeneratedRegex(@"^name:\s*(?<n>[^\n]+)$", RegexOptions.Multiline)]
    private static partial Regex FrontmatterName();

    [GeneratedRegex(@"^database:\s*(?<d>[^\n]+)$", RegexOptions.Multiline)]
    private static partial Regex FrontmatterDatabase();

    [GeneratedRegex(@"\A\s*<!--[^>]*?version:\s*(?<v>[0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.-]+)?)[^>]*-->")]
    private static partial Regex CommentVersion();
}
