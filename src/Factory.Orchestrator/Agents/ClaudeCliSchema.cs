using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Orchestrator.Agents;

/// <summary>
/// Turns one of our JSON Schemas (.sdlc/schemas, draft 2020-12) into the text passed to
/// <c>claude --json-schema</c>.
/// <para>
/// The Claude Code CLI compiles that schema with a draft-07 validator that has no 2020-12 meta-schema
/// registered, so a schema that declares <c>"$schema": "https://json-schema.org/draft/2020-12/schema"</c>
/// is rejected before the agent starts ("no schema with key or ref ..."). Our schemas only use keywords
/// that draft-07 understands the same way (<c>$defs</c>/<c>$ref</c>, <c>const</c>, <c>enum</c>, <c>format</c>,
/// <c>pattern</c> ...), so the CLI copy drops every <c>$schema</c> declaration and is otherwise identical.
/// The orchestrator still validates the agent's output against the full 2020-12 schema.
/// </para>
/// <para>
/// Keywords that only exist from draft 2019-09 onwards would be silently ignored or rejected by the CLI,
/// so they are refused here with a clear error instead. The result is minified, which keeps the command
/// line short (Windows caps a whole command line at 32,767 characters).
/// </para>
/// </summary>
public static class ClaudeCliSchema
{
    /// <summary>Longest schema text we pass on the command line; leaves room for the other arguments on Windows.</summary>
    public const int MaxLength = 16_000;

    /// <summary>Keywords added after draft-07 that the CLI's validator does not apply.</summary>
    public static IReadOnlySet<string> UnsupportedKeywords { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "prefixItems", "unevaluatedProperties", "unevaluatedItems", "dependentRequired", "dependentSchemas",
        "minContains", "maxContains", "$dynamicRef", "$dynamicAnchor", "$recursiveRef", "$recursiveAnchor",
        "$anchor", "$vocabulary",
    };

    /// <summary>Keywords whose value is a map from names to sub-schemas (the names are not keywords).</summary>
    private static readonly HashSet<string> SchemaMapKeywords = new(StringComparer.Ordinal)
    {
        "properties", "patternProperties", "$defs", "definitions", "dependencies", "dependentSchemas",
    };

    /// <summary>Returns the minified CLI copy of <paramref name="schemaText"/>.</summary>
    /// <exception cref="InvalidOperationException">The schema is not a JSON object, uses a keyword the CLI cannot apply, or is too long.</exception>
    public static string ToCliSchema(string schemaText)
    {
        ArgumentNullException.ThrowIfNull(schemaText);

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(schemaText);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"The JSON Schema is not valid JSON: {ex.Message}", ex);
        }

        if (root is not JsonObject schema)
        {
            throw new InvalidOperationException("The JSON Schema must be a JSON object.");
        }

        var unsupported = new SortedSet<string>(StringComparer.Ordinal);
        Rewrite(schema, "#", unsupported);
        if (unsupported.Count > 0)
        {
            throw new InvalidOperationException(
                "The JSON Schema uses keywords the Claude CLI does not support (it validates with draft-07): " +
                string.Join(", ", unsupported) + ".");
        }

        var text = schema.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        if (text.Length > MaxLength)
        {
            throw new InvalidOperationException(
                $"The JSON Schema is {text.Length} characters once minified; the limit for the command line is {MaxLength}.");
        }

        return text;
    }

    private static void Rewrite(JsonObject schema, string path, ISet<string> unsupported)
    {
        schema.Remove("$schema");

        foreach (var (key, value) in schema.ToList())
        {
            if (UnsupportedKeywords.Contains(key))
            {
                unsupported.Add($"{key} at {path}");
            }

            switch (value)
            {
                case JsonObject map when SchemaMapKeywords.Contains(key):
                    foreach (var (name, child) in map)
                    {
                        if (child is JsonObject childSchema)
                        {
                            Rewrite(childSchema, $"{path}/{key}/{name}", unsupported);
                        }
                    }

                    break;
                case JsonObject child when !IsDataKeyword(key):
                    Rewrite(child, $"{path}/{key}", unsupported);
                    break;
                case JsonArray array when !IsDataKeyword(key):
                    for (var i = 0; i < array.Count; i++)
                    {
                        if (array[i] is JsonObject item)
                        {
                            Rewrite(item, $"{path}/{key}/{i}", unsupported);
                        }
                    }

                    break;
            }
        }
    }

    /// <summary>Keywords whose value is instance data, not a schema, and must be left untouched.</summary>
    private static bool IsDataKeyword(string key) =>
        key is "const" or "enum" or "default" or "examples" or "required";
}
