using System.Text;
using Factory.Contracts.Artifacts;

namespace Factory.Orchestrator.Workflow;

/// <summary>
/// Builds rework_instructions.json. Every time work goes back to the developer a new entry becomes
/// <see cref="ReworkInstructionsArtifact.Current"/> and the previous one moves into the cumulative history.
/// </summary>
public static class ReworkInstructionsBuilder
{
    public const int MaxTraceChars = 8_000;

    /// <summary>Appends <paramref name="entry"/> to the history of <paramref name="previous"/>.</summary>
    public static ReworkInstructionsArtifact Append(
        ReworkInstructionsArtifact? previous, Guid runId, string itemId, string branch, int reviewCycle, int nextDevAttempt, ReworkEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        IReadOnlyList<ReworkEntry> history = previous is null ? [] : [.. previous.History, previous.Current];
        return new ReworkInstructionsArtifact
        {
            RunId = runId.ToString("D"),
            ItemId = itemId,
            Branch = branch,
            ReviewCycle = Math.Clamp(reviewCycle, 0, 2),
            NextDevAttempt = Math.Clamp(nextDevAttempt, 1, 3),
            Current = entry with { Sequence = history.Count + 1 },
            History = history,
        };
    }

    public static ReworkEntry ForDevFailure(DevResultArtifact? dev, string reason, string trace, int reviewCycle, int devAttempt, DateTime nowUtc, bool fromVerification)
    {
        var items = new List<ReworkItem>
        {
            new()
            {
                Source = fromVerification ? ReworkSource.Build : ReworkSource.Developer,
                Required = true,
                Title = fromVerification ? "Build or tests failed when the orchestrator re-ran them" : "Previous attempt did not build or pass its tests",
                Detail = reason,
                Fix = "Read the error trace, fix the root cause (not the test), then run dotnet build and dotnet test before answering.",
            },
        };
        return new ReworkEntry
        {
            Sequence = 1,
            Trigger = fromVerification ? ReworkTrigger.BuildVerification : ReworkTrigger.DevFailure,
            ReviewCycle = reviewCycle,
            DevAttempt = devAttempt,
            CreatedUtc = nowUtc,
            Summary = dev is null ? reason : $"{reason} Developer summary: {dev.Summary}",
            Items = items,
            ErrorTrace = Clip(trace),
        };
    }

    public static ReworkEntry ForQaFailure(QaReportArtifact qa, int reviewCycle, int devAttempt, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(qa);
        var items = new List<ReworkItem>();
        items.AddRange(qa.Failures.Select(f => new ReworkItem
        {
            Source = ReworkSource.Qa,
            Required = true,
            Title = f.Test,
            Detail = f.Message,
            Fix = qa.ReworkInstructions.Length > 0 ? qa.ReworkInstructions : "Make this test pass without weakening it.",
        }));
        items.AddRange(qa.MigrationChecks.Where(m => m.Destructive).Select(m => new ReworkItem
        {
            Source = ReworkSource.Qa,
            Required = true,
            Title = "Destructive DDL",
            Detail = string.Join("; ", m.Statements),
            File = m.File,
            RuleId = "SAFETY-DDL",
            Fix = $"Remove {string.Join("; ", m.Statements)}. Deprecate instead (rename, stop reading, mark obsolete) and keep scripts idempotent.",
        }));
        if (!qa.AppStarted)
        {
            items.Add(new ReworkItem { Source = ReworkSource.Qa, Required = true, Title = "The app did not start", Fix = "Make the target app start and serve its pages." });
        }

        return new ReworkEntry
        {
            Sequence = 1,
            Trigger = ReworkTrigger.QaFailure,
            ReviewCycle = reviewCycle,
            DevAttempt = devAttempt,
            CreatedUtc = nowUtc,
            Summary = $"QA failed: {qa.TestsFailed} of {qa.TestsRun} tests failed. {qa.ReworkInstructions}".Trim(),
            Items = items,
        };
    }

    public static ReworkEntry ForReview(ReviewReportArtifact review, int reviewCycle, int devAttempt, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(review);
        var tally = ReviewAggregator.Tally(review);
        var items = review.Categories
            .SelectMany(c => c.Findings
                .Where(f => f.Severity != ReviewSeverity.Suggestion)
                .Select(f => new ReworkItem
                {
                    Source = c.Category switch
                    {
                        ReviewCategory.Security => ReworkSource.Security,
                        ReviewCategory.UiUx => ReworkSource.UiUx,
                        _ => ReworkSource.Codebase,
                    },
                    Required = f.Severity == ReviewSeverity.Critical,
                    Title = $"[{f.Severity}] {f.Title}",
                    Detail = f.Description,
                    File = f.File,
                    Line = f.Line,
                    RuleId = f.RuleId,
                    Fix = f.Recommendation,
                }))
            .OrderByDescending(i => i.Required)
            .ToList();

        return new ReworkEntry
        {
            Sequence = 1,
            Trigger = ReworkTrigger.ReviewCritical,
            ReviewCycle = reviewCycle,
            DevAttempt = devAttempt,
            CreatedUtc = nowUtc,
            Summary = $"Review cycle {review.Cycle} found {tally.Critical} Critical and {tally.Warning} Warning finding(s) on {Short(review.CommitSha)}. " +
                      "Fix every Critical item; fix Warnings when it is cheap and safe.",
            Items = items,
        };
    }

    public static ReworkEntry ForPrRejection(string feedback, int reviewCycle, int devAttempt, DateTime nowUtc) => new()
    {
        Sequence = 1,
        Trigger = ReworkTrigger.PrRejected,
        ReviewCycle = reviewCycle,
        DevAttempt = devAttempt,
        CreatedUtc = nowUtc,
        Summary = $"A reviewer rejected the PR: {feedback}",
        Items = [new ReworkItem { Source = ReworkSource.Human, Required = true, Title = "PR feedback", Fix = feedback }],
    };

    /// <summary>Short text for the dashboard's "feedback queued" panel and the step log.</summary>
    public static string Describe(ReworkInstructionsArtifact rework)
    {
        ArgumentNullException.ThrowIfNull(rework);
        var sb = new StringBuilder();
        sb.AppendLine($"Rework #{rework.Current.Sequence} ({rework.Current.Trigger}) for dev attempt {rework.NextDevAttempt}: {rework.Current.Summary}");
        foreach (var item in rework.Current.Items.Take(10))
        {
            var where = string.IsNullOrEmpty(item.File) ? "" : $" ({item.File}{(item.Line is null ? "" : $":{item.Line}")})";
            var detail = string.IsNullOrWhiteSpace(item.Detail) ? "" : $" {item.Detail}";
            sb.AppendLine($"- {(item.Required ? "MUST" : "should")}: {item.Title}{where}:{detail} Fix: {item.Fix}");
        }

        if (!string.IsNullOrWhiteSpace(rework.Current.ErrorTrace))
        {
            sb.AppendLine("Error trace:").AppendLine(Clip(rework.Current.ErrorTrace, 1_500));
        }

        return sb.ToString().Trim();
    }

    private static string Short(string sha) => string.IsNullOrEmpty(sha) ? "the latest commit" : $"commit {sha[..Math.Min(7, sha.Length)]}";

    private static string Clip(string text, int max = MaxTraceChars) =>
        string.IsNullOrEmpty(text) || text.Length <= max ? text ?? "" : text[..max] + "\n...[truncated]";
}
