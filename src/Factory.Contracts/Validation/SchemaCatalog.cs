using System.Collections.Concurrent;
using System.Reflection;
using Factory.Contracts.Artifacts;

namespace Factory.Contracts.Validation;

/// <summary>Loads the JSON Schemas embedded from .sdlc/schemas/ at build time.</summary>
public static class SchemaCatalog
{
    private static readonly ConcurrentDictionary<ArtifactKind, string> Cache = new();

    public static string GetSchemaText(ArtifactKind kind) => Cache.GetOrAdd(kind, static k =>
    {
        var resourceName = $"Factory.Contracts.Schemas.{k.SchemaFileName()}";
        var assembly = typeof(SchemaCatalog).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException(
                $"Embedded schema '{resourceName}' was not found. Available: " +
                string.Join(", ", assembly.GetManifestResourceNames()));
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static IReadOnlyList<ArtifactKind> AllKinds { get; } = Enum.GetValues<ArtifactKind>();

    internal static Assembly Assembly => typeof(SchemaCatalog).Assembly;
}
