using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Projects;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Projects;

/// <summary>
/// Per-project database rules: detection from package references, installing only the rules for the project's
/// database (SQL Server, PostgreSQL, both or none), recording the choice in the manifest, and upgrades that follow it.
/// </summary>
public sealed class ProjectDatabaseRulesTests : IDisposable
{
    private const string Shared = ".claude/rules/data-access.md";
    private const string SqlServer = ".claude/rules/sqlserver.md";
    private const string Postgres = ".claude/rules/postgres.md";

    private readonly TempDirectory _factory = TestProjects.CreateFactoryRoot();
    private readonly TempDirectory _project = TestProjects.CreateProjectRepository(withBacklog: false);
    private readonly ProjectAssetService _service;

    public ProjectDatabaseRulesTests() =>
        _service = new ProjectAssetService(new FactoryAssetCatalog(_factory.Combine("templates", "project"), _factory.Combine(".sdlc", "schemas")));

    public void Dispose()
    {
        _factory.Dispose();
        _project.Dispose();
    }

    private bool Exists(string relative) => File.Exists(_project.Combine(relative.Split('/')));

    private static string Csproj(params string[] packages) =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n" +
        string.Concat(packages.Select(p => $"    <PackageReference Include=\"{p}\" Version=\"10.0.0\" />\n")) +
        "  </ItemGroup>\n</Project>\n";

    // ---------------------------------------------------------------- detection

    [Theory]
    [InlineData(new[] { "Microsoft.EntityFrameworkCore.SqlServer" }, ProjectDatabases.SqlServer)]
    [InlineData(new[] { "Microsoft.Data.SqlClient" }, ProjectDatabases.SqlServer)]
    [InlineData(new[] { "Npgsql.EntityFrameworkCore.PostgreSQL" }, ProjectDatabases.Postgres)]
    [InlineData(new[] { "npgsql" }, ProjectDatabases.Postgres)]
    [InlineData(new[] { "Npgsql.EntityFrameworkCore.PostgreSQL", "Microsoft.EntityFrameworkCore.SqlServer" }, ProjectDatabases.SqlServer | ProjectDatabases.Postgres)]
    [InlineData(new[] { "MudBlazor", "Microsoft.EntityFrameworkCore.Sqlite" }, ProjectDatabases.None)]
    public async Task Detect_ReadsTheProviderPackages(string[] packages, ProjectDatabases expected)
    {
        _project.Write("src/App/App.csproj", Csproj(packages));

        var detection = await DatabaseDetector.DetectAsync(_project.Path, default);

        Assert.Equal(expected, detection.Databases);
        Assert.Equal(expected != ProjectDatabases.None, detection.Found);
        Assert.All(detection.Evidence, e => Assert.StartsWith("src/App/App.csproj: ", e, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Detect_ReadsCentralPackageVersions_AndSkipsBuildOutputAndBrokenFiles()
    {
        _project.Write("Directory.Packages.props",
            "<Project><ItemGroup><PackageVersion Include=\"Npgsql.EntityFrameworkCore.PostgreSQL\" Version=\"10.0.3\" /></ItemGroup></Project>");
        _project.Write("src/App/bin/Debug/Copied.csproj", Csproj("Microsoft.EntityFrameworkCore.SqlServer"));
        _project.Write("node_modules/x/x.csproj", Csproj("Microsoft.Data.SqlClient"));
        _project.Write("src/Broken/Broken.csproj", "<Project><ItemGroup><PackageReference Include=");

        var detection = await DatabaseDetector.DetectAsync(_project.Path, default);

        Assert.Equal(ProjectDatabases.Postgres, detection.Databases);
        Assert.Equal(["Directory.Packages.props: Npgsql.EntityFrameworkCore.PostgreSQL"], detection.Evidence);
    }

    [Fact]
    public async Task Detect_TheExampleProject_IsSqlServer()
    {
        var detection = await DatabaseDetector.DetectAsync(Path.Combine(RepoPaths.Root, "examples", "SampleSales"), default);

        Assert.Equal(ProjectDatabases.SqlServer, detection.Databases);
        Assert.Equal(["SampleApp/SampleApp.csproj: Microsoft.EntityFrameworkCore.SqlServer"], detection.Evidence);
    }

    [Fact]
    public async Task Detect_OnAMissingFolder_FindsNothing() =>
        Assert.False((await DatabaseDetector.DetectAsync(_project.Combine("nope"), default)).Found);

    // ---------------------------------------------------------------- the master copies

    [Theory]
    [InlineData("---\nversion: 1.0.0\ndatabase: postgres\n---\n", ProjectDatabases.Postgres)]
    [InlineData("---\ndatabase: PostgreSQL\n---\n", ProjectDatabases.Postgres)]
    [InlineData("---\ndatabase: \"sqlserver\"\n---\n", ProjectDatabases.SqlServer)]
    [InlineData("---\ndatabase: any\n---\n", ProjectDatabases.SqlServer | ProjectDatabases.Postgres)]
    [InlineData("---\ndatabase: sqlserver, postgres\n---\n", ProjectDatabases.SqlServer | ProjectDatabases.Postgres)]
    public void ReadDatabases_ParsesTheFrontmatter(string text, ProjectDatabases expected) =>
        Assert.Equal(expected, AssetFile.ReadDatabases(text));

    [Fact]
    public void ReadDatabases_IsNullWithoutTheLine_AndRefusesUnknownEngines()
    {
        Assert.Null(AssetFile.ReadDatabases("---\nversion: 1.0.0\n---\n# Blazor\n"));
        Assert.Null(AssetFile.ReadDatabases("database: postgres\n")); // not frontmatter
        Assert.Throws<InvalidDataException>(() => AssetFile.ReadDatabases("---\ndatabase: oracle\n---\n"));
    }

    [Fact]
    public async Task TheRealTemplates_SplitTheDatabaseRulesIntoSharedSqlServerAndPostgres()
    {
        var masters = (await new FactoryAssetCatalog(_factory.Combine("templates", "project"), _factory.Combine(".sdlc", "schemas"))
            .ListAsync(default)).ToDictionary(m => m.RelativePath);

        Assert.Equal(ProjectDatabases.SqlServer | ProjectDatabases.Postgres, masters[Shared].Databases);
        Assert.Equal(ProjectDatabases.SqlServer, masters[SqlServer].Databases);
        Assert.Equal(ProjectDatabases.Postgres, masters[Postgres].Databases);
        Assert.False(masters.ContainsKey(".claude/rules/sql-efcore.md"));
        Assert.All(masters.Values.Where(m => m.Kind == AssetKind.Agent || m.RelativePath == ".claude/rules/blazor.md"), m => Assert.Null(m.Databases));
        Assert.All(masters.Values.Where(m => m.Kind is AssetKind.Rule or AssetKind.Agent), m => Assert.NotNull(m.Version));

        // The agents and the CLAUDE.md template no longer assume one engine.
        var postgres = await File.ReadAllTextAsync(masters[Postgres].SourcePath);
        Assert.Contains("timestamptz", postgres, StringComparison.Ordinal);
        Assert.Contains("CONCURRENTLY", postgres, StringComparison.Ordinal);
        Assert.DoesNotContain("sp_executesql", await File.ReadAllTextAsync(masters[Shared].SourcePath), StringComparison.Ordinal);
        var developer = await File.ReadAllTextAsync(masters[".claude/agents/developer.md"].SourcePath);
        Assert.DoesNotContain("sql-efcore", developer, StringComparison.Ordinal);
        Assert.Contains("postgres.md", developer, StringComparison.Ordinal);
        Assert.Contains("SQL Server or PostgreSQL", await File.ReadAllTextAsync(masters["CLAUDE.md"].SourcePath), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- install

    [Theory]
    [InlineData(ProjectDatabases.SqlServer, true, true, false)]
    [InlineData(ProjectDatabases.Postgres, true, false, true)]
    [InlineData(ProjectDatabases.SqlServer | ProjectDatabases.Postgres, true, true, true)]
    [InlineData(ProjectDatabases.None, false, false, false)]
    public async Task Install_CopiesOnlyTheRulesForTheProjectsDatabases(ProjectDatabases databases, bool shared, bool sqlServer, bool postgres)
    {
        await _service.InstallAsync(_project.Path, "p", databases, overwriteConflicts: false, default);

        Assert.Equal(shared, Exists(Shared));
        Assert.Equal(sqlServer, Exists(SqlServer));
        Assert.Equal(postgres, Exists(Postgres));
        Assert.True(Exists(".claude/rules/blazor.md")); // not database rules: always installed
        Assert.True(Exists(".claude/rules/bi-reporting.md"));

        var manifest = (await ProjectManifest.ReadAsync(_project.Path, default))!;
        Assert.Equal(databases, manifest.Databases);
        Assert.Equal(ProjectManifest.CurrentManifestVersion, manifest.ManifestVersion);
        Assert.Equal(sqlServer, manifest.Find(SqlServer) is not null);
        Assert.Equal(postgres, manifest.Find(Postgres) is not null);

        var report = await _service.InspectAsync(_project.Path, default); // uses the manifest's choice
        Assert.Equal(databases, report.Databases);
        Assert.All(report.Assets, a => Assert.Equal(AssetStatus.UpToDate, a.Status));
        Assert.False(report.DatabasesChanged);
    }

    [Fact]
    public async Task TheManifest_RecordsTheDatabasesAsText()
    {
        await _service.InstallAsync(_project.Path, "p", ProjectDatabases.SqlServer | ProjectDatabases.Postgres, false, default);

        var json = await File.ReadAllTextAsync(_project.Combine(".factory", "manifest.json"));

        Assert.Contains("\"databases\": \"SqlServer, Postgres\"", json, StringComparison.Ordinal);
        Assert.Contains("\"manifestVersion\": 2", json, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- changing the database and upgrading

    [Fact]
    public async Task SwitchingToPostgres_ReportsTheSqlServerRulesForRemoval_AndUpgradeSwapsThem()
    {
        await _service.InstallAsync(_project.Path, "p", ProjectDatabases.SqlServer, false, default);

        var report = await _service.InspectAsync(_project.Path, ProjectDatabases.Postgres, default);

        Assert.True(report.DatabasesChanged);
        Assert.Equal(AssetStatus.NotSelected, report.Assets.Single(a => a.Path == SqlServer).Status);
        Assert.Equal(AssetStatus.NotInstalled, report.Assets.Single(a => a.Path == Postgres).Status);
        Assert.Equal(AssetStatus.UpToDate, report.Assets.Single(a => a.Path == Shared).Status);
        Assert.Equal(1, report.Retired);
        Assert.Equal(1, report.UpgradesAvailable);

        // Install (a repair) adds the new rules but leaves the old ones for the upgrade.
        var install = await _service.InstallAsync(_project.Path, "p", ProjectDatabases.Postgres, false, default);
        Assert.Contains(install.Changes, c => c.Path == Postgres && c.Action == AssetAction.Installed);
        Assert.True(Exists(SqlServer));

        var upgrade = await _service.UpgradeAsync(_project.Path, [SqlServer], ProjectDatabases.Postgres, false, default);

        var removed = Assert.Single(upgrade.Changes);
        Assert.Equal(AssetAction.Removed, removed.Action);
        Assert.Contains("PostgreSQL", removed.Reason, StringComparison.Ordinal);
        Assert.False(Exists(SqlServer));
        Assert.True(Exists(Postgres));
        var manifest = (await ProjectManifest.ReadAsync(_project.Path, default))!;
        Assert.Equal(ProjectDatabases.Postgres, manifest.Databases);
        Assert.Null(manifest.Find(SqlServer));
        Assert.All((await _service.InspectAsync(_project.Path, default)).Assets, a => Assert.Equal(AssetStatus.UpToDate, a.Status));
    }

    [Fact]
    public async Task SwitchingDatabases_KeepsAnEditedRuleFile_AndOnlyStopsTrackingIt()
    {
        await _service.InstallAsync(_project.Path, "p", ProjectDatabases.SqlServer, false, default);
        await File.AppendAllTextAsync(_project.Combine(".claude", "rules", "sqlserver.md"), "\n- Our own T-SQL rule.\n");

        var upgrade = await _service.UpgradeAsync(_project.Path, [SqlServer, Postgres], ProjectDatabases.Postgres, overwriteLocalChanges: true, default);

        Assert.Contains(upgrade.Changes, c => c.Path == SqlServer && c.Action == AssetAction.Untracked);
        Assert.Contains(upgrade.Changes, c => c.Path == Postgres && c.Action == AssetAction.Installed);
        Assert.Contains("Our own T-SQL rule", await File.ReadAllTextAsync(_project.Combine(".claude", "rules", "sqlserver.md")), StringComparison.Ordinal);
        Assert.Null((await ProjectManifest.ReadAsync(_project.Path, default))!.Find(SqlServer));
    }

    [Fact]
    public async Task UpgradeWithoutAChoice_FollowsTheManifest_AndNeverAddsTheOtherEnginesRules()
    {
        await _service.InstallAsync(_project.Path, "p", ProjectDatabases.Postgres, false, default);
        Bump(_factory.Combine("templates", "project", ".claude", "rules", "postgres.md"));
        Bump(_factory.Combine("templates", "project", ".claude", "rules", "sqlserver.md"));

        var report = await _service.InspectAsync(_project.Path, default);
        Assert.DoesNotContain(report.Assets, a => a.Path == SqlServer);
        Assert.Equal(AssetStatus.UpdateAvailable, report.Assets.Single(a => a.Path == Postgres).Status);

        var upgrade = await _service.UpgradeAsync(_project.Path, [Postgres, SqlServer], false, default);

        Assert.Contains(upgrade.Changes, c => c.Path == Postgres && c.Action == AssetAction.Updated && c.Reason == "1.0.0 → 9.0.0");
        Assert.Contains(upgrade.Changes, c => c.Path == SqlServer && c.Action == AssetAction.Skipped);
        Assert.False(Exists(SqlServer));
        Assert.Equal(ProjectDatabases.Postgres, (await ProjectManifest.ReadAsync(_project.Path, default))!.Databases);
    }

    [Fact]
    public async Task AProjectInstalledBeforeTheSplit_GetsTheSqlServerRules_AndCanRetireSqlEfCore()
    {
        // A manifest written by the previous factory: version 1, no databases, and the old combined sql-efcore.md.
        await _service.InstallAsync(_project.Path, "p", ProjectDatabases.SqlServer, false, default);
        const string oldRules = "---\nversion: 1.0.0\npaths:\n  - \"**/*.sql\"\n---\n\n# SQL Server, T-SQL and EF Core rules\n";
        _project.Write(".claude/rules/sql-efcore.md", oldRules);
        File.Delete(_project.Combine(".claude", "rules", "data-access.md"));
        File.Delete(_project.Combine(".claude", "rules", "sqlserver.md"));
        var current = (await ProjectManifest.ReadAsync(_project.Path, default))!;
        var legacy = current with
        {
            ManifestVersion = 1,
            Databases = null,
            Files = current.Files.Where(f => f.Path is not Shared and not SqlServer)
                .Append(new ManifestEntry
                {
                    Path = ".claude/rules/sql-efcore.md", Kind = AssetKind.Rule, Version = "1.0.0", Sha256 = AssetFile.Hash(oldRules),
                    FactoryVersion = "0.4.0", UpdatedUtc = DateTime.UtcNow,
                })
                .ToList(),
        };
        await legacy.WriteAsync(_project.Path, default);
        var json = await File.ReadAllTextAsync(_project.Combine(".factory", "manifest.json"));
        Assert.DoesNotContain("databases", json, StringComparison.Ordinal);

        var report = await _service.InspectAsync(_project.Path, default);

        Assert.Equal(ProjectDatabases.SqlServer, report.Databases); // the old default stack
        Assert.False(report.DatabasesChanged);
        Assert.Equal(AssetStatus.RemovedFromFactory, report.Assets.Single(a => a.Path == ".claude/rules/sql-efcore.md").Status);
        Assert.Equal(AssetStatus.NotInstalled, report.Assets.Single(a => a.Path == Shared).Status);
        Assert.Equal(AssetStatus.NotInstalled, report.Assets.Single(a => a.Path == SqlServer).Status);
        Assert.DoesNotContain(report.Assets, a => a.Path == Postgres);

        await _service.UpgradeAsync(_project.Path, [".claude/rules/sql-efcore.md", Shared, SqlServer], false, default);

        Assert.False(Exists(".claude/rules/sql-efcore.md"));
        Assert.True(Exists(Shared));
        Assert.True(Exists(SqlServer));
        var manifest = (await ProjectManifest.ReadAsync(_project.Path, default))!;
        Assert.Equal(ProjectDatabases.SqlServer, manifest.Databases);
        Assert.Null(manifest.Find(".claude/rules/sql-efcore.md"));
    }

    [Fact]
    public void AVersion1Manifest_ReadsWithNoDatabases()
    {
        var manifest = FactoryJson.Deserialize<ProjectManifest>(
            """{ "manifestVersion": 1, "factoryVersion": "0.4.0", "installedUtc": "2026-12-21T00:00:00Z", "updatedUtc": "2026-12-21T00:00:00Z", "files": [] }""");

        Assert.Null(manifest.Databases);
    }

    // ---------------------------------------------------------------- the registry

    [Fact]
    public async Task Register_DetectsTheDatabase_AndInstallAndUpgradeFollowTheProjectsChoice()
    {
        using var h = new ProjectHarness();
        File.WriteAllText(Path.Combine(h.ProjectRoot, "App.csproj"), Csproj("Npgsql.EntityFrameworkCore.PostgreSQL"));

        var project = await h.RegisterAndInstallAsync();

        Assert.Equal(ProjectDatabases.Postgres, project.Databases);
        Assert.True(File.Exists(Path.Combine(h.ProjectRoot, ".claude", "rules", "postgres.md")));
        Assert.False(File.Exists(Path.Combine(h.ProjectRoot, ".claude", "rules", "sqlserver.md")));

        // The person changes the choice to both: the report shows the SQL Server rules as not installed yet.
        await h.Registry.UpdateAsync(project.Id, Registration(h, ProjectDatabases.SqlServer | ProjectDatabases.Postgres));
        var report = await h.Registry.InspectAsync(project.Id);
        Assert.True(report.DatabasesChanged);
        Assert.Equal(AssetStatus.NotInstalled, report.Assets.Single(a => a.Path == SqlServer).Status);

        await h.Registry.UpgradeAsync(project.Id, [SqlServer], overwriteLocalChanges: false);

        Assert.True(File.Exists(Path.Combine(h.ProjectRoot, ".claude", "rules", "sqlserver.md")));
        Assert.Equal(ProjectDatabases.SqlServer | ProjectDatabases.Postgres, (await ProjectManifest.ReadAsync(h.ProjectRoot, default))!.Databases);
    }

    [Fact]
    public async Task Register_WithNothingDetected_UsesSqlServer_AndAnExplicitChoiceWins()
    {
        using var h = new ProjectHarness();
        File.WriteAllText(Path.Combine(h.ProjectRoot, "App.csproj"), Csproj("Microsoft.EntityFrameworkCore.SqlServer"));

        var chosen = await h.Registry.RegisterAsync(Registration(h, ProjectDatabases.None), "tester");
        Assert.Equal(ProjectDatabases.None, chosen.Databases);
        Assert.Equal(ProjectDatabases.None, (await h.Registry.GetAsync(chosen.Id))!.Databases); // None is stored, not replaced by a default

        using var empty = TestProjects.CreateProjectRepository(withBacklog: false);
        var detected = await h.Registry.RegisterAsync(new ProjectRegistration { Name = "Empty", LocalPath = empty.Path }, "tester");
        Assert.Equal(ProjectDatabases.SqlServer, detected.Databases);

        var suggestion = await h.Registry.DetectDatabasesAsync(h.ProjectRoot);
        Assert.Equal(ProjectDatabases.SqlServer, suggestion.Databases);
        Assert.False((await h.Registry.DetectDatabasesAsync("relative/path")).Found);
    }

    [Fact]
    public async Task Register_RefusesAnUnknownDatabaseValue()
    {
        using var h = new ProjectHarness();

        var ex = await Assert.ThrowsAsync<ProjectValidationException>(() => h.Registry.RegisterAsync(Registration(h, (ProjectDatabases)8), "tester"));

        Assert.Contains("PostgreSQL", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpdateWithoutAChoice_KeepsTheStoredDatabases()
    {
        using var h = new ProjectHarness();
        var project = await h.Registry.RegisterAsync(Registration(h, ProjectDatabases.Postgres), "tester");

        var updated = await h.Registry.UpdateAsync(project.Id, Registration(h, null) with { Name = "Renamed" });

        Assert.Equal(ProjectDatabases.Postgres, updated.Databases);
    }

    private static ProjectRegistration Registration(ProjectHarness h, ProjectDatabases? databases) =>
        new() { Name = "Sample Sales", LocalPath = h.ProjectRoot, Databases = databases };

    private static void Bump(string file)
    {
        var text = File.ReadAllText(file);
        File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(text, @"(?m)^version: .*$", "version: 9.0.0") + "\nChanged in the factory.\n");
    }
}
