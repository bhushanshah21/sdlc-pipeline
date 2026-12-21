using System.Globalization;
using System.Text;
using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Workflow;

namespace Factory.Orchestrator.Projects;

/// <summary>The pull request title and description: what was built, how it was checked, and which factory and agent versions built it.</summary>
public static class PullRequestBodyBuilder
{
    public static string Title(WorkflowRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var title = $"{run.ItemId}: {run.ItemTitle}";
        return title.Length <= 240 ? title : title[..240];
    }

    public static string Build(WorkflowRun run, RunVersionSnapshot? versions)
    {
        ArgumentNullException.ThrowIfNull(run);
        var intake = TryRead<IntakeArtifact>(run.IntakeJson);
        var plan = TryRead<PlanArtifact>(run.PlanJson);
        var dev = TryRead<DevResultArtifact>(run.DevResultJson);
        var qa = TryRead<QaReportArtifact>(run.QaReportJson);
        var review = TryRead<ReviewReportArtifact>(run.ReviewJson);

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"## {run.ItemId}: {Inline(run.ItemTitle)}");
        sb.AppendLine();
        if (intake is not null)
        {
            sb.AppendLine(Inline(intake.Summary));
            sb.AppendLine();
        }

        if (plan is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"**Plan (approved by a person):** {Inline(plan.Summary)}");
            sb.AppendLine();
        }

        if (dev is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"**Change:** {Inline(dev.Summary)}");
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"Commit `{Short(dev.CommitSha)}` on `{dev.Branch}`, {dev.ChangedFiles.Count} file(s) changed, {dev.TestsAdded} test(s) added.");
            sb.AppendLine();
        }

        sb.AppendLine("### Checks");
        if (qa is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- QA: **{qa.Verdict}**, {qa.TestsPassed} of {qa.TestsRun} tests passed, {qa.Screenshots.Count} device screenshot(s), {qa.Accessibility.Count} accessibility finding(s).");
        }

        if (review is not null)
        {
            var tally = ReviewAggregator.Tally(review);
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Parallel review (codebase, security, UI/UX): {tally.Critical} Critical, {tally.Warning} Warning, {tally.Suggestion} Suggestion.");
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"- Rework: {run.ReviewCycles} review cycle(s), {run.PlanRevisions} plan revision(s).");
        sb.AppendLine();

        sb.AppendLine("### Built with");
        if (versions is null)
        {
            sb.AppendLine("Agent versions were not recorded for this run.");
        }
        else
        {
            var installed = versions.ManifestFactoryVersion is null
                ? ""
                : $"; this repository's agents were installed by factory {versions.ManifestFactoryVersion} (`.factory/manifest.json`)";
            sb.AppendLine(CultureInfo.InvariantCulture, $"Enterprise Software Factory **{versions.FactoryVersion}**{installed}.");
            sb.AppendLine();
            sb.AppendLine("| Agent | Version | SHA-256 | Note |");
            sb.AppendLine("| --- | --- | --- | --- |");
            foreach (var agent in versions.Agents)
            {
                var note = !agent.Tracked ? "not from the factory" : agent.ChangedLocally ? $"changed locally (installed {agent.InstalledVersion ?? "?"})" : "";
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {agent.Name} | {agent.Version ?? "none"} | `{agent.ShortSha}` | {note} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Run `{run.Id:D}`. Opened by the Enterprise Software Factory after review; a person approves it at the PR gate, and the factory never merges.");
        return sb.ToString();
    }

    private static T? TryRead<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return FactoryJson.Deserialize<T>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;

    /// <summary>Agent text goes into Markdown: keep it on one line and stop it from opening HTML or mentions.</summary>
    private static string Inline(string? text) =>
        (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace("<", "&lt;", StringComparison.Ordinal).Replace("@", "@\u200b", StringComparison.Ordinal).Trim();
}
