using System.Reflection;

namespace Factory.Orchestrator.Projects;

/// <summary>The factory's own version, from the assembly (set by &lt;Version&gt; in Directory.Build.props).</summary>
public static class FactoryVersion
{
    private static readonly string Informational =
        typeof(FactoryVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(FactoryVersion).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    /// <summary>Semantic version without build metadata, e.g. "0.4.0". Written to .factory/manifest.json.</summary>
    public static string Current { get; } = Informational.Split('+')[0];

    /// <summary>Version with build metadata when the SDK adds it (e.g. the source commit), e.g. "0.4.0+3f2c1ab". Recorded per run.</summary>
    public static string Build { get; } = Informational.Contains('+', StringComparison.Ordinal)
        ? $"{Current}+{Informational.Split('+')[1][..Math.Min(12, Informational.Split('+')[1].Length)]}"
        : Current;
}
