using System.Globalization;
using System.Text;
using Factory.Contracts.Intake;
using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace Factory.Orchestrator.Intake;

/// <summary>Result of parsing one Markdown backlog file.</summary>
public sealed record BacklogParseResult(BacklogItem? Item, string? Error, string SourceReference)
{
    public bool Success => Item is not null;
}

/// <summary>
/// Parses Markdown files that start with a YAML frontmatter block:
/// <code>
/// ---
/// id: FEAT-001
/// type: feature
/// priority: high
/// status: pending
/// ---
/// # Title
/// Body...
/// </code>
/// </summary>
public static class MarkdownBacklogParser
{
    public const string SourceName = "markdown";

    private static readonly string[] KnownKeys = ["id", "type", "priority", "status", "title"];

    private static readonly IDeserializer Yaml = new DeserializerBuilder()
        .IgnoreUnmatchedProperties()
        .Build();

    public static BacklogParseResult Parse(string content, string sourceReference, DateTime? lastModifiedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (!TrySplitFrontmatter(content, out var frontmatter, out var body))
        {
            return new(null, "File does not start with a YAML frontmatter block delimited by '---'.", sourceReference);
        }

        Dictionary<string, object?>? raw;
        try
        {
            raw = Yaml.Deserialize<Dictionary<string, object?>>(frontmatter);
        }
        catch (YamlException ex)
        {
            return new(null, $"Invalid YAML frontmatter: {ex.Message}", sourceReference);
        }

        if (raw is null || raw.Count == 0)
        {
            return new(null, "YAML frontmatter is empty.", sourceReference);
        }

        var fields = raw.ToDictionary(
            kvp => kvp.Key.Trim().ToLowerInvariant(),
            kvp => Stringify(kvp.Value),
            StringComparer.OrdinalIgnoreCase);

        var id = fields.GetValueOrDefault("id")?.Trim();
        if (string.IsNullOrWhiteSpace(id))
        {
            return new(null, "Frontmatter is missing the required 'id' field.", sourceReference);
        }

        var type = fields.GetValueOrDefault("type")?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(type))
        {
            return new(null, $"Item '{id}' is missing the required 'type' field.", sourceReference);
        }

        var title = fields.GetValueOrDefault("title")?.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            title = FirstHeading(body) ?? id;
        }

        var metadata = fields
            .Where(kvp => !KnownKeys.Contains(kvp.Key) && kvp.Value is not null)
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value!, StringComparer.OrdinalIgnoreCase);

        var item = new BacklogItem
        {
            Id = id,
            Title = title,
            Type = type,
            Priority = (fields.GetValueOrDefault("priority") ?? "medium").Trim().ToLowerInvariant(),
            Status = BacklogStatus.Normalise(fields.GetValueOrDefault("status")),
            Description = body.Trim(),
            Source = SourceName,
            SourceReference = sourceReference,
            Metadata = metadata,
            LastModifiedUtc = lastModifiedUtc,
        };

        return new(item, null, sourceReference);
    }

    /// <summary>
    /// Returns <paramref name="content"/> with the frontmatter <c>status</c> set to <paramref name="status"/>,
    /// leaving every other line (and the Markdown body) untouched.
    /// </summary>
    public static string WithStatus(string content, string status)
    {
        var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = Normalise(content).Split('\n').ToList();
        var start = lines.FindIndex(l => l.Trim().Length > 0);
        if (start < 0 || lines[start].Trim() != "---")
        {
            throw new FormatException("Content has no YAML frontmatter.");
        }

        var end = lines.FindIndex(start + 1, l => l.Trim() is "---" or "...");
        if (end < 0)
        {
            throw new FormatException("YAML frontmatter is not closed.");
        }

        var replaced = false;
        for (var i = start + 1; i < end; i++)
        {
            if (lines[i].TrimStart().StartsWith("status:", StringComparison.OrdinalIgnoreCase) &&
                !char.IsWhiteSpace(lines[i], 0))
            {
                lines[i] = $"status: {status}";
                replaced = true;
                break;
            }
        }

        if (!replaced)
        {
            lines.Insert(end, $"status: {status}");
        }

        return string.Join(newline, lines);
    }

    internal static bool TrySplitFrontmatter(string content, out string frontmatter, out string body)
    {
        frontmatter = "";
        body = "";
        var lines = Normalise(content).Split('\n');

        var start = Array.FindIndex(lines, l => l.Trim().Length > 0);
        if (start < 0 || lines[start].Trim() != "---")
        {
            return false;
        }

        var end = Array.FindIndex(lines, start + 1, l => l.Trim() is "---" or "...");
        if (end < 0)
        {
            return false;
        }

        frontmatter = string.Join('\n', lines[(start + 1)..end]);
        body = string.Join('\n', lines[(end + 1)..]);
        return true;
    }

    private static string Normalise(string content) =>
        content.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string? FirstHeading(string body)
    {
        foreach (var line in body.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                return trimmed[2..].Trim();
            }
        }

        return null;
    }

    private static string? Stringify(object? value) => value switch
    {
        null => null,
        string s => s,
        IEnumerable<object?> list => string.Join(", ", list.Select(Stringify)),
        IDictionary<object, object?> map => string.Join(", ", map.Select(kvp => $"{kvp.Key}={Stringify(kvp.Value)}")),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    /// <summary>Writes a new backlog file body with safely-quoted YAML frontmatter.</summary>
    public static string Compose(string id, string type, string priority, string title, string description)
    {
        var serializer = new SerializerBuilder().Build();
        var frontmatter = serializer.Serialize(new Dictionary<string, string>
        {
            ["id"] = id,
            ["type"] = type,
            ["priority"] = priority,
            ["status"] = BacklogStatus.Pending,
            ["title"] = title,
        });

        var sb = new StringBuilder();
        sb.Append("---\n").Append(frontmatter.Replace("\r\n", "\n", StringComparison.Ordinal));
        if (!frontmatter.EndsWith('\n'))
        {
            sb.Append('\n');
        }

        sb.Append("---\n\n# ").Append(title.Trim()).Append("\n\n").Append(description.Trim()).Append('\n');
        return sb.ToString();
    }
}
