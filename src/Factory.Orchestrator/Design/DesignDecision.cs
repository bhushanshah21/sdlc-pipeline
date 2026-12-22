using Factory.Contracts.Artifacts;
using Factory.Contracts.Intake;
using Factory.Orchestrator.Configuration;

namespace Factory.Orchestrator.Design;

/// <summary>Whether a run goes through Designing after its plan is approved, and why (logged on the run).</summary>
public sealed record DesignDecision(bool Required, string Reason)
{
    /// <summary>Backlog frontmatter keys that mark an item as UI work.</summary>
    public static readonly IReadOnlyList<string> Keys = ["ui", "design"];

    /// <summary>
    /// An item is UI work when its backlog frontmatter says <c>ui: true</c> (or <c>design: true</c>); <c>ui: false</c> always
    /// skips the stage. With Factory:Design:AutoDetectUiWork on, an unmarked item whose approved plan changes the Blazor
    /// layer counts too. Factory:Design:Enabled = false turns the stage off everywhere.
    /// </summary>
    public static DesignDecision For(BacklogItem? item, PlanArtifact? plan, DesignOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
        {
            return new(false, "The Design stage is turned off (Factory:Design:Enabled).");
        }

        foreach (var key in Keys)
        {
            if (item?.Metadata.TryGetValue(key, out var raw) == true)
            {
                switch (raw.Trim().ToLowerInvariant())
                {
                    case "true" or "yes" or "required" or "on" or "1":
                        return new(true, $"The backlog item is marked as UI work ({key}: {raw.Trim()}).");
                    case "false" or "no" or "skip" or "off" or "0":
                        return new(false, $"The backlog item skips design ({key}: {raw.Trim()}).");
                }
            }
        }

        if (options.AutoDetectUiWork && plan is not null
            && (plan.ImpactedComponents.Any(c => c.Layer == StackLayer.Blazor && c.ChangeType != ChangeType.Delete)
                || plan.Tasks.Any(t => t.Layer == StackLayer.Blazor)))
        {
            return new(true, "The approved plan changes the Blazor layer (Factory:Design:AutoDetectUiWork).");
        }

        return new(false, "The item is not marked as UI work (add 'ui: true' to its backlog frontmatter to design it first).");
    }
}
