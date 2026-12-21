namespace Factory.Orchestrator.Memory;

/// <summary>The one rule for "this looks like work we already did".</summary>
public static class DuplicateDetector
{
    public const double DefaultThreshold = 0.85;

    /// <summary>True when <paramref name="score"/> is strictly greater than <paramref name="threshold"/> (0.85 itself is not a duplicate).</summary>
    public static bool IsPotentialDuplicate(double score, double threshold = DefaultThreshold) =>
        !double.IsNaN(score) && score > threshold;
}
