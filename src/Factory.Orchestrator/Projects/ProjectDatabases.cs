using System.Xml;
using System.Xml.Linq;

namespace Factory.Orchestrator.Projects;

/// <summary>
/// The database engines a project uses. Decides which engine-specific rules the factory installs
/// (<c>.claude/rules/sqlserver.md</c>, <c>.claude/rules/postgres.md</c>); the shared data-access rules are installed
/// whenever at least one engine is chosen. Not related to the factory's own run store, which is always SQL Server.
/// </summary>
[Flags]
public enum ProjectDatabases
{
    None = 0,
    SqlServer = 1,
    Postgres = 2,
}

/// <summary>What <see cref="DatabaseDetector"/> found, and the package references that show it.</summary>
public sealed record DatabaseDetection(ProjectDatabases Databases, IReadOnlyList<string> Evidence)
{
    public bool Found => Databases != ProjectDatabases.None;
}

/// <summary>Display text and parsing for <see cref="ProjectDatabases"/>.</summary>
public static class ProjectDatabasesText
{
    /// <summary>The engines installed when nothing is chosen and nothing is detected: the factory's default stack.</summary>
    public const ProjectDatabases Default = ProjectDatabases.SqlServer;

    public static string Describe(ProjectDatabases databases) => databases switch
    {
        ProjectDatabases.None => "No database",
        ProjectDatabases.SqlServer => "SQL Server",
        ProjectDatabases.Postgres => "PostgreSQL",
        ProjectDatabases.SqlServer | ProjectDatabases.Postgres => "SQL Server and PostgreSQL",
        _ => databases.ToString(),
    };

    /// <summary>
    /// Reads the <c>database:</c> value of a rule's frontmatter: <c>sqlserver</c>, <c>postgres</c> (or
    /// <c>postgresql</c>), <c>any</c> (every engine), or a comma-separated list. Null for an unknown value.
    /// </summary>
    public static ProjectDatabases? ParseRequirement(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var result = ProjectDatabases.None;
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "any":
                    result |= ProjectDatabases.SqlServer | ProjectDatabases.Postgres;
                    break;
                case "sqlserver" or "mssql":
                    result |= ProjectDatabases.SqlServer;
                    break;
                case "postgres" or "postgresql":
                    result |= ProjectDatabases.Postgres;
                    break;
                default:
                    return null;
            }
        }

        return result == ProjectDatabases.None ? null : result;
    }
}

/// <summary>
/// Suggests a project's databases from its .NET package references (<c>*.csproj</c>, <c>*.fsproj</c>,
/// <c>Directory.Packages.props</c>, <c>Directory.Build.props</c>). Reads files only; never restores or builds.
/// </summary>
public static class DatabaseDetector
{
    private static readonly (string Package, ProjectDatabases Database)[] Packages =
    [
        ("Microsoft.EntityFrameworkCore.SqlServer", ProjectDatabases.SqlServer),
        ("Microsoft.Data.SqlClient", ProjectDatabases.SqlServer),
        ("System.Data.SqlClient", ProjectDatabases.SqlServer),
        ("Npgsql.EntityFrameworkCore.PostgreSQL", ProjectDatabases.Postgres),
        ("Npgsql", ProjectDatabases.Postgres),
    ];

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".vs", ".idea", ".sdlc", ".factory", ".claude", "packages",
    };

    private const int MaxFiles = 2_000;

    public static async Task<DatabaseDetection> DetectAsync(string projectRoot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projectRoot);
        if (!Directory.Exists(projectRoot))
        {
            return new DatabaseDetection(ProjectDatabases.None, []);
        }

        var root = Path.GetFullPath(projectRoot);
        var found = ProjectDatabases.None;
        var evidence = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in EnumerateProjectFiles(root).Take(MaxFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var package in await ReadPackageNamesAsync(file, cancellationToken).ConfigureAwait(false))
            {
                var match = Packages.FirstOrDefault(p => string.Equals(p.Package, package, StringComparison.OrdinalIgnoreCase));
                if (match.Package is null)
                {
                    continue;
                }

                found |= match.Database;
                evidence.Add($"{Path.GetRelativePath(root, file).Replace('\\', '/')}: {match.Package}");
            }
        }

        return new DatabaseDetection(found, evidence.ToList());
    }

    private static IEnumerable<string> EnumerateProjectFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            IEnumerable<string> files;
            IEnumerable<string> children;
            try
            {
                files = Directory.EnumerateFiles(directory).ToList();
                children = Directory.EnumerateDirectories(directory).ToList();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                continue;
            }

            foreach (var file in files.Where(IsProjectFile).Order(StringComparer.Ordinal))
            {
                yield return file;
            }

            foreach (var child in children.OrderDescending(StringComparer.Ordinal))
            {
                var info = new DirectoryInfo(child);
                if (!SkippedDirectories.Contains(info.Name) && !info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static bool IsProjectFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
               || name.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
               || name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Include (or Update) values of PackageReference and PackageVersion items. Unreadable files yield nothing.</summary>
    internal static async Task<IReadOnlyList<string>> ReadPackageNamesAsync(string file, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(file);
            var settings = new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(stream, settings);
            var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken).ConfigureAwait(false);
            return document.Descendants()
                .Where(e => e.Name.LocalName is "PackageReference" or "PackageVersion")
                .Select(e => (string?)e.Attribute("Include") ?? (string?)e.Attribute("Update"))
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!.Trim())
                .ToList();
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
