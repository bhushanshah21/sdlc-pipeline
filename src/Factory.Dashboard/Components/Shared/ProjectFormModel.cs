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
    };
}
