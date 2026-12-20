using Factory.Contracts.Artifacts;

namespace Factory.Contracts.Validation;

/// <summary>Validates raw agent output against the JSON Schema for its artifact kind.</summary>
public interface IArtifactSchemaValidator
{
    SchemaValidationResult Validate(ArtifactKind kind, string json);

    /// <summary>The raw JSON Schema text, as passed to <c>claude --json-schema</c>.</summary>
    string GetSchemaText(ArtifactKind kind);
}
