namespace Factory.Contracts.Artifacts;

/// <summary>
/// 02_design.json: the Designer Agent's design spec for a UI item. Every screen has a clickable HTML mockup in
/// <see cref="Directory"/> (relative to .sdlc/runs/&lt;runId&gt;/) that uses only the project's design tokens.
/// A human approves the mockups before development starts; the developer builds against them and QA compares.
/// </summary>
public sealed record DesignArtifact
{
    public string SchemaVersion { get; init; } = ArtifactFiles.SchemaVersion;
    public required string RunId { get; init; }
    public required string ItemId { get; init; }
    public required string Summary { get; init; }

    /// <summary>1 for the first design, +1 each time a human rejects the mockups.</summary>
    public required int Revision { get; init; }

    /// <summary>Folder of this revision's mockups, relative to the run folder, e.g. design/rev-1.</summary>
    public required string Directory { get; init; }

    /// <summary>SHA-256 of the design/tokens.json the mockups were built from, so a later token change is visible.</summary>
    public required string TokensSha256 { get; init; }

    public required IReadOnlyList<DesignScreen> Screens { get; init; }

    /// <summary>Tokens the designer would like added. They are never used in the mockups; a person decides.</summary>
    public IReadOnlyList<DesignTokenRequest> TokenRequests { get; init; } = [];

    public IReadOnlyList<string> OpenQuestions { get; init; } = [];
}

public sealed record DesignScreen
{
    /// <summary>Lower-case slug, e.g. "sales-orders".</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }

    /// <summary>The route the real page will have in the app, e.g. /sales.</summary>
    public required string Route { get; init; }
    public required string Purpose { get; init; }

    /// <summary>The mockup, relative to <see cref="DesignArtifact.Directory"/>: screens/&lt;id&gt;.html.</summary>
    public required string File { get; init; }

    /// <summary>Every state the mockup shows (default, empty, loading, error, validation...).</summary>
    public required IReadOnlyList<DesignState> States { get; init; }
    public IReadOnlyList<DesignField> Fields { get; init; } = [];
    public required string Layout { get; init; }
    public required string Responsive { get; init; }
    public IReadOnlyList<string> Accessibility { get; init; } = [];

    /// <summary>Token names the screen uses, e.g. color.brand.primary.</summary>
    public IReadOnlyList<string> TokensUsed { get; init; } = [];
}

public sealed record DesignState
{
    public required string Name { get; init; }
    public required string Description { get; init; }
}

public sealed record DesignField
{
    public required string Label { get; init; }
    public required DesignControl Control { get; init; }
    public required bool Required { get; init; }
    public string Notes { get; init; } = "";
}

public sealed record DesignTokenRequest
{
    public required string Name { get; init; }
    public required string Value { get; init; }
    public required string Reason { get; init; }
}

/// <summary>The kind of control a design field is.</summary>
public enum DesignControl { Text, Number, Date, Select, Checkbox, Radio, TextArea, Button, Link, Table, Display, Other }
