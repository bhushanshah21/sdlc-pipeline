using Factory.Contracts.Artifacts;
using Factory.Contracts.Intake;

namespace Factory.Orchestrator.Memory;

/// <summary>The text pre-flight recall embeds before each stage.</summary>
public static class MemoryQueries
{
    private const int MaxChars = 4000;

    /// <summary>Before Intake all we have is the raw backlog item.</summary>
    public static string ForIntake(BacklogItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Clip(MemoryText.Join(item.Title, item.Type, item.Description));
    }

    /// <summary>Before Planning the intake agent's normalised summary, criteria and layers make a sharper query.</summary>
    public static string ForPlanning(IntakeArtifact intake)
    {
        ArgumentNullException.ThrowIfNull(intake);
        return Clip(MemoryText.Join(
            intake.Title,
            intake.ItemType.ToString(),
            intake.Summary,
            string.Join(". ", intake.AcceptanceCriteria),
            string.Join(", ", intake.AffectedLayers.Select(MemoryText.Layer))));
    }

    private static string Clip(string text) => text.Length <= MaxChars ? text : text[..MaxChars];
}
