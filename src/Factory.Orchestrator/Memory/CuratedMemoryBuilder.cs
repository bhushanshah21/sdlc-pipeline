using Factory.Contracts.Artifacts;

namespace Factory.Orchestrator.Memory;

/// <summary>
/// Deterministic curation from a run's artifacts, without an LLM. Used by the simulated curator so the memory
/// loop can be clicked through offline, and as a reference for what the real curator agent should produce:
/// every required rework item becomes a lesson (grouped, flagged recurring when it came back), human
/// rejection feedback becomes a HumanFeedback lesson, and recurring Critical causes become rule suggestions.
/// </summary>
public static class CuratedMemoryBuilder
{
    public static CuratedMemoryRecord Build(
        Guid runId,
        string itemId,
        CurationOutcome outcome,
        IntakeArtifact? intake,
        PlanArtifact? plan,
        DevResultArtifact? dev,
        ReworkInstructionsArtifact? rework,
        string? humanFeedback)
    {
        var layers = (intake?.AffectedLayers ?? [])
            .Concat(plan?.Tasks.Select(t => t.Layer) ?? [])
            .Distinct()
            .ToList();
        var lessons = LessonsFromRework(rework).ToList();
        if (outcome == CurationOutcome.Rejected && !string.IsNullOrWhiteSpace(humanFeedback))
        {
            lessons.Insert(0, HumanFeedbackLesson(humanFeedback));
        }

        var built = dev?.Summary is { Length: > 0 } devSummary ? $" Built: {devSummary}" : "";
        var summary = outcome == CurationOutcome.Approved
            ? $"{intake?.Summary ?? plan?.Summary ?? itemId}{built}"
            : $"Attempted (PR rejected): {intake?.Summary ?? plan?.Summary ?? itemId}{built}";
        var rationale = string.Join(" ", new[] { plan?.Summary, plan?.Risks.FirstOrDefault() is { } risk ? $"Main risk: {risk}" : null }
            .Where(s => !string.IsNullOrWhiteSpace(s)));

        return new CuratedMemoryRecord
        {
            RunId = runId.ToString("D"),
            ItemId = itemId,
            Outcome = outcome,
            Title = Clip(intake?.Title ?? itemId, 200),
            Summary = Clip(summary, 1200),
            Rationale = Clip(rationale, 1200),
            ModifiedFiles = (dev?.ChangedFiles.Select(f => f.Path) ?? plan?.ImpactedComponents.Select(c => c.Path) ?? []).Distinct().Take(100).ToList(),
            ArchitecturePatterns = Patterns(plan, layers).Take(10).ToList(),
            StackTags = layers,
            LessonsLearned = lessons.Take(10).ToList(),
            RuleSuggestions = outcome == CurationOutcome.Approved ? Suggestions(lessons).Take(5).ToList() : [],
        };
    }

    public static LessonLearned HumanFeedbackLesson(string feedback) => new()
    {
        Category = LessonCategory.HumanFeedback,
        Title = Clip("Reviewer rejected the PR: " + FirstLine(feedback), 200),
        Problem = Clip(feedback.Trim(), 1000),
        Resolution = Clip("Address the reviewer's feedback before asking for approval again: " + FirstLine(feedback), 1000),
        Recurring = false,
    };

    public static LessonCategory CategoryFor(ReworkSource source, string ruleId, string file) => source switch
    {
        ReworkSource.Human => LessonCategory.HumanFeedback,
        ReworkSource.Security => LessonCategory.Owasp,
        ReworkSource.UiUx => LessonCategory.Accessibility,
        ReworkSource.Qa => LessonCategory.Qa,
        _ when IsSql(ruleId, file) => LessonCategory.Sql,
        ReworkSource.Codebase => LessonCategory.Codebase,
        _ => LessonCategory.Build,
    };

    private static IEnumerable<LessonLearned> LessonsFromRework(ReworkInstructionsArtifact? rework)
    {
        if (rework is null)
        {
            return [];
        }

        var entries = rework.History.Append(rework.Current).ToList();
        return entries
            .SelectMany(e => e.Items.Where(i => i.Required).Select(i => (Entry: e, Item: i)))
            .GroupBy(x => (x.Item.Source, Key: string.IsNullOrWhiteSpace(x.Item.RuleId) ? x.Item.Title : x.Item.RuleId))
            .Select(g =>
            {
                var item = g.Last().Item;
                var cycles = g.Select(x => (x.Entry.ReviewCycle, x.Entry.DevAttempt)).Distinct().Count();
                return new LessonLearned
                {
                    Category = CategoryFor(item.Source, item.RuleId, item.File),
                    Title = Clip(item.Title, 200),
                    Problem = Clip(MemoryText.Join(item.Detail, string.IsNullOrEmpty(item.File) ? null : $"Seen in {item.File}"), 1000) is { Length: > 0 } p ? p : Clip(item.Title, 1000),
                    Resolution = Clip(string.IsNullOrWhiteSpace(item.Fix) ? "Fixed in the approved rework." : item.Fix, 1000),
                    Recurring = cycles > 1,
                    RuleIds = string.IsNullOrWhiteSpace(item.RuleId) ? [] : [item.RuleId],
                };
            });
    }

    private static IEnumerable<RuleSuggestion> Suggestions(IEnumerable<LessonLearned> lessons) =>
        lessons
            .Where(l => l.Category is LessonCategory.Owasp or LessonCategory.Accessibility or LessonCategory.Sql)
            .Select(l => new RuleSuggestion
            {
                TargetFile = l.Category switch
                {
                    LessonCategory.Accessibility => ".claude/rules/blazor.md",
                    _ => ".claude/rules/data-access.md", // shared by every database; the engine files are per project
                },
                Bullet = Clip($"{(l.RuleIds.Count > 0 ? $"{l.RuleIds[0]}: " : "")}{l.Resolution}", 400),
                Rationale = Clip($"A {l.Category} rework was needed for \"{l.Title}\"{(l.Recurring ? " more than once" : "")}; a rule would catch it before review.", 600),
            });

    private static IEnumerable<string> Patterns(PlanArtifact? plan, IReadOnlyList<StackLayer> layers)
    {
        if (layers.Contains(StackLayer.Blazor))
        {
            yield return "Blazor Interactive Server page with MudBlazor components";
        }

        if (layers.Contains(StackLayer.Sql) || plan?.ImpactedTables.Count > 0)
        {
            yield return "EF Core through IDbContextFactory with parameterised queries";
            yield return "Idempotent, additive SQL changes (CREATE OR ALTER / IF NOT EXISTS)";
        }

        if (layers.Contains(StackLayer.Ssrs))
        {
            yield return "SSRS .rdl report bound to a stored procedure";
        }

        if (layers.Contains(StackLayer.PowerBi))
        {
            yield return "Power BI .pbip project with TMDL measures";
        }
    }

    private static bool IsSql(string ruleId, string file) =>
        ruleId.StartsWith("EFCORE", StringComparison.OrdinalIgnoreCase)
        || ruleId.StartsWith("SQL", StringComparison.OrdinalIgnoreCase)
        || file.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

    private static string FirstLine(string text) => text.Trim().Split('\n')[0].Trim();

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";
}
