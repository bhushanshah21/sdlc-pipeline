using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Orchestrator.Agents;

/// <summary>What one line of <c>claude -p --output-format stream-json --verbose</c> means for the run page.</summary>
public sealed record ClaudeStreamLine
{
    /// <summary>The line parsed as a JSON object. Anything else (a warning, a crash message) is kept in the raw output.</summary>
    public bool IsJson { get; init; }

    /// <summary>The final "result" message: the same object <c>--output-format json</c> prints, read by <see cref="ClaudeCliEnvelope"/>.</summary>
    public bool IsResult { get; init; }

    public IReadOnlyList<AgentActivity> Activities { get; init; } = [];

    public string? Model { get; init; }

    public string? SessionId { get; init; }

    /// <summary>The agent's latest to-do list, when this line holds a TodoWrite call.</summary>
    public IReadOnlyList<AgentTodo>? Todos { get; init; }

    /// <summary>The input of a StructuredOutput tool call: the artifact, used if the result line has no structured_output.</summary>
    public string? StructuredOutputJson { get; init; }
}

/// <summary>
/// Turns stream-json lines into short, human summaries ("Edit src/Pages/Sales.razor", "Run: dotnet build").
/// Only tool names and inputs are read; tool results (file contents, command output) are never kept, except the
/// first line of a failed call's error. Paths are shown relative to the agent's working directory.
/// </summary>
public static class ClaudeStreamParser
{
    public const int MaxSummaryChars = 200;

    private static readonly ClaudeStreamLine NotJson = new();
    private static readonly ClaudeStreamLine Ignored = new() { IsJson = true };

    public static ClaudeStreamLine Parse(string line, string? workingDirectory, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return Ignored;
        }

        var trimmed = line.Trim();
        if (trimmed[0] != '{')
        {
            return NotJson;
        }

        JsonObject obj;
        try
        {
            if (JsonNode.Parse(trimmed) is not JsonObject parsed)
            {
                return NotJson;
            }

            obj = parsed;
        }
        catch (JsonException)
        {
            return NotJson;
        }

        var type = Str(obj, "type");
        var subagent = obj["parent_tool_use_id"] is JsonValue parent && parent.GetValueKind() == JsonValueKind.String;
        return type switch
        {
            "result" => new ClaudeStreamLine { IsJson = true, IsResult = true, SessionId = Str(obj, "session_id") },
            "system" when Str(obj, "subtype") == "init" => Init(obj, nowUtc),
            "assistant" => Assistant(obj, workingDirectory, nowUtc, subagent),
            "user" => ToolResults(obj, nowUtc, subagent),
            _ => Ignored,
        };
    }

    private static ClaudeStreamLine Init(JsonObject obj, DateTime now)
    {
        var model = Str(obj, "model");
        return new ClaudeStreamLine
        {
            IsJson = true,
            Model = model,
            SessionId = Str(obj, "session_id"),
            Activities = [new AgentActivity(now, AgentActivityKind.Started, model is null ? "Session started" : $"Session started ({model})")],
        };
    }

    private static ClaudeStreamLine Assistant(JsonObject obj, string? workingDirectory, DateTime now, bool subagent)
    {
        var activities = new List<AgentActivity>();
        IReadOnlyList<AgentTodo>? todos = null;
        string? structured = null;
        foreach (var item in Content(obj))
        {
            switch (Str(item, "type"))
            {
                case "text" when Str(item, "text") is { } text && FirstLine(text) is { Length: > 0 } first:
                    activities.Add(new AgentActivity(now, AgentActivityKind.Message, Prefix(subagent, first)));
                    break;
                case "tool_use":
                    var name = Str(item, "name") ?? "tool";
                    var input = item["input"] as JsonObject ?? [];
                    if (name == "StructuredOutput" && !subagent)
                    {
                        structured = input.ToJsonString();
                    }

                    if (name == "TodoWrite" && !subagent)
                    {
                        todos = Todos(input);
                    }

                    var (summary, file) = Describe(name, input, workingDirectory, todos);
                    activities.Add(new AgentActivity(now, AgentActivityKind.Tool, Prefix(subagent, summary), name, subagent ? null : file));
                    break;
            }
        }

        return new ClaudeStreamLine { IsJson = true, Activities = activities, Todos = todos, StructuredOutputJson = structured };
    }

    private static ClaudeStreamLine ToolResults(JsonObject obj, DateTime now, bool subagent)
    {
        var activities = new List<AgentActivity>();
        foreach (var item in Content(obj))
        {
            if (Str(item, "type") == "tool_result" && item["is_error"]?.GetValueKind() == JsonValueKind.True)
            {
                var detail = FirstLine(ResultText(item["content"]));
                activities.Add(new AgentActivity(now, AgentActivityKind.ToolFailed,
                    Prefix(subagent, detail is { Length: > 0 } ? $"Tool error: {detail}" : "A tool call failed")));
            }
        }

        return new ClaudeStreamLine { IsJson = true, Activities = activities };
    }

    /// <summary>A one-line description of a tool call, and the file it writes, if any.</summary>
    internal static (string Summary, string? WrittenFile) Describe(string tool, JsonObject input, string? workingDirectory,
        IReadOnlyList<AgentTodo>? todos = null)
    {
        string Shown(string key) => Relative(Str(input, key), workingDirectory) ?? "a file";

        var (summary, file) = tool switch
        {
            "Read" => ($"Read {Shown("file_path")}", null),
            "Edit" or "MultiEdit" => ($"Edit {Shown("file_path")}", Relative(Str(input, "file_path"), workingDirectory)),
            "Write" => ($"Write {Shown("file_path")}", Relative(Str(input, "file_path"), workingDirectory)),
            "NotebookEdit" => ($"Edit {Shown("notebook_path")}", Relative(Str(input, "notebook_path"), workingDirectory)),
            "Bash" or "PowerShell" => ($"Run: {FirstLine(Str(input, "command")) ?? "a command"}", null),
            "Glob" => ($"Find files {Str(input, "pattern")}".TrimEnd(), null),
            "Grep" => ($"Search for \"{Str(input, "pattern")}\"{(Str(input, "path") is { } p ? $" in {Relative(p, workingDirectory)}" : "")}", null),
            "LS" => ($"List {Shown("path")}", null),
            "Task" or "Agent" => ($"Start a subagent: {FirstLine(Str(input, "description") ?? Str(input, "prompt")) ?? "task"}", null),
            "TodoWrite" => (todos is null ? "Update the to-do list" :
                $"Update the to-do list ({todos.Count(t => t.IsDone)} of {todos.Count} done)", null),
            "WebFetch" => ($"Fetch {Host(Str(input, "url"))}", null),
            "WebSearch" => ($"Search the web: {Str(input, "query")}", null),
            "StructuredOutput" => ("Return the result", null),
            _ => ($"Use {tool}", (string?)null),
        };
        return (Clip(summary), file);
    }

    /// <summary>A path relative to the working directory, '/' separated. Paths outside it are returned as given.</summary>
    internal static string? Relative(string? path, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var result = path;
        if (!string.IsNullOrWhiteSpace(workingDirectory) && System.IO.Path.IsPathFullyQualified(path))
        {
            var relative = System.IO.Path.GetRelativePath(workingDirectory, path);
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !System.IO.Path.IsPathFullyQualified(relative))
            {
                result = relative;
            }
        }

        return result.Replace('\\', '/');
    }

    private static IReadOnlyList<AgentTodo> Todos(JsonObject input) =>
        input["todos"] is JsonArray items
            ? items.OfType<JsonObject>()
                .Select(t => new AgentTodo(Clip(FirstLine(Str(t, "content")) ?? ""), Str(t, "status") ?? "pending"))
                .Where(t => t.Content.Length > 0)
                .Take(50)
                .ToList()
            : [];

    private static IEnumerable<JsonObject> Content(JsonObject obj) =>
        obj["message"]?["content"] is JsonArray content ? content.OfType<JsonObject>() : [];

    private static string? ResultText(JsonNode? content) => content switch
    {
        JsonValue value when value.GetValueKind() == JsonValueKind.String => (string?)value,
        JsonArray parts => parts.OfType<JsonObject>().Select(p => Str(p, "text")).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)),
        _ => null,
    };

    private static string Host(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "a web page";

    private static string Prefix(bool subagent, string text) => Clip(subagent ? $"(subagent) {text}" : text);

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var line = text.Trim().Split('\n', 2)[0].Trim();
        return line.Length == 0 ? null : line;
    }

    private static string Clip(string text) =>
        text.Length <= MaxSummaryChars ? text : string.Concat(text.AsSpan(0, MaxSummaryChars - 1), "…");

    private static string? Str(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? (string?)value : null;
}
