using System.Collections.Concurrent;
using Factory.Contracts.Workflow;

namespace Factory.Orchestrator.Agents;

public enum AgentActivityKind
{
    /// <summary>The CLI session started (system/init line).</summary>
    Started,

    /// <summary>The agent called a tool: read a file, edited one, ran a command...</summary>
    Tool,

    /// <summary>The agent wrote a short message between tool calls.</summary>
    Message,

    /// <summary>A tool call came back with an error.</summary>
    ToolFailed,

    /// <summary>The factory re-prompted the agent (schema retry).</summary>
    Retry,

    /// <summary>The agent finished, successfully or not.</summary>
    Finished,
}

/// <summary>One step an agent took, summarised for people (never a tool's output or a file's content).</summary>
public sealed record AgentActivity(DateTime AtUtc, AgentActivityKind Kind, string Summary, string? Tool = null, string? FilePath = null);

/// <summary>One item of the agent's own to-do list (its TodoWrite tool), the best measure of how far along it is.</summary>
public sealed record AgentTodo(string Content, string Status)
{
    public bool IsDone => string.Equals(Status, "completed", StringComparison.OrdinalIgnoreCase);

    public bool IsInProgress => string.Equals(Status, "in_progress", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the runner knows when an agent starts. The baseline commit lets the dashboard ask git what changed since.</summary>
public sealed record AgentProgressStart(
    Guid RunId,
    string AgentName,
    WorkflowStage Stage,
    int Attempt,
    string? WorkingDirectory = null,
    string? BaselineCommit = null,
    IReadOnlyCollection<string>? DirtyAtStart = null);

/// <summary>A copy of one agent session's progress, safe to read from the dashboard while the agent keeps going.</summary>
public sealed record AgentProgressSnapshot
{
    public required Guid SessionKey { get; init; }
    public required Guid RunId { get; init; }
    public required string AgentName { get; init; }
    public required WorkflowStage Stage { get; init; }
    public required int Attempt { get; init; }
    public required DateTime StartedUtc { get; init; }
    public required DateTime LastActivityUtc { get; init; }
    public DateTime? FinishedUtc { get; init; }
    public bool? Succeeded { get; init; }
    public int ToolCalls { get; init; }
    public int TotalActivities { get; init; }
    public string? Model { get; init; }
    public string? SessionId { get; init; }

    /// <summary>The newest steps, oldest first (at most <see cref="InMemoryAgentProgressStore.MaxActivitiesPerSession"/>).</summary>
    public IReadOnlyList<AgentActivity> Recent { get; init; } = [];

    /// <summary>Files the agent wrote or edited with its own tools, relative to the working directory, '/' separated.</summary>
    public IReadOnlyList<string> FilesEdited { get; init; } = [];

    public IReadOnlyList<AgentTodo> Todos { get; init; } = [];
    public string? WorkingDirectory { get; init; }
    public string? BaselineCommit { get; init; }
    public IReadOnlyCollection<string> DirtyAtStart { get; init; } = [];

    public bool IsActive => FinishedUtc is null;
}

/// <summary>Receives one agent session's steps. Disposing without <see cref="Complete"/> marks the session as ended without a result.</summary>
public interface IAgentProgressSession : IDisposable
{
    void Report(AgentActivity activity);

    void SetSession(string? model, string? sessionId);

    void SetTodos(IReadOnlyList<AgentTodo> todos);

    void Complete(bool succeeded, string summary);
}

/// <summary>Live progress of the agents a run is using right now (and the last few that finished), for the run page.</summary>
public interface IAgentProgressStore
{
    /// <summary>Raised with the run id after every step. Handlers run on the agent's output thread: keep them short.</summary>
    event EventHandler<Guid>? ProgressChanged;

    IAgentProgressSession Begin(AgentProgressStart start);

    /// <summary>The run's sessions, active ones first, then the newest finished ones.</summary>
    IReadOnlyList<AgentProgressSnapshot> ForRun(Guid runId);
}

/// <summary>
/// Keeps progress in memory: the dashboard hosts the orchestrator in the same process, so nothing needs storing. Bounded:
/// <see cref="MaxActivitiesPerSession"/> steps per agent, <see cref="MaxSessionsPerRun"/> agents per run and
/// <see cref="MaxRuns"/> runs. A dashboard restart clears it; the step log and the CLI's own session transcript stay.
/// </summary>
public sealed class InMemoryAgentProgressStore(TimeProvider? time = null) : IAgentProgressStore
{
    public const int MaxActivitiesPerSession = 200;
    public const int MaxSessionsPerRun = 12;
    public const int MaxRuns = 100;
    public const int MaxFilesPerSession = 500;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, RunProgress> _runs = new();

    public event EventHandler<Guid>? ProgressChanged;

    public IAgentProgressSession Begin(AgentProgressStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        var now = _time.GetUtcNow().UtcDateTime;
        var session = new Session(this, start, now);
        var run = _runs.GetOrAdd(start.RunId, _ => new RunProgress());
        run.Add(session);
        Evict();
        Changed(start.RunId);
        return session;
    }

    public IReadOnlyList<AgentProgressSnapshot> ForRun(Guid runId) =>
        _runs.TryGetValue(runId, out var run) ? run.Snapshots() : [];

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private void Evict()
    {
        if (_runs.Count <= MaxRuns)
        {
            return;
        }

        foreach (var (id, _) in _runs.OrderBy(r => r.Value.LastActivityUtc).Take(_runs.Count - MaxRuns).ToList())
        {
            if (_runs.TryGetValue(id, out var run) && !run.HasActive)
            {
                _runs.TryRemove(id, out _);
            }
        }
    }

    private void Changed(Guid runId)
    {
        var handlers = ProgressChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<Guid>>())
        {
            try
            {
                handler(this, runId);
            }
#pragma warning disable CA1031 // A dashboard tab that throws must never stop the agent's output from being read.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }
    }

    private sealed class RunProgress
    {
        private readonly List<Session> _sessions = [];

        public DateTime LastActivityUtc
        {
            get
            {
                lock (_sessions)
                {
                    return _sessions.Count == 0 ? DateTime.MinValue : _sessions.Max(s => s.LastActivityUtc);
                }
            }
        }

        public bool HasActive
        {
            get
            {
                lock (_sessions)
                {
                    return _sessions.Exists(s => s.IsActive);
                }
            }
        }

        public void Add(Session session)
        {
            lock (_sessions)
            {
                _sessions.Add(session);
                while (_sessions.Count > MaxSessionsPerRun && _sessions.FindIndex(s => !s.IsActive) is var oldest and >= 0)
                {
                    _sessions.RemoveAt(oldest);
                }
            }
        }

        public IReadOnlyList<AgentProgressSnapshot> Snapshots()
        {
            List<Session> copy;
            lock (_sessions)
            {
                copy = [.. _sessions];
            }

            return copy.Select(s => s.Snapshot())
                .OrderByDescending(s => s.IsActive)
                .ThenByDescending(s => s.IsActive ? s.StartedUtc : s.FinishedUtc ?? s.LastActivityUtc)
                .ToList();
        }
    }

    private sealed class Session(InMemoryAgentProgressStore store, AgentProgressStart start, DateTime startedUtc) : IAgentProgressSession
    {
        private readonly Lock _gate = new();
        private readonly Queue<AgentActivity> _recent = new();
        private readonly List<string> _files = [];
        private readonly HashSet<string> _fileSet = new(StringComparer.Ordinal);
        private readonly Guid _key = Guid.NewGuid();
        private IReadOnlyList<AgentTodo> _todos = [];
        private readonly DateTime _started = startedUtc;
        private DateTime _last = startedUtc;
        private DateTime? _finished;
        private bool? _succeeded;
        private int _toolCalls;
        private int _total;
        private string? _model;
        private string? _sessionId;

        public DateTime LastActivityUtc
        {
            get
            {
                lock (_gate)
                {
                    return _last;
                }
            }
        }

        public bool IsActive
        {
            get
            {
                lock (_gate)
                {
                    return _finished is null;
                }
            }
        }

        public void Report(AgentActivity activity)
        {
            ArgumentNullException.ThrowIfNull(activity);
            lock (_gate)
            {
                if (_finished is not null)
                {
                    return;
                }

                Append(activity);
                if (activity.Kind == AgentActivityKind.Tool)
                {
                    _toolCalls++;
                }

                if (activity.FilePath is { Length: > 0 } file && _fileSet.Count < MaxFilesPerSession && _fileSet.Add(file))
                {
                    _files.Add(file);
                }
            }

            store.Changed(start.RunId);
        }

        public void SetSession(string? model, string? sessionId)
        {
            lock (_gate)
            {
                _model = model ?? _model;
                _sessionId = sessionId ?? _sessionId;
            }
        }

        public void SetTodos(IReadOnlyList<AgentTodo> todos)
        {
            ArgumentNullException.ThrowIfNull(todos);
            lock (_gate)
            {
                _todos = [.. todos];
            }
        }

        public void Complete(bool succeeded, string summary)
        {
            lock (_gate)
            {
                if (_finished is not null)
                {
                    return;
                }

                var now = store.Now;
                Append(new AgentActivity(now, AgentActivityKind.Finished, summary));
                _finished = now;
                _succeeded = succeeded;
            }

            store.Changed(start.RunId);
        }

        public void Dispose() => Complete(false, "Stopped without a result.");

        public AgentProgressSnapshot Snapshot()
        {
            lock (_gate)
            {
                return new AgentProgressSnapshot
                {
                    SessionKey = _key,
                    RunId = start.RunId,
                    AgentName = start.AgentName,
                    Stage = start.Stage,
                    Attempt = start.Attempt,
                    StartedUtc = _started,
                    LastActivityUtc = _last,
                    FinishedUtc = _finished,
                    Succeeded = _succeeded,
                    ToolCalls = _toolCalls,
                    TotalActivities = _total,
                    Model = _model,
                    SessionId = _sessionId,
                    Recent = [.. _recent],
                    FilesEdited = [.. _files],
                    Todos = _todos,
                    WorkingDirectory = start.WorkingDirectory,
                    BaselineCommit = start.BaselineCommit,
                    DirtyAtStart = start.DirtyAtStart ?? [],
                };
            }
        }

        private void Append(AgentActivity activity)
        {
            _recent.Enqueue(activity);
            while (_recent.Count > MaxActivitiesPerSession)
            {
                _recent.Dequeue();
            }

            _total++;
            _last = activity.AtUtc > _last ? activity.AtUtc : _last;
        }
    }
}

/// <summary>Used when no store is registered (tests, tools): progress goes nowhere.</summary>
public sealed class NullAgentProgressStore : IAgentProgressStore
{
    public static NullAgentProgressStore Instance { get; } = new();

    public event EventHandler<Guid>? ProgressChanged
    {
        add { }
        remove { }
    }

    public IAgentProgressSession Begin(AgentProgressStart start) => NullSession.Instance;

    public IReadOnlyList<AgentProgressSnapshot> ForRun(Guid runId) => [];

    private sealed class NullSession : IAgentProgressSession
    {
        public static NullSession Instance { get; } = new();

        public void Report(AgentActivity activity)
        {
        }

        public void SetSession(string? model, string? sessionId)
        {
        }

        public void SetTodos(IReadOnlyList<AgentTodo> todos)
        {
        }

        public void Complete(bool succeeded, string summary)
        {
        }

        public void Dispose()
        {
        }
    }
}
