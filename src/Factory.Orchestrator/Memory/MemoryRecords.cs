using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Contracts.Artifacts;

namespace Factory.Orchestrator.Memory;

/// <summary>The two Qdrant collections.</summary>
public enum MemoryCollection
{
    /// <summary>factory_completed_runs: approved plans, modified files, architecture patterns, stack tags.</summary>
    CompletedRuns,

    /// <summary>factory_lessons_learned: human rejection notes, recurring OWASP/ADA/SQL rework causes and their resolutions.</summary>
    LessonsLearned,
}

/// <summary>Payload of one point in factory_completed_runs. The point id is the run id.</summary>
public sealed record CompletedRunMemory
{
    public required string RunId { get; init; }

    /// <summary>Key of the project the run belongs to; recall only returns runs of the same project. Null for older points.</summary>
    public string? ProjectKey { get; init; }

    public required string ItemId { get; init; }
    public required string Title { get; init; }
    public required string Summary { get; init; }

    /// <summary>The original request (backlog title and description). Embedded as the <see cref="MemoryVectors.Request"/> vector.</summary>
    public string RequestText { get; init; } = "";

    public string Rationale { get; init; } = "";
    public string PlanSummary { get; init; } = "";
    public IReadOnlyList<string> ModifiedFiles { get; init; } = [];
    public IReadOnlyList<string> ArchitecturePatterns { get; init; } = [];
    public IReadOnlyList<StackLayer> StackTags { get; init; } = [];
    public int ReviewCycles { get; init; }
    public string ApprovedBy { get; init; } = "";
    public required DateTime CompletedUtc { get; init; }
    public required string EmbeddingModel { get; init; }

    /// <summary>The text embedded as the <see cref="MemoryVectors.Content"/> vector: what was built, why and how.</summary>
    public string EmbeddedText() => MemoryText.Join(
        Title, Summary, Rationale,
        string.Join(", ", ArchitecturePatterns),
        string.Join(", ", StackTags.Select(MemoryText.Layer)),
        string.Join(" ", ModifiedFiles));
}

/// <summary>Payload of one point in factory_lessons_learned.</summary>
public sealed record LessonMemory
{
    public required string LessonId { get; init; }
    public required string RunId { get; init; }

    /// <summary>Key of the project the lesson was learned in. Lessons in Memory:SharedLessonCategories are also recalled by other projects.</summary>
    public string? ProjectKey { get; init; }

    public required string ItemId { get; init; }

    /// <summary>Approved: the fix was verified by a human approving the PR. Rejected: the human's note on a rejected PR.</summary>
    public required CurationOutcome Outcome { get; init; }

    public required LessonCategory Category { get; init; }
    public required string Title { get; init; }
    public required string Problem { get; init; }
    public required string Resolution { get; init; }
    public bool Recurring { get; init; }
    public IReadOnlyList<string> RuleIds { get; init; } = [];
    public IReadOnlyList<StackLayer> StackTags { get; init; } = [];
    public required DateTime RecordedUtc { get; init; }
    public required string EmbeddingModel { get; init; }

    public string EmbeddedText() => MemoryText.Join(
        Category.ToString(), Title, Problem, Resolution, string.Join(" ", RuleIds), string.Join(", ", StackTags.Select(MemoryText.Layer)));
}

/// <summary>Named vectors of a point (Qdrant named vectors).</summary>
public static class MemoryVectors
{
    /// <summary>What was asked: the ticket text. Completed runs only; used for pre-flight recall and duplicate detection.</summary>
    public const string Request = "request";

    /// <summary>What was built or learned. Every point; used for search in the dashboard and for lessons.</summary>
    public const string Content = "content";
}

/// <summary>A point with its named vectors and JSON payload, ready to upsert.</summary>
public sealed record MemoryPoint(Guid Id, IReadOnlyDictionary<string, float[]> Vectors, JsonObject Payload)
{
    /// <summary>A point with only a <see cref="MemoryVectors.Content"/> vector (lessons).</summary>
    public MemoryPoint(Guid id, float[] content, JsonObject payload)
        : this(id, new Dictionary<string, float[]> { [MemoryVectors.Content] = content }, payload)
    {
    }
}

/// <summary>A search or list result. Score is cosine similarity (1 when listing without a query).</summary>
public sealed record MemoryHit(Guid Id, double Score, JsonObject Payload);

public sealed record ScoredMemory<T>(T Memory, double Score);

public sealed record MemoryStoreHealth(bool Reachable, string Description, string? Error = null);

public sealed class MemoryStoreException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Payload (de)serialisation: the same camelCase + string-enum convention as the artifacts.</summary>
public static class MemoryPayload
{
    public static JsonObject From<T>(T memory) =>
        JsonSerializer.SerializeToNode(memory, FactoryJson.Compact)!.AsObject();

    public static T To<T>(JsonObject payload) =>
        payload.Deserialize<T>(FactoryJson.Compact) ?? throw new JsonException($"Memory payload deserialised to null for {typeof(T).Name}.");

    /// <summary>Hits whose payload cannot be read (e.g. written by another tool) are skipped, not fatal.</summary>
    public static IReadOnlyList<ScoredMemory<T>> Read<T>(IEnumerable<MemoryHit> hits)
    {
        var list = new List<ScoredMemory<T>>();
        foreach (var hit in hits)
        {
            try
            {
                list.Add(new ScoredMemory<T>(To<T>(hit.Payload), hit.Score));
            }
            catch (JsonException)
            {
                // Skip foreign or older payloads.
            }
        }

        return list;
    }
}

/// <summary>Stable point ids: Qdrant ids must be UUIDs or integers.</summary>
public static class MemoryIds
{
    /// <summary>A deterministic UUID (version 8, RFC 9562) from a name, so retried curations overwrite instead of duplicating.</summary>
    public static Guid FromName(string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(name));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80); // version 8
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC variant
        return new Guid(bytes, bigEndian: true);
    }

    public static Guid ForLesson(Guid curationId, int index) => FromName($"lesson/{curationId:D}/{index}");
}

internal static class MemoryText
{
    public static string Join(params string?[] parts) =>
        string.Join(". ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim().TrimEnd('.')));

    public static string Layer(StackLayer layer) => layer switch
    {
        StackLayer.Sql => "SQL",
        StackLayer.Ssrs => "SSRS",
        StackLayer.PowerBi => "PowerBI",
        _ => layer.ToString(),
    };
}
