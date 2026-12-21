using Factory.Contracts.Artifacts;

namespace Factory.Orchestrator.Workflow;

/// <summary>One reviewer's validated output, tagged with the category it was asked to review.</summary>
public sealed record ReviewerOutput(ReviewCategory Category, ReviewReportArtifact Report);

/// <summary>Severity totals for a combined review.</summary>
public sealed record ReviewTally(int Critical, int Warning, int Suggestion)
{
    public int Total => Critical + Warning + Suggestion;
}

/// <summary>
/// Fan-in for the parallel reviewers: merges the Codebase, Security and UI/UX reports into
/// 05_combined_review.json. Verdicts are derived from the findings, not trusted from the agents:
/// a category (and the whole review) requests changes exactly when it has a Critical finding.
/// </summary>
public static class ReviewAggregator
{
    public static ReviewReportArtifact Merge(Guid runId, int cycle, string commitSha, IEnumerable<ReviewerOutput> outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        var categories = new List<ReviewCategoryReport>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in outputs.GroupBy(o => o.Category).OrderBy(g => g.Key))
        {
            // A reviewer should return one entry for its own category. If it returned others (or mislabelled
            // its entry), its findings still count, under the category it was asked to review.
            var findings = new List<ReviewFinding>();
            foreach (var entry in group.SelectMany(o => o.Report.Categories))
            {
                foreach (var finding in entry.Findings)
                {
                    findings.Add(finding with { Id = UniqueId(finding.Id, group.Key, usedIds) });
                }
            }

            var ordered = findings.OrderBy(f => f.Severity).ThenBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line).ToList();
            categories.Add(new ReviewCategoryReport
            {
                Category = group.Key,
                Verdict = VerdictFor(ordered),
                Findings = ordered,
            });
        }

        if (categories.Count == 0)
        {
            throw new ArgumentException("At least one reviewer output is required.", nameof(outputs));
        }

        return new ReviewReportArtifact
        {
            RunId = runId.ToString("D"),
            Cycle = Math.Clamp(cycle, 1, 3),
            CommitSha = commitSha,
            OverallVerdict = categories.Any(c => c.Verdict == ReviewVerdict.ChangesRequested)
                ? ReviewVerdict.ChangesRequested
                : ReviewVerdict.Approved,
            Categories = categories,
        };
    }

    public static ReviewTally Tally(ReviewReportArtifact review)
    {
        ArgumentNullException.ThrowIfNull(review);
        var all = review.Categories.SelectMany(c => c.Findings).ToList();
        return new ReviewTally(
            all.Count(f => f.Severity == ReviewSeverity.Critical),
            all.Count(f => f.Severity == ReviewSeverity.Warning),
            all.Count(f => f.Severity == ReviewSeverity.Suggestion));
    }

    public static IReadOnlyList<(ReviewCategory Category, ReviewFinding Finding)> CriticalFindings(ReviewReportArtifact review)
    {
        ArgumentNullException.ThrowIfNull(review);
        return review.Categories
            .SelectMany(c => c.Findings.Where(f => f.Severity == ReviewSeverity.Critical).Select(f => (c.Category, f)))
            .ToList();
    }

    public static ReviewVerdict VerdictFor(IEnumerable<ReviewFinding> findings) =>
        findings.Any(f => f.Severity == ReviewSeverity.Critical) ? ReviewVerdict.ChangesRequested : ReviewVerdict.Approved;

    /// <summary>Display name used on the dashboard and in rework instructions.</summary>
    public static string DisplayName(ReviewCategory category) => category switch
    {
        ReviewCategory.Codebase => "Codebase",
        ReviewCategory.Security => "OWASP Security",
        ReviewCategory.UiUx => "UI/UX & ADA",
        _ => category.ToString(),
    };

    private static string UniqueId(string id, ReviewCategory category, HashSet<string> used)
    {
        var candidate = string.IsNullOrWhiteSpace(id) ? $"{category}-{used.Count + 1}" : id.Trim();
        var unique = candidate;
        for (var n = 2; !used.Add(unique); n++)
        {
            unique = $"{candidate}-{n}";
        }

        return unique;
    }
}
