using Factory.Contracts.Artifacts;

namespace Factory.Orchestrator.Design;

public enum MockupCaptureStatus
{
    /// <summary>Screenshots and the accessibility scan ran.</summary>
    Captured,

    /// <summary>Not run (Simulated mode, or turned off with Factory:Design:CaptureScreenshots).</summary>
    Skipped,

    /// <summary>The audit tool could not run (no Node.js, no Playwright browser...). The mockups are still reviewable.</summary>
    Failed,
}

/// <summary>A screenshot of one mockup at one device size. <see cref="Path"/> is relative to the run folder.</summary>
public sealed record MockupScreenshot
{
    public required string ScreenId { get; init; }
    public required DeviceKind Device { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required string Path { get; init; }
    public bool HorizontalOverflow { get; init; }
}

public sealed record DesignContrastRecord(string Foreground, string Background, ContrastUse Use, string ForegroundValue, string BackgroundValue,
    double Ratio, double Required, bool Passes)
{
    public static DesignContrastRecord From(ContrastResult r) =>
        new(r.Check.Foreground, r.Check.Background, r.Check.Use, r.ForegroundValue, r.BackgroundValue, Math.Round(r.Ratio, 2), r.Required, r.Passes);
}

/// <summary>
/// 02_design_check.json: what the orchestrator checked about a design revision (not written by an agent): which tokens
/// file was used, the contrast results, mockup lint violations and the Desktop / Mobile screenshots with their
/// accessibility scan. Shown at the design approval gate.
/// </summary>
public sealed record DesignCheck
{
    public const string FileName = "02_design_check.json";

    public required int Revision { get; init; }
    public required int Attempt { get; init; }
    public required string Directory { get; init; }

    /// <summary>"design/tokens.json" when the project has one, otherwise "factory default (templates/design/tokens.json)".</summary>
    public required string TokensSource { get; init; }
    public required string TokensSha256 { get; init; }
    public IReadOnlyList<DesignContrastRecord> Contrast { get; init; } = [];
    public IReadOnlyList<string> TokenWarnings { get; init; } = [];
    public IReadOnlyList<string> Violations { get; init; } = [];
    public MockupCaptureStatus Capture { get; init; } = MockupCaptureStatus.Skipped;
    public string? CaptureMessage { get; init; }
    public IReadOnlyList<MockupScreenshot> Screenshots { get; init; } = [];
    public IReadOnlyList<AccessibilityFinding> Accessibility { get; init; } = [];

    public int ContrastFailures => Contrast.Count(c => !c.Passes);
}
