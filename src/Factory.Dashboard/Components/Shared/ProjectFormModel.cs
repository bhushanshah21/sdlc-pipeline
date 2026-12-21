using Factory.Orchestrator.Projects;

namespace Factory.Dashboard.Components.Shared;

/// <summary>Editable fields of a project (register and settings forms).</summary>
public sealed class ProjectFormModel
{
    public string? Name { get; set; }
    public string? Key { get; set; }
    public string? LocalPath { get; set; }
    public string? GitHubRepository { get; set; }
    public string GitRemoteName { get; set; } = "origin";
    public string DefaultBranch { get; set; } = "main";
    public bool OpenPullRequests { get; set; } = true;
    public bool DraftPullRequests { get; set; } = true;
    public bool IncludeSharedLessons { get; set; } = true;
    public string? BuildCommands { get; set; }
    public string? QaAppProject { get; set; }

    /// <summary>One of the <see cref="DatabaseChoices"/> keys. <see cref="Detect"/> asks the registry to read the package references.</summary>
    public string DatabaseChoice { get; set; } = Detect;

    public const string Detect = "detect";

    /// <summary>The options of the database select, in display order.</summary>
    public static IReadOnlyList<(string Key, string Label)> DatabaseChoices { get; } =
    [
        (Detect, "Detect from package references"),
        (ChoiceKey(ProjectDatabases.SqlServer), ProjectDatabasesText.Describe(ProjectDatabases.SqlServer)),
        (ChoiceKey(ProjectDatabases.Postgres), ProjectDatabasesText.Describe(ProjectDatabases.Postgres)),
        (ChoiceKey(ProjectDatabases.SqlServer | ProjectDatabases.Postgres), ProjectDatabasesText.Describe(ProjectDatabases.SqlServer | ProjectDatabases.Postgres)),
        (ChoiceKey(ProjectDatabases.None), ProjectDatabasesText.Describe(ProjectDatabases.None)),
    ];

    public static string ChoiceKey(ProjectDatabases databases) => ((int)databases).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The chosen databases, or null for <see cref="Detect"/>.</summary>
    public ProjectDatabases? Databases =>
        int.TryParse(DatabaseChoice, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? (ProjectDatabases)value
            : null;

    public static ProjectFormModel From(FactoryProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return new ProjectFormModel
        {
            Name = project.Name,
            Key = project.Key,
            LocalPath = project.LocalPath,
            GitHubRepository = project.GitHubRepository,
            GitRemoteName = project.GitRemoteName,
            DefaultBranch = project.DefaultBranch,
            OpenPullRequests = project.OpenPullRequests,
            DraftPullRequests = project.DraftPullRequests,
            IncludeSharedLessons = project.IncludeSharedLessons,
            BuildCommands = project.BuildCommands,
            QaAppProject = project.QaAppProject,
            DatabaseChoice = ChoiceKey(project.Databases),
        };
    }

    public ProjectRegistration ToRegistration() => new()
    {
        Name = Name ?? "",
        Key = Key,
        LocalPath = LocalPath ?? "",
        GitHubRepository = GitHubRepository,
        GitRemoteName = GitRemoteName,
        DefaultBranch = DefaultBranch,
        OpenPullRequests = OpenPullRequests,
        DraftPullRequests = DraftPullRequests,
        IncludeSharedLessons = IncludeSharedLessons,
        BuildCommands = BuildCommands,
        QaAppProject = QaAppProject,
        Databases = Databases,
    };
}
