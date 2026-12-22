namespace Factory.Orchestrator.Projects;

/// <summary>How a project's copy of a factory file compares with the manifest and the factory's master copy.</summary>
public enum AssetStatus
{
    /// <summary>The project has the content the manifest recorded, and the factory has nothing newer.</summary>
    UpToDate,

    /// <summary>The factory's master copy changed since it was installed here; the project's copy is untouched.</summary>
    UpdateAvailable,

    /// <summary>Someone edited the project's copy (hash differs from the manifest). Allowed; upgrades skip it unless told to overwrite.</summary>
    ChangedLocally,

    /// <summary>Edited here and changed in the factory too.</summary>
    ChangedLocallyAndUpdateAvailable,

    /// <summary>In the manifest, but the file was deleted from the project.</summary>
    Missing,

    /// <summary>A factory file the project does not have yet (new in this factory version, or never installed).</summary>
    NotInstalled,

    /// <summary>The project has a file at this path that the factory did not install and that differs from the master copy.</summary>
    Conflict,

    /// <summary>In the manifest, but the factory no longer ships it. Upgrading it removes it if unchanged.</summary>
    RemovedFromFactory,

    /// <summary>
    /// In the manifest, but it is for a database the project no longer uses (e.g. the SQL Server rules after the project
    /// switched to PostgreSQL). Upgrading it removes it if unchanged.
    /// </summary>
    NotSelected,
}

public sealed record ProjectAssetState
{
    public required string Path { get; init; }
    public required AssetKind Kind { get; init; }
    public string? Name { get; init; }

    /// <summary>Version recorded in the manifest when it was installed.</summary>
    public string? InstalledVersion { get; init; }

    /// <summary>Version the factory ships now.</summary>
    public string? FactoryVersion { get; init; }

    /// <summary>Version declared by the project's file as it is now (may differ when edited locally).</summary>
    public string? LocalVersion { get; init; }

    public string? ManifestSha256 { get; init; }
    public string? LocalSha256 { get; init; }
    public string? FactorySha256 { get; init; }
    public required AssetStatus Status { get; init; }

    public bool CanUpgrade => Status is AssetStatus.UpdateAvailable or AssetStatus.Missing or AssetStatus.NotInstalled
        or AssetStatus.ChangedLocally or AssetStatus.ChangedLocallyAndUpdateAvailable or AssetStatus.Conflict;

    public bool IsLocalChange => Status is AssetStatus.ChangedLocally or AssetStatus.ChangedLocallyAndUpdateAvailable or AssetStatus.Conflict;

    /// <summary>A file the project should no longer have: upgrading it removes it (or stops tracking it if edited).</summary>
    public bool IsRetired => Status is AssetStatus.RemovedFromFactory or AssetStatus.NotSelected;
}

/// <param name="Databases">The database engines the report was computed for (decides which rules apply).</param>
public sealed record ProjectAssetReport(string ProjectRoot, ProjectManifest? Manifest, IReadOnlyList<ProjectAssetState> Assets,
    ProjectDatabases Databases = ProjectDatabasesText.Default)
{
    public bool IsInstalled => Manifest is not null;

    public int Count(AssetStatus status) => Assets.Count(a => a.Status == status);

    public int UpgradesAvailable => Assets.Count(a => a.Status is AssetStatus.UpdateAvailable or AssetStatus.ChangedLocallyAndUpdateAvailable
        or AssetStatus.NotInstalled or AssetStatus.Missing);

    public int LocalChanges => Assets.Count(a => a.Status is AssetStatus.ChangedLocally or AssetStatus.ChangedLocallyAndUpdateAvailable);

    /// <summary>Installed files the project should no longer have (retired by the factory, or for another database).</summary>
    public int Retired => Assets.Count(a => a.IsRetired);

    /// <summary>True when the manifest was written for other databases than <see cref="Databases"/>.</summary>
    public bool DatabasesChanged => Manifest is not null && (Manifest.Databases ?? ProjectDatabasesText.Default) != Databases;
}

public enum AssetAction
{
    Installed,
    Updated,
    Adopted,
    Skipped,
    Untracked,
    Unchanged,

    /// <summary>Deleted from the project: the factory installed it, nobody changed it, and it no longer applies.</summary>
    Removed,
}

public sealed record AssetChange(string Path, AssetAction Action, string? Reason = null);

public sealed record AssetOperationResult(ProjectManifest Manifest, IReadOnlyList<AssetChange> Changes)
{
    public int Written => Changes.Count(c => c.Action is AssetAction.Installed or AssetAction.Updated);
    public int Removed => Changes.Count(c => c.Action == AssetAction.Removed);
    public IEnumerable<AssetChange> Skipped => Changes.Where(c => c.Action == AssetAction.Skipped);
}

/// <summary>
/// Installs the factory's master copies into a project repository, reports what changed on either side, and
/// upgrades only the files a person picks. Writes files to the working tree only: committing them is the user's call.
/// </summary>
public sealed class ProjectAssetService(FactoryAssetCatalog catalog, TimeProvider? time = null)
{
    /// <summary>Lines that must be in the project's .gitignore so run artifacts never get committed.</summary>
    public static readonly IReadOnlyList<string> GitIgnoreLines = [".sdlc/runs/", ".claude/settings.local.json"];

    private const string ProjectNotesTemplate =
        "# Project notes\n\nOwned by this project, not by the factory: the factory's CLAUDE.md imports this file.\n" +
        "Describe the stack, the solution file and how to build and test, for the factory agents.\n";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public FactoryAssetCatalog Catalog => catalog;

    public Task<ProjectAssetReport> InspectAsync(string projectRoot, CancellationToken cancellationToken) =>
        InspectAsync(projectRoot, null, cancellationToken);

    /// <summary>
    /// Compares the project with the factory. <paramref name="databases"/> is the project's database choice; null uses
    /// the one recorded in the manifest, or the default (SQL Server) for manifests that recorded none.
    /// </summary>
    public async Task<ProjectAssetReport> InspectAsync(string projectRoot, ProjectDatabases? databases, CancellationToken cancellationToken)
    {
        var root = ProjectPaths.Normalize(projectRoot);
        var manifest = await ProjectManifest.ReadAsync(root, cancellationToken).ConfigureAwait(false);
        var selection = databases ?? manifest?.Databases ?? ProjectDatabasesText.Default;
        var masters = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);
        var states = new List<ProjectAssetState>();

        foreach (var master in masters)
        {
            var entry = manifest?.Find(master.RelativePath);
            var applies = master.AppliesTo(selection);
            if (!applies && entry is null)
            {
                continue; // for another database and never installed here: not this project's concern
            }

            var local = await ReadLocalAsync(root, master.RelativePath, cancellationToken).ConfigureAwait(false);
            states.Add(new ProjectAssetState
            {
                Path = master.RelativePath,
                Kind = master.Kind,
                Name = master.Name,
                InstalledVersion = entry?.Version,
                FactoryVersion = master.Version,
                LocalVersion = local?.Version,
                ManifestSha256 = entry?.Sha256,
                LocalSha256 = local?.Sha256,
                FactorySha256 = master.Sha256,
                Status = applies ? StatusOf(entry, local?.Sha256, master.Sha256) : AssetStatus.NotSelected,
            });
        }

        foreach (var entry in manifest?.Files.Where(f => masters.All(m => m.RelativePath != f.Path)) ?? [])
        {
            var local = await ReadLocalAsync(root, entry.Path, cancellationToken).ConfigureAwait(false);
            states.Add(new ProjectAssetState
            {
                Path = entry.Path,
                Kind = entry.Kind,
                Name = entry.Name,
                InstalledVersion = entry.Version,
                LocalVersion = local?.Version,
                ManifestSha256 = entry.Sha256,
                LocalSha256 = local?.Sha256,
                Status = AssetStatus.RemovedFromFactory,
            });
        }

        return new ProjectAssetReport(root, manifest, states.OrderBy(s => s.Kind).ThenBy(s => s.Path, StringComparer.Ordinal).ToList(), selection);
    }

    internal static AssetStatus StatusOf(ManifestEntry? entry, string? localSha, string factorySha)
    {
        if (entry is null)
        {
            return localSha is null ? AssetStatus.NotInstalled
                : localSha == factorySha ? AssetStatus.UpToDate
                : AssetStatus.Conflict;
        }

        if (localSha is null)
        {
            return AssetStatus.Missing;
        }

        var changedLocally = localSha != entry.Sha256;
        var factoryChanged = factorySha != entry.Sha256;
        return (changedLocally, factoryChanged) switch
        {
            (true, true) when localSha == factorySha => AssetStatus.UpToDate, // edited to exactly the new master copy
            (true, true) => AssetStatus.ChangedLocallyAndUpdateAvailable,
            (true, false) => AssetStatus.ChangedLocally,
            (false, true) => AssetStatus.UpdateAvailable,
            _ => AssetStatus.UpToDate,
        };
    }

    /// <summary>
    /// First-time setup (also safe to re-run as a repair): copies every master file the project does not have,
    /// adopts identical files, leaves files that differ alone unless <paramref name="overwriteConflicts"/>, adds the
    /// .gitignore lines, a backlog/ folder and a PROJECT.md stub, and writes .factory/manifest.json.
    /// Files already tracked by the manifest are left for <see cref="UpgradeAsync"/>.
    /// </summary>
    public Task<AssetOperationResult> InstallAsync(string projectRoot, string? projectKey, bool overwriteConflicts, CancellationToken cancellationToken) =>
        InstallAsync(projectRoot, projectKey, null, overwriteConflicts, cancellationToken);

    /// <summary>
    /// As <see cref="InstallAsync(string, string?, bool, CancellationToken)"/>, installing only the rules for
    /// <paramref name="databases"/> (null: the manifest's choice, or the default). Files installed earlier for another
    /// database are reported as <see cref="AssetStatus.NotSelected"/> and left for <see cref="UpgradeAsync(string, IReadOnlyCollection{string}, bool, CancellationToken)"/>.
    /// </summary>
    public async Task<AssetOperationResult> InstallAsync(string projectRoot, string? projectKey, ProjectDatabases? databases, bool overwriteConflicts,
        CancellationToken cancellationToken)
    {
        var root = ProjectPaths.Normalize(projectRoot);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Project folder '{root}' does not exist.");
        }

        var report = await InspectAsync(root, databases, cancellationToken).ConfigureAwait(false);
        var masters = (await catalog.ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.RelativePath, StringComparer.Ordinal);
        var now = _time.GetUtcNow().UtcDateTime;
        var entries = (report.Manifest?.Files ?? []).ToDictionary(f => f.Path, StringComparer.Ordinal);
        var changes = new List<AssetChange>();

        foreach (var state in report.Assets.Where(s => !s.IsRetired))
        {
            var master = masters[state.Path];
            switch (state.Status)
            {
                case AssetStatus.NotInstalled:
                case AssetStatus.Missing:
                    await CopyAsync(master, root, cancellationToken).ConfigureAwait(false);
                    entries[state.Path] = Entry(master, now);
                    changes.Add(new AssetChange(state.Path, AssetAction.Installed));
                    break;
                case AssetStatus.UpToDate when !entries.ContainsKey(state.Path):
                    entries[state.Path] = Entry(master, now);
                    changes.Add(new AssetChange(state.Path, AssetAction.Adopted, "Already identical to the factory's copy."));
                    break;
                case AssetStatus.Conflict when overwriteConflicts:
                    await CopyAsync(master, root, cancellationToken).ConfigureAwait(false);
                    entries[state.Path] = Entry(master, now);
                    changes.Add(new AssetChange(state.Path, AssetAction.Updated, "Replaced the project's own file."));
                    break;
                case AssetStatus.Conflict:
                    changes.Add(new AssetChange(state.Path, AssetAction.Skipped, "The project already has its own file here; it was kept."));
                    break;
                default:
                    changes.Add(new AssetChange(state.Path, AssetAction.Unchanged));
                    break;
            }
        }

        await EnsureProjectScaffoldAsync(root, changes, cancellationToken).ConfigureAwait(false);
        changes.AddRange(await Design.DesignTokenStore.SeedAsync(root, catalog.DesignTokensTemplate, cancellationToken).ConfigureAwait(false));
        var manifest = new ProjectManifest
        {
            FactoryVersion = Projects.FactoryVersion.Current,
            ProjectKey = projectKey ?? report.Manifest?.ProjectKey,
            Databases = report.Databases,
            InstalledUtc = report.Manifest?.InstalledUtc ?? now,
            UpdatedUtc = now,
            Files = entries.Values.ToList(),
        };
        await manifest.WriteAsync(root, cancellationToken).ConfigureAwait(false);
        return new AssetOperationResult(manifest, changes);
    }

    /// <summary>
    /// Updates only <paramref name="paths"/> to the factory's master copies. A file changed locally is skipped unless
    /// <paramref name="overwriteLocalChanges"/>; a file the factory no longer ships is only dropped from the manifest.
    /// </summary>
    public Task<AssetOperationResult> UpgradeAsync(string projectRoot, IReadOnlyCollection<string> paths, bool overwriteLocalChanges,
        CancellationToken cancellationToken) =>
        UpgradeAsync(projectRoot, paths, null, overwriteLocalChanges, cancellationToken);

    /// <summary>
    /// As <see cref="UpgradeAsync(string, IReadOnlyCollection{string}, bool, CancellationToken)"/> for a project using
    /// <paramref name="databases"/> (null: the manifest's choice). A retired file (no longer shipped, or for a database
    /// the project does not use) is deleted when nobody changed it since install; an edited one is kept and untracked.
    /// </summary>
    public async Task<AssetOperationResult> UpgradeAsync(string projectRoot, IReadOnlyCollection<string> paths, ProjectDatabases? databases,
        bool overwriteLocalChanges, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var root = ProjectPaths.Normalize(projectRoot);
        var report = await InspectAsync(root, databases, cancellationToken).ConfigureAwait(false);
        if (report.Manifest is null)
        {
            throw new InvalidOperationException("The factory files are not installed in this project yet. Install them first.");
        }

        var masters = (await catalog.ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.RelativePath, StringComparer.Ordinal);
        var now = _time.GetUtcNow().UtcDateTime;
        var entries = report.Manifest.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var changes = new List<AssetChange>();

        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            var state = report.Assets.FirstOrDefault(a => a.Path == path);
            if (state is null)
            {
                changes.Add(new AssetChange(path, AssetAction.Skipped, "Not a factory file."));
                continue;
            }

            if (state.IsRetired)
            {
                entries.Remove(path);
                changes.Add(Retire(root, state, report.Databases));
                continue;
            }

            if (state.IsLocalChange && !overwriteLocalChanges)
            {
                changes.Add(new AssetChange(path, AssetAction.Skipped, "Changed locally. Choose to overwrite local changes to replace it."));
                continue;
            }

            if (!state.CanUpgrade)
            {
                changes.Add(new AssetChange(path, AssetAction.Unchanged));
                continue;
            }

            var master = masters[path];
            await CopyAsync(master, root, cancellationToken).ConfigureAwait(false);
            entries[path] = Entry(master, now);
            changes.Add(new AssetChange(path, state.Status is AssetStatus.NotInstalled or AssetStatus.Missing ? AssetAction.Installed : AssetAction.Updated,
                state.InstalledVersion is not null && master.Version is not null && state.InstalledVersion != master.Version
                    ? $"{state.InstalledVersion} → {master.Version}"
                    : null));
        }

        var manifest = report.Manifest with
        {
            FactoryVersion = changes.Any(c => c.Action is AssetAction.Installed or AssetAction.Updated or AssetAction.Removed)
                ? Projects.FactoryVersion.Current
                : report.Manifest.FactoryVersion,
            Databases = report.Databases,
            UpdatedUtc = now,
            Files = entries.Values.ToList(),
        };
        await manifest.WriteAsync(root, cancellationToken).ConfigureAwait(false);
        return new AssetOperationResult(manifest, changes);
    }

    /// <summary>The agents a run will use, as they are in the project now, compared with the manifest.</summary>
    public static async Task<IReadOnlyList<AgentVersionRecord>> SnapshotAgentsAsync(string repositoryRoot, string agentsDirectory,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(agentsDirectory))
        {
            return [];
        }

        ProjectManifest? manifest;
        try
        {
            manifest = await ProjectManifest.ReadAsync(repositoryRoot, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            manifest = null;
        }

        var records = new List<AgentVersionRecord>();
        foreach (var file in Directory.EnumerateFiles(agentsDirectory, "*.md").Order(StringComparer.Ordinal))
        {
            var text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
            var relative = Path.GetRelativePath(repositoryRoot, file).Replace('\\', '/');
            var sha = AssetFile.Hash(text);
            var entry = manifest?.Find(relative);
            records.Add(new AgentVersionRecord
            {
                Name = AssetFile.ReadName(text) ?? Path.GetFileNameWithoutExtension(file),
                Version = AssetFile.ReadVersion(text),
                Sha256 = sha,
                InstalledVersion = entry?.Version,
                InstalledFromFactoryVersion = entry?.FactoryVersion,
                ChangedLocally = entry is not null && entry.Sha256 != sha,
                Tracked = entry is not null,
            });
        }

        return records;
    }

    /// <summary>Describes one agent file right now (null when it does not exist).</summary>
    public static async Task<AgentVersionRecord?> DescribeAgentAsync(string agentsDirectory, string agentName, CancellationToken cancellationToken)
    {
        var file = Path.Combine(agentsDirectory, agentName + ".md");
        if (!File.Exists(file))
        {
            return null;
        }

        var text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
        return new AgentVersionRecord { Name = agentName, Version = AssetFile.ReadVersion(text), Sha256 = AssetFile.Hash(text) };
    }

    /// <summary>Takes a retired file out of the project: deleted if it is exactly what the factory installed, else left alone.</summary>
    private static AssetChange Retire(string root, ProjectAssetState state, ProjectDatabases databases)
    {
        var why = state.Status == AssetStatus.NotSelected
            ? $"it is not for this project's database ({ProjectDatabasesText.Describe(databases)})"
            : "the factory no longer ships it";
        if (state.LocalSha256 is null)
        {
            return new AssetChange(state.Path, AssetAction.Untracked, $"Already deleted from the project; no longer tracked because {why}.");
        }

        if (state.LocalSha256 != state.ManifestSha256)
        {
            return new AssetChange(state.Path, AssetAction.Untracked,
                $"Changed locally, so it was left in place and is no longer tracked ({why}). Delete it yourself if it no longer applies.");
        }

        File.Delete(Resolve(root, state.Path));
        return new AssetChange(state.Path, AssetAction.Removed, $"Unchanged since install; removed because {why}.");
    }

    private static ManifestEntry Entry(MasterAsset master, DateTime now) => new()
    {
        Path = master.RelativePath,
        Kind = master.Kind,
        Name = master.Name,
        Version = master.Version,
        Sha256 = master.Sha256,
        FactoryVersion = Projects.FactoryVersion.Current,
        UpdatedUtc = now,
    };

    private static async Task CopyAsync(MasterAsset master, string root, CancellationToken ct)
    {
        var target = Resolve(root, master.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".factory-tmp";
        await using (var source = File.OpenRead(master.SourcePath))
        await using (var destination = File.Create(temp))
        {
            await source.CopyToAsync(destination, ct).ConfigureAwait(false);
        }

        File.Move(temp, target, overwrite: true);
    }

    private static async Task<(string Sha256, string? Version)?> ReadLocalAsync(string root, string relative, CancellationToken ct)
    {
        var path = Resolve(root, relative);
        if (!File.Exists(path))
        {
            return null;
        }

        var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        return (AssetFile.Hash(text), AssetFile.ReadVersion(text));
    }

    /// <summary>Resolves a manifest path inside the project; refuses anything that would escape it.</summary>
    internal static string Resolve(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!ProjectPaths.IsSameOrInside(full, root) || ProjectPaths.SamePath(full, root))
        {
            throw new InvalidDataException($"'{relative}' points outside the project folder.");
        }

        return full;
    }

    private static async Task EnsureProjectScaffoldAsync(string root, List<AssetChange> changes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.Combine(root, "backlog"));

        var notes = Path.Combine(root, "PROJECT.md");
        if (!File.Exists(notes))
        {
            await File.WriteAllTextAsync(notes, ProjectNotesTemplate, ct).ConfigureAwait(false);
            changes.Add(new AssetChange("PROJECT.md", AssetAction.Installed, "Stub for project-owned notes (not tracked by the factory)."));
        }

        var gitignore = Path.Combine(root, ".gitignore");
        var existing = File.Exists(gitignore) ? await File.ReadAllTextAsync(gitignore, ct).ConfigureAwait(false) : "";
        var lines = existing.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.Trim()).ToHashSet(StringComparer.Ordinal);
        var missing = GitIgnoreLines.Where(l => !lines.Contains(l)).ToList();
        if (missing.Count > 0)
        {
            var newline = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var block = (existing.Length > 0 && !existing.EndsWith('\n') ? newline : "") +
                        (existing.Length > 0 ? newline : "") +
                        "# Enterprise Software Factory: run artifacts and local settings" + newline +
                        string.Join(newline, missing) + newline;
            await File.AppendAllTextAsync(gitignore, block, ct).ConfigureAwait(false);
            changes.Add(new AssetChange(".gitignore", AssetAction.Updated, "Added " + string.Join(", ", missing) + "."));
        }
    }
}

/// <summary>One agent as a run used it: recorded on the run, in its step logs, its artifacts and the PR description.</summary>
public sealed record AgentVersionRecord
{
    public required string Name { get; init; }

    /// <summary>Version declared in the agent file when it was used (null when the file declares none).</summary>
    public string? Version { get; init; }

    /// <summary>SHA-256 of the agent file when it was used (LF-normalised).</summary>
    public required string Sha256 { get; init; }

    /// <summary>Version recorded in .factory/manifest.json.</summary>
    public string? InstalledVersion { get; init; }

    public string? InstalledFromFactoryVersion { get; init; }

    /// <summary>True when the file no longer matches the manifest's hash: the project edited its copy.</summary>
    public bool ChangedLocally { get; init; }

    /// <summary>False when the agent is not in the manifest (added by the project itself).</summary>
    public bool Tracked { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string ShortSha => Sha256.Length > 12 ? Sha256[..12] : Sha256;
}

/// <summary>What a run recorded about the factory and the agents that built it (run_versions.json, WorkflowRun.AgentVersionsJson).</summary>
public sealed record RunVersionSnapshot
{
    public required string FactoryVersion { get; init; }

    /// <summary>Factory version of the project's last install or upgrade (manifest), or null outside projects.</summary>
    public string? ManifestFactoryVersion { get; init; }

    public string? ProjectKey { get; init; }

    public required DateTime CapturedUtc { get; init; }

    public IReadOnlyList<AgentVersionRecord> Agents { get; init; } = [];
}
