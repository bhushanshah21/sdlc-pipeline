using Factory.Orchestrator.Projects;

namespace Factory.Orchestrator.Design;

/// <summary>Where a project's tokens came from, and what parsing them found.</summary>
public sealed record DesignTokenSource(DesignTokenParseResult Result, string Label, string Path, bool IsProjectFile)
{
    public DesignTokenSet? Tokens => Result.Succeeded ? Result.Tokens : null;
}

/// <summary>What the dashboard shows about a project's tokens.</summary>
public sealed record DesignTokenStatus(bool HasProjectFile, DesignTokenSource Source, IReadOnlyList<string> OtherCandidates, bool CssUpToDate);

/// <summary>
/// A project's design tokens live in <c>design/tokens.json</c> (owned by the project, never overwritten by the factory).
/// From it the factory generates <c>design/tokens.css</c> (CSS variables the app and mockups link) and
/// <c>design/styles.html</c> (the color and style sheet). A project without the file gets the factory default,
/// templates/design/tokens.json, at install, and the Design stage uses that default until one exists.
/// </summary>
public static class DesignTokenStore
{
    public const string TokensRelativePath = "design/tokens.json";
    public const string CssRelativePath = "design/tokens.css";
    public const string StyleSheetRelativePath = "design/styles.html";
    public const string DefaultLabel = "factory default (templates/design/tokens.json)";

    private static readonly string[] SkippedFolders = ["node_modules", "bin", "obj", ".git", ".sdlc", ".factory", ".claude", "wwwroot/lib"];

    /// <summary>templates/design/tokens.json in the factory.</summary>
    public static string DefaultTokensPath(string factoryRoot) => System.IO.Path.Combine(factoryRoot, "templates", "design", "tokens.json");

    public static string TokensPath(string projectRoot) => System.IO.Path.Combine(projectRoot, "design", "tokens.json");

    /// <summary>The project's tokens, or the factory default when the project has none.</summary>
    public static async Task<DesignTokenSource> LoadAsync(string projectRoot, string factoryRoot, CancellationToken cancellationToken)
    {
        var project = TokensPath(projectRoot);
        if (File.Exists(project))
        {
            if (new FileInfo(project).LinkTarget is not null)
            {
                return new(new DesignTokenParseResult(null, ["design/tokens.json is a symbolic link; the factory only reads a real file."], []), TokensRelativePath, project, true);
            }

            return new(DesignTokenParser.Parse(await File.ReadAllTextAsync(project, cancellationToken).ConfigureAwait(false)), TokensRelativePath, project, true);
        }

        var fallback = DefaultTokensPath(factoryRoot);
        if (!File.Exists(fallback))
        {
            return new(new DesignTokenParseResult(null, [$"The project has no {TokensRelativePath} and the factory default is missing ({fallback})."], []),
                DefaultLabel, fallback, false);
        }

        return new(DesignTokenParser.Parse(await File.ReadAllTextAsync(fallback, cancellationToken).ConfigureAwait(false)), DefaultLabel, fallback, false);
    }

    /// <summary>Copies the factory default into a project that has no design/tokens.json and generates its CSS and style sheet. Never overwrites.</summary>
    public static async Task<IReadOnlyList<AssetChange>> SeedAsync(string projectRoot, string defaultTokensPath, CancellationToken cancellationToken)
    {
        var target = TokensPath(projectRoot);
        if (File.Exists(target) || !File.Exists(defaultTokensPath))
        {
            return [];
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, await File.ReadAllTextAsync(defaultTokensPath, cancellationToken).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);
        var changes = new List<AssetChange>
        {
            new(TokensRelativePath, AssetAction.Installed, "Default design tokens (owned by the project: edit them to set your colors and styles)."),
        };
        changes.AddRange(await BuildAsync(projectRoot, cancellationToken).ConfigureAwait(false));
        return changes;
    }

    /// <summary>
    /// Regenerates design/tokens.css and design/styles.html from design/tokens.json. Throws <see cref="InvalidDataException"/>
    /// with every problem when the tokens file is invalid, and writes nothing then.
    /// </summary>
    public static async Task<IReadOnlyList<AssetChange>> BuildAsync(string projectRoot, CancellationToken cancellationToken)
    {
        if (!File.Exists(TokensPath(projectRoot)))
        {
            throw new InvalidDataException($"The project has no {TokensRelativePath} yet.");
        }

        var source = await LoadAsync(projectRoot, projectRoot, cancellationToken).ConfigureAwait(false);

        if (source.Tokens is not { } tokens)
        {
            throw new InvalidDataException($"{TokensRelativePath} has problems:{Environment.NewLine}- {string.Join(Environment.NewLine + "- ", source.Result.Errors)}");
        }

        var changes = new List<AssetChange>();
        changes.Add(await WriteIfChangedAsync(projectRoot, CssRelativePath, DesignTokenCss.Build(tokens), cancellationToken).ConfigureAwait(false));
        changes.Add(await WriteIfChangedAsync(projectRoot, StyleSheetRelativePath, DesignStyleSheet.Build(tokens, "Design tokens", "tokens.css"), cancellationToken)
            .ConfigureAwait(false));
        return changes;
    }

    /// <summary>Whether the tokens file exists, what it holds, other token-looking files, and whether tokens.css matches it.</summary>
    public static async Task<DesignTokenStatus> InspectAsync(string projectRoot, string factoryRoot, CancellationToken cancellationToken)
    {
        var source = await LoadAsync(projectRoot, factoryRoot, cancellationToken).ConfigureAwait(false);
        var cssPath = System.IO.Path.Combine(projectRoot, "design", "tokens.css");
        var upToDate = source is { IsProjectFile: true, Tokens: { } tokens } && File.Exists(cssPath)
                       && string.Equals(AssetFile.Hash(await File.ReadAllTextAsync(cssPath, cancellationToken).ConfigureAwait(false)),
                           AssetFile.Hash(DesignTokenCss.Build(tokens)), StringComparison.Ordinal);
        return new DesignTokenStatus(source.IsProjectFile, source, FindCandidates(projectRoot), upToDate);
    }

    /// <summary>Other files that look like design tokens (e.g. exported from a design tool), so a team can see what to move into design/tokens.json.</summary>
    public static IReadOnlyList<string> FindCandidates(string projectRoot)
    {
        if (!Directory.Exists(projectRoot))
        {
            return [];
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        return Directory.EnumerateFiles(projectRoot, "*.json", options)
            .Select(f => System.IO.Path.GetRelativePath(projectRoot, f).Replace('\\', '/'))
            .Where(f => !string.Equals(f, TokensRelativePath, StringComparison.Ordinal)
                        && System.IO.Path.GetFileName(f).Contains("tokens", StringComparison.OrdinalIgnoreCase)
                        && !SkippedFolders.Any(s => f.StartsWith(s + "/", StringComparison.Ordinal) || f.Contains("/" + s + "/", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .Take(10)
            .ToList();
    }

    private static async Task<AssetChange> WriteIfChangedAsync(string root, string relative, string content, CancellationToken ct)
    {
        var path = System.IO.Path.Combine(root, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
        if (File.Exists(path) && AssetFile.Hash(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)) == AssetFile.Hash(content))
        {
            return new AssetChange(relative, AssetAction.Unchanged);
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var existed = File.Exists(path);
        await File.WriteAllTextAsync(path, content, ct).ConfigureAwait(false);
        return new AssetChange(relative, existed ? AssetAction.Updated : AssetAction.Installed, "Generated from design/tokens.json.");
    }
}
