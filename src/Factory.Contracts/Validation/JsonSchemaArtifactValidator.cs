using System.Collections.Concurrent;
using System.Text.Json;
using Factory.Contracts.Artifacts;
using Json.Schema;

namespace Factory.Contracts.Validation;

/// <summary>
/// Validates agent output against the draft 2020-12 schemas in .sdlc/schemas/ using JsonSchema.Net.
/// Thread-safe; compiled schemas are cached for the lifetime of the instance.
/// </summary>
public sealed class JsonSchemaArtifactValidator : IArtifactSchemaValidator
{
    private readonly ConcurrentDictionary<ArtifactKind, JsonSchema> _schemas = new();
    private readonly Func<ArtifactKind, string> _schemaSource;

    private static readonly EvaluationOptions Evaluation = new()
    {
        OutputFormat = OutputFormat.List,
        RequireFormatValidation = true,
    };

    /// <summary>Uses the schemas embedded in Factory.Contracts.</summary>
    public JsonSchemaArtifactValidator()
        : this(SchemaCatalog.GetSchemaText)
    {
    }

    /// <summary>Uses a custom schema source, e.g. files on disk.</summary>
    public JsonSchemaArtifactValidator(Func<ArtifactKind, string> schemaSource)
    {
        _schemaSource = schemaSource;
    }

    public string GetSchemaText(ArtifactKind kind) => _schemaSource(kind);

    public SchemaValidationResult Validate(ArtifactKind kind, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return SchemaValidationResult.Invalid("Output was empty; expected a JSON object.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return SchemaValidationResult.Invalid($"Output is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            var schema = _schemas.GetOrAdd(kind, Build);
            var results = schema.Evaluate(document.RootElement, Evaluation);
            if (results.IsValid)
            {
                return SchemaValidationResult.Valid;
            }

            var errors = Flatten(results)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            return new SchemaValidationResult(false, errors.Length > 0 ? errors : ["Output does not match the schema."]);
        }
    }

    private JsonSchema Build(ArtifactKind kind)
    {
        // A private registry per validator keeps schema $id registration isolated (important in tests).
        var options = new BuildOptions { SchemaRegistry = new SchemaRegistry() };
        return JsonSchema.FromText(_schemaSource(kind), options);
    }

    private static IEnumerable<string> Flatten(EvaluationResults results)
    {
        if (results.Errors is { Count: > 0 } errors)
        {
            foreach (var (keyword, message) in errors)
            {
                var location = results.InstanceLocation.ToString();
                yield return $"{(string.IsNullOrEmpty(location) ? "/" : location)}: [{keyword}] {message}";
            }
        }

        if (results.Details is { Count: > 0 } details)
        {
            foreach (var detail in details)
            {
                foreach (var message in Flatten(detail))
                {
                    yield return message;
                }
            }
        }
    }
}
