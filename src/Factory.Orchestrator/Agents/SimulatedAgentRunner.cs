using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Memory;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Agents;

/// <summary>
/// Demo runner (Factory:Claude:Mode = Simulated): returns canned, schema-valid artifacts so the
/// dashboard and state machine can be exercised end to end without the Claude Code CLI.
/// <para>With <see cref="SimulatedScenario.ReworkLoops"/> (the default) the first dev attempt fails to build
/// (inner retry loop) and review cycle 1 raises one Critical OWASP finding (review rework loop), so every
/// loop can be clicked through. QA writes wireframe PNGs for Desktop / Tablet / Mobile.</para>
/// </summary>
public sealed class SimulatedAgentRunner(IArtifactSchemaValidator validator, IOptions<FactoryOptions> options, FactoryPaths paths,
    IAgentProgressStore? progress = null) : IAgentRunner
{
    private static readonly string[] Routes = ["/", "/sales"];

    public async Task<AgentRunResult> RunAsync(AgentInvocation invocation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var delay = options.Value.Claude.SimulatedDelayMilliseconds;

        // No working directory: the simulated agents change no files, so the run page shows steps only.
        using var session = (progress ?? NullAgentProgressStore.Instance).Begin(
            new AgentProgressStart(invocation.RunId, invocation.AgentName, invocation.Stage, invocation.Attempt));
        session.SetSession("simulated", "simulated");
        var steps = SimulatedSteps(invocation);
        if (invocation.OutputKind == ArtifactKind.DevResult)
        {
            session.SetTodos([new AgentTodo("Implement the plan", "in_progress"), new AgentTodo("Build and run the tests", "pending")]);
        }

        foreach (var (step, index) in steps.Select((s, i) => (s, i)))
        {
            session.Report(new AgentActivity(DateTime.UtcNow, index == 0 ? AgentActivityKind.Started : AgentActivityKind.Tool, step));
            if (delay > 0)
            {
                await Task.Delay(delay / steps.Count, cancellationToken).ConfigureAwait(false);
            }
        }

        var rework = options.Value.Claude.SimulatedScenario == SimulatedScenario.ReworkLoops;
        var json = invocation.OutputKind switch
        {
            ArtifactKind.Intake => FactoryJson.Serialize(SampleArtifacts.Intake(invocation.RunId, invocation.ItemId)),
            ArtifactKind.Plan => FactoryJson.Serialize(SampleArtifacts.Plan(invocation.RunId, invocation.ItemId)),
            ArtifactKind.Design => FactoryJson.Serialize(await DesignAsync(invocation, cancellationToken).ConfigureAwait(false)),
            ArtifactKind.DevResult => FactoryJson.Serialize(rework && invocation is { ReviewCycle: 0, Attempt: 1 }
                ? SampleArtifacts.FailedBuild(invocation.RunId, invocation.ItemId, invocation.Attempt)
                : SampleArtifacts.DevResult(invocation.RunId, invocation.Attempt, invocation.ItemId, invocation.ReviewCycle)),
            ArtifactKind.QaReport => FactoryJson.Serialize(await WriteQaAuditAsync(invocation, cancellationToken).ConfigureAwait(false)),
            ArtifactKind.Review => FactoryJson.Serialize(SampleArtifacts.ScenarioReview(invocation.RunId, invocation.Attempt,
                CategoryFor(invocation.AgentName), withCritical: rework && invocation.ReviewCycle == 0)),
            ArtifactKind.CuratedMemory => FactoryJson.Serialize(await CurateAsync(invocation, cancellationToken).ConfigureAwait(false)),
            _ => throw new ArgumentOutOfRangeException(nameof(invocation)),
        };

        var validation = validator.Validate(invocation.OutputKind, json);
        session.Complete(validation.IsValid, validation.IsValid ? $"Returned a valid {invocation.OutputKind} (simulated)" : "Simulated artifact broke its schema.");
        return new AgentRunResult
        {
            Succeeded = validation.IsValid,
            OutputJson = json,
            ValidationErrors = validation.Errors,
            FailureKind = validation.IsValid ? AgentFailureKind.None : AgentFailureKind.SchemaViolation,
            Error = validation.IsValid ? null : "Simulated artifact broke its schema.",
            Duration = TimeSpan.FromMilliseconds(delay),
            Usage = new AgentUsage(1200, 400, 0, 0, 0m),
            SessionId = "simulated",
        };
    }

    /// <summary>The steps the run page shows for a simulated agent: what the real one would roughly do.</summary>
    private static IReadOnlyList<string> SimulatedSteps(AgentInvocation invocation) => invocation.OutputKind switch
    {
        ArtifactKind.DevResult =>
        [
            "Session started (simulated)", $"Read .sdlc/runs/{invocation.RunId:D}/02_plan.json", "Edit SampleApp/Components/Pages/Sales.razor",
            "Run: dotnet build --nologo", "Run: dotnet test --nologo --no-build",
        ],
        ArtifactKind.QaReport => ["Session started (simulated)", "Run: dotnet run --project SampleApp", "Run: node audit.mjs (Desktop, Tablet, Mobile)"],
        ArtifactKind.Review => ["Session started (simulated)", "Run: git diff main...HEAD", "Search for \"FromSqlRaw\""],
        _ => ["Session started (simulated)", $"Read backlog/{invocation.ItemId}.md", "Return the result"],
    };

    /// <summary>What the real designer does, without an LLM: the sample Sales orders mockup, written into the revision folder.</summary>
    private async Task<DesignArtifact> DesignAsync(AgentInvocation invocation, CancellationToken ct)
    {
        var (revision, directory, sha) = SimulatedDesignPrompt.Values(invocation.Prompt);
        await Design.SampleMockup.WriteAsync(Path.Combine((invocation.Paths ?? paths).RunDirectory(invocation.RunId), directory), ct).ConfigureAwait(false);
        return Design.SampleMockup.Design(invocation.RunId, invocation.ItemId, revision, sha);
    }

    /// <summary>What the real QA agent does with tools/playwright-audit, minus the browser: PNGs plus ui-audit-report.json.</summary>
    private async Task<QaReportArtifact> WriteQaAuditAsync(AgentInvocation invocation, CancellationToken ct)
    {
        var relative = FactoryPaths.QaAuditRelativeDirectory(invocation.ReviewCycle, invocation.Attempt);
        var absolute = (invocation.Paths ?? paths).QaAuditDirectory(invocation.RunId, invocation.ReviewCycle, invocation.Attempt);
        var shots = new List<DeviceScreenshot>();
        foreach (var route in Routes)
        {
            foreach (var device in Enum.GetValues<DeviceKind>())
            {
                var slug = route == "/" ? "home" : route.Trim('/').Replace('/', '-');
                var file = $"screenshots/{device.ToString().ToLowerInvariant()}/{slug}.png";
                var target = Path.Combine(absolute, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllBytesAsync(target, PlaceholderScreenshot.Create(device, rows: route == "/" ? 3 : 8), ct).ConfigureAwait(false);
                var (w, h) = PlaceholderScreenshot.Viewport(device);
                shots.Add(new DeviceScreenshot
                {
                    Route = route,
                    Device = device,
                    Width = w,
                    Height = h,
                    Path = $"{relative}/{file}",
                    HorizontalOverflow = false,
                    UndersizedTouchTargets = device == DeviceKind.Desktop ? 0 : 2,
                });
            }
        }

        var report = SampleArtifacts.QaReport(invocation.RunId, invocation.Attempt, QaVerdict.Pass) with
        {
            CommitSha = SampleArtifacts.CommitFor(invocation.RunId, invocation.Attempt, invocation.ReviewCycle),
            AuditDirectory = relative,
            Screenshots = shots,
        };
        var uiReport = new
        {
            tool = "playwright-audit (simulated)",
            standard = "WCAG 2.1 AA",
            devices = Enum.GetValues<DeviceKind>().Select(d => new { name = d.ToString(), width = PlaceholderScreenshot.Viewport(d).Width, height = PlaceholderScreenshot.Viewport(d).Height }),
            routes = Routes,
            results = shots.Select(s => new { route = s.Route, device = s.Device.ToString(), screenshot = s.Path[(relative.Length + 1)..], horizontalOverflow = new { detected = s.HorizontalOverflow } }),
            accessibility = report.Accessibility,
        };
        await File.WriteAllTextAsync(Path.Combine(absolute, "ui-audit-report.json"),
            System.Text.Json.JsonSerializer.Serialize(uiReport, FactoryJson.Options), ct).ConfigureAwait(false);
        return report;
    }

    /// <summary>What the real curator agent does, without an LLM: distil the run folder's artifacts with <see cref="CuratedMemoryBuilder"/>.</summary>
    private async Task<CuratedMemoryRecord> CurateAsync(AgentInvocation invocation, CancellationToken ct)
    {
        var dir = (invocation.Paths ?? paths).RunDirectory(invocation.RunId);
        var outcome = SimulatedCuratorPrompt.Outcome(invocation.Prompt);
        return CuratedMemoryBuilder.Build(
            invocation.RunId,
            invocation.ItemId,
            outcome,
            await ReadAsync<IntakeArtifact>(dir, ArtifactKind.Intake, ct).ConfigureAwait(false),
            await ReadAsync<PlanArtifact>(dir, ArtifactKind.Plan, ct).ConfigureAwait(false),
            await ReadAsync<DevResultArtifact>(dir, ArtifactKind.DevResult, ct).ConfigureAwait(false),
            await ReadAsync<ReworkInstructionsArtifact>(dir, ArtifactKind.ReworkInstructions, ct).ConfigureAwait(false),
            SimulatedCuratorPrompt.HumanFeedback(invocation.Prompt));
    }

    private static async Task<T?> ReadAsync<T>(string runDirectory, ArtifactKind kind, CancellationToken ct) where T : class
    {
        var path = Path.Combine(runDirectory, kind.FileName());
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return FactoryJson.Deserialize<T>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static ReviewCategory CategoryFor(string agentName) => agentName switch
    {
        _ when agentName.EndsWith("security", StringComparison.OrdinalIgnoreCase) => ReviewCategory.Security,
        _ when agentName.EndsWith("uiux", StringComparison.OrdinalIgnoreCase) => ReviewCategory.UiUx,
        _ => ReviewCategory.Codebase,
    };
}

/// <summary>Reads the two facts the simulated curator needs back out of the curator prompt built by PromptBuilder.Curator.</summary>
internal static class SimulatedCuratorPrompt
{
    public static CurationOutcome Outcome(string prompt) =>
        prompt.Contains("Curation outcome: Rejected", StringComparison.Ordinal) ? CurationOutcome.Rejected : CurationOutcome.Approved;

    public static string? HumanFeedback(string prompt)
    {
        const string heading = "Human feedback on this decision";
        var start = prompt.IndexOf(heading, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var open = prompt.IndexOf("```text", start, StringComparison.Ordinal);
        var close = open < 0 ? -1 : prompt.IndexOf("```", open + 7, StringComparison.Ordinal);
        if (open < 0 || close < 0)
        {
            return null;
        }

        var text = prompt[(open + 7)..close].Trim();
        return text is "" or "(none)" ? null : text;
    }
}

/// <summary>Valid example artifacts, shared by the simulated runner and the tests.</summary>
public static class SampleArtifacts
{
    /// <summary>A curated record as the curator agent would return it after an approved PR with one security rework.</summary>
    public static CuratedMemoryRecord CuratedMemory(Guid runId, string itemId, CurationOutcome outcome = CurationOutcome.Approved) => new()
    {
        RunId = runId.ToString("D"),
        ItemId = itemId,
        Outcome = outcome,
        Title = $"{itemId}: region filter on the Sales page",
        Summary = "Added a region filter to the Blazor Sales page, backed by a parameterised EF Core query on sales.SalesOrder.",
        Rationale = "Sales managers need per-region totals; the filter reuses the existing page and query instead of a new report.",
        ModifiedFiles = ["SampleApp/Components/Pages/Sales.razor"],
        ArchitecturePatterns = ["EF Core through IDbContextFactory with parameterised queries"],
        StackTags = [StackLayer.Blazor, StackLayer.Sql],
        LessonsLearned =
        [
            new LessonLearned
            {
                Category = LessonCategory.Owasp,
                Title = "SQL injection through FromSqlRaw interpolation",
                Problem = "The first attempt built the region filter with string interpolation passed to FromSqlRaw.",
                Resolution = "Use FromSql($\"... WHERE Region = {region}\") or a LINQ Where clause so the value is a parameter.",
                Recurring = false,
                RuleIds = ["OWASP-A03"],
            },
        ],
        RuleSuggestions =
        [
            new RuleSuggestion
            {
                TargetFile = ".claude/rules/data-access.md",
                Bullet = "Filters from UI inputs go through LINQ or FromSql interpolation, never FromSqlRaw with $\"...\".",
                Rationale = "A Critical OWASP-A03 finding cost a review cycle on this run.",
            },
        ],
    };

    public static IntakeArtifact Intake(Guid runId, string itemId) => new()
    {
        RunId = runId.ToString("D"),
        ItemId = itemId,
        Source = "markdown",
        ItemType = WorkItemType.Feature,
        Priority = WorkItemPriority.High,
        Title = $"{itemId} (simulated intake)",
        Summary = "Simulated intake summary for pipeline demos.",
        AcceptanceCriteria = ["The change is visible in the dashboard."],
        AffectedLayers = [StackLayer.Blazor, StackLayer.Sql],
        DuplicateCheck = new DuplicateCheck { IsDuplicate = false, Notes = "No overlapping runs found." },
        ClassificationRationale = "Simulated: UI page plus a SQL query change.",
    };

    public static PlanArtifact Plan(Guid runId, string itemId) => new()
    {
        RunId = runId.ToString("D"),
        ItemId = itemId,
        Summary = "Simulated plan.",
        EstimatedComplexity = Complexity.Medium,
        ImpactedComponents =
        [
            new ImpactedComponent { Path = "SampleApp/Components/Pages/Sales.razor", Layer = StackLayer.Blazor, ChangeType = ChangeType.Modify, Description = "Add filter." },
        ],
        ImpactedTables =
        [
            new ImpactedTable { Schema = "sales", Name = "SalesOrder", ChangeType = ChangeType.Modify, Description = "Read only." },
        ],
        Tasks =
        [
            new PlanTask { Id = "T1", Title = "Add filter", Description = "Add a region filter to the Sales page.", Layer = StackLayer.Blazor },
        ],
        Risks = ["None (simulated)."],
        TestStrategy = "bUnit test for the filter; integration test for the query.",
    };

    /// <summary>A stable fake commit SHA (40 hex chars) per run, attempt and review cycle.</summary>
    public static string CommitFor(Guid runId, int attempt, int reviewCycle = 0) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{runId:D}/{reviewCycle}/{attempt}")));

    public static DevResultArtifact DevResult(Guid runId, int attempt, string itemId = "FEAT-001", int reviewCycle = 0) => new()
    {
        RunId = runId.ToString("D"),
        Attempt = Math.Clamp(attempt, 1, 3),
        Status = DevStatus.Succeeded,
        Summary = "Simulated development result.",
        Branch = $"feat/{itemId}",
        CommitSha = CommitFor(runId, attempt, reviewCycle),
        ChangedFiles =
        [
            new ChangedFile { Path = "SampleApp/Components/Pages/Sales.razor", ChangeType = ChangeType.Modify, Description = "Added filter." },
        ],
        BuildSucceeded = true,
        TestsSucceeded = true,
        TestsRun = 12,
        TestsFailed = 0,
        TestsAdded = 1,
    };

    public static DevResultArtifact FailedBuild(Guid runId, string itemId, int attempt) => DevResult(runId, attempt, itemId) with
    {
        Status = DevStatus.Failed,
        Summary = "Simulated: the region filter does not compile yet.",
        CommitSha = "",
        BuildSucceeded = false,
        TestsSucceeded = false,
        TestsRun = 0,
        ErrorTrace = "SampleApp/Components/Pages/Sales.razor(42,17): error CS0103: The name '_region' does not exist in the current context",
    };

    public static QaReportArtifact QaReport(Guid runId, int attempt, QaVerdict verdict) => new()
    {
        RunId = runId.ToString("D"),
        Attempt = Math.Clamp(attempt, 1, 3),
        Verdict = verdict,
        CommitSha = CommitFor(runId, attempt),
        TestsRun = 10,
        TestsPassed = verdict == QaVerdict.Pass ? 10 : 9,
        TestsFailed = verdict == QaVerdict.Pass ? 0 : 1,
        Failures = verdict == QaVerdict.Pass
            ? []
            : [new QaFailure { Test = "SalesFilterTests.FiltersByRegion", Message = "Expected 3 rows, got 0.", Severity = FindingSeverity.High }],
        MigrationChecks = [new MigrationCheck { File = "Database/001_CreateSalesSchema.sql", Destructive = false }],
        AppStarted = true,
        AuditDirectory = FactoryPaths.QaAuditRelativeDirectory(0, attempt),
        Screenshots =
        [
            new DeviceScreenshot { Route = "/sales", Device = DeviceKind.Desktop, Width = 1440, Height = 900, Path = $"{FactoryPaths.QaAuditRelativeDirectory(0, attempt)}/screenshots/desktop/sales.png", HorizontalOverflow = false },
            new DeviceScreenshot { Route = "/sales", Device = DeviceKind.Tablet, Width = 768, Height = 1024, Path = $"{FactoryPaths.QaAuditRelativeDirectory(0, attempt)}/screenshots/tablet/sales.png", HorizontalOverflow = false },
            new DeviceScreenshot { Route = "/sales", Device = DeviceKind.Mobile, Width = 390, Height = 844, Path = $"{FactoryPaths.QaAuditRelativeDirectory(0, attempt)}/screenshots/mobile/sales.png", HorizontalOverflow = false, UndersizedTouchTargets = 2 },
        ],
        Accessibility =
        [
            new AccessibilityFinding
            {
                Route = "/sales", Device = DeviceKind.Mobile, RuleId = "color-contrast", Impact = AccessibilityImpact.Serious, Wcag = ["1.4.3"],
                Description = "Ensures the contrast between foreground and background colors meets WCAG 2 AA minimum contrast ratio thresholds",
                HelpUrl = "https://dequeuniversity.com/rules/axe/4.10/color-contrast", NodeCount = 2,
            },
        ],
        ReworkInstructions = verdict == QaVerdict.Pass ? "" : "Fix the region filter predicate.",
    };

    /// <summary>A single-category reviewer report. ChangesRequested means one Critical finding.</summary>
    public static ReviewReportArtifact Review(Guid runId, int cycle, ReviewCategory category, ReviewVerdict verdict) =>
        ScenarioReview(runId, cycle, category, withCritical: verdict == ReviewVerdict.ChangesRequested, includeAdvice: false);

    public static ReviewReportArtifact ScenarioReview(Guid runId, int cycle, ReviewCategory category, bool withCritical, bool includeAdvice = true)
    {
        var findings = new List<ReviewFinding>();
        if (withCritical)
        {
            findings.Add(category switch
            {
                ReviewCategory.Security => new ReviewFinding
                {
                    Id = "SEC-1", Severity = ReviewSeverity.Critical, Title = "SQL injection through FromSqlRaw interpolation",
                    Description = "Simulated finding: the region filter builds SQL with string interpolation passed to FromSqlRaw.",
                    File = "SampleApp/Components/Pages/Sales.razor", Line = 48, RuleId = "OWASP-A03",
                    Recommendation = "Use FromSql($\"... WHERE Region = {region}\") or a LINQ Where clause so the value is sent as a parameter.",
                },
                ReviewCategory.UiUx => new ReviewFinding
                {
                    Id = "UX-1", Severity = ReviewSeverity.Critical, Title = "Region filter has no accessible name",
                    Description = "Simulated finding: the MudSelect has no Label, so screen readers announce an unnamed combo box.",
                    File = "SampleApp/Components/Pages/Sales.razor", Line = 12, RuleId = "WCAG-4.1.2", Device = DeviceKind.Mobile,
                    Recommendation = "Add Label=\"Sales region\" to the MudSelect.",
                },
                _ => new ReviewFinding
                {
                    Id = "CODE-1", Severity = ReviewSeverity.Critical, Title = "N+1 query loading customers",
                    Description = "Simulated finding: Customer is loaded per row inside the render loop.",
                    File = "SampleApp/Components/Pages/Sales.razor", Line = 61, RuleId = "EFCORE-N+1",
                    Recommendation = "Load orders with .Include(o => o.Customer) in one query.",
                },
            });
        }

        if (includeAdvice)
        {
            findings.Add(category switch
            {
                ReviewCategory.UiUx => new ReviewFinding
                {
                    Id = "UX-2", Severity = cycle <= 1 ? ReviewSeverity.Warning : ReviewSeverity.Suggestion, Title = "Pager buttons are below 44x44 px on Mobile",
                    Description = "The table pager icons measure 36x36 CSS px at 390px wide.",
                    File = "SampleApp/Components/Pages/Sales.razor", Line = null, RuleId = "WCAG-2.5.5", Device = DeviceKind.Mobile,
                    Recommendation = "Set Dense=\"false\" on the MudTablePager or give its buttons min-width/min-height 44px.",
                },
                ReviewCategory.Security => new ReviewFinding
                {
                    Id = "SEC-2", Severity = ReviewSeverity.Suggestion, Title = "Page has no [Authorize] attribute",
                    Description = "The Sales page is reachable anonymously; fine for the pilot, not for production.",
                    File = "SampleApp/Components/Pages/Sales.razor", Line = 1, RuleId = "OWASP-A01",
                    Recommendation = "Add @attribute [Authorize(Policy = \"SalesReader\")] once authentication is configured.",
                },
                _ => new ReviewFinding
                {
                    Id = "CODE-2", Severity = ReviewSeverity.Suggestion, Title = "Move the query into a service",
                    Description = "The page queries the DbContext directly.",
                    File = "SampleApp/Components/Pages/Sales.razor", Line = 40, RuleId = "SOLID-SRP",
                    Recommendation = "Extract ISalesQueries with a GetOrdersAsync(region, ct) method and inject it.",
                },
            });
        }

        var verdict = withCritical ? ReviewVerdict.ChangesRequested : ReviewVerdict.Approved;
        return new ReviewReportArtifact
        {
            RunId = runId.ToString("D"),
            Cycle = Math.Clamp(cycle, 1, 3),
            CommitSha = CommitFor(runId, 1, Math.Max(0, cycle - 1)),
            OverallVerdict = verdict,
            Categories = [new ReviewCategoryReport { Category = category, Verdict = verdict, Findings = findings }],
        };
    }
}
