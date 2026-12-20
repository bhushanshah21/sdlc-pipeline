using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Orchestrator.Agents;

/// <summary>
/// Reads the JSON that <c>claude -p --output-format json</c> prints: one result object with
/// <c>structured_output</c> (when --json-schema is used), <c>result</c>, <c>is_error</c>,
/// <c>usage</c>, <c>total_cost_usd</c>, <c>duration_ms</c> and <c>session_id</c>.
/// Also accepts a stream-json style array, taking the last "result" message.
/// </summary>
public sealed record ClaudeCliEnvelope(
    bool IsError,
    string? StructuredJson,
    string? ResultText,
    AgentUsage Usage,
    long? DurationMs,
    string? SessionId,
    string? Subtype)
{
    public static bool TryParse(string stdout, out ClaudeCliEnvelope? envelope, out string? error)
    {
        envelope = null;
        error = null;
        if (string.IsNullOrWhiteSpace(stdout))
        {
            error = "The CLI printed nothing on stdout.";
            return false;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(stdout.Trim());
        }
        catch (JsonException ex)
        {
            // Some CLI versions print one JSON object per line; try the last parsable line.
            root = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Reverse()
                .Select(TryParseNode)
                .FirstOrDefault(n => n is JsonObject o && (string?)o["type"] == "result");
            if (root is null)
            {
                error = $"CLI output is not JSON: {ex.Message}";
                return false;
            }
        }

        if (root is JsonArray array)
        {
            root = array.LastOrDefault(n => n is JsonObject o && (string?)o["type"] == "result") ?? array.LastOrDefault();
        }

        if (root is not JsonObject obj)
        {
            error = "CLI output was JSON but not an object.";
            return false;
        }

        var usage = obj["usage"] as JsonObject;
        envelope = new ClaudeCliEnvelope(
            IsError: obj["is_error"]?.GetValueKind() == JsonValueKind.True,
            StructuredJson: obj["structured_output"] is JsonObject structured ? structured.ToJsonString() : null,
            ResultText: obj["result"]?.GetValueKind() == JsonValueKind.String ? (string?)obj["result"] : null,
            Usage: new AgentUsage(
                ReadLong(usage, "input_tokens"),
                ReadLong(usage, "output_tokens"),
                ReadLong(usage, "cache_read_input_tokens"),
                ReadLong(usage, "cache_creation_input_tokens"),
                ReadDecimal(obj, "total_cost_usd")),
            DurationMs: obj["duration_ms"] is JsonValue ? ReadLong(obj, "duration_ms") : null,
            SessionId: obj["session_id"]?.GetValueKind() == JsonValueKind.String ? (string?)obj["session_id"] : null,
            Subtype: obj["subtype"]?.GetValueKind() == JsonValueKind.String ? (string?)obj["subtype"] : null);
        return true;
    }

    /// <summary>The artifact JSON: structured output when present, otherwise JSON found in the result text.</summary>
    public string? ExtractArtifactJson()
    {
        if (StructuredJson is not null)
        {
            return StructuredJson;
        }

        if (string.IsNullOrWhiteSpace(ResultText))
        {
            return null;
        }

        var text = ResultText.Trim();
        var fence = text.IndexOf("```", StringComparison.Ordinal);
        if (fence >= 0)
        {
            var start = text.IndexOf('\n', fence);
            var end = text.LastIndexOf("```", StringComparison.Ordinal);
            if (start > 0 && end > start)
            {
                text = text[(start + 1)..end].Trim();
            }
        }

        var first = text.IndexOf('{', StringComparison.Ordinal);
        var last = text.LastIndexOf('}');
        if (first < 0 || last <= first)
        {
            return null;
        }

        var candidate = text[first..(last + 1)];
        return TryParseNode(candidate) is JsonObject ? candidate : null;
    }

    private static JsonNode? TryParseNode(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static long ReadLong(JsonObject? obj, string name) =>
        obj?[name] is JsonValue value && value.TryGetValue<long>(out var result) ? result
        : obj?[name] is JsonValue d && d.TryGetValue<double>(out var dbl) ? (long)dbl
        : 0;

    private static decimal? ReadDecimal(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<decimal>(out var result) ? result
        : obj[name] is JsonValue d && d.TryGetValue<double>(out var dbl) ? decimal.Parse(dbl.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
        : null;
}
