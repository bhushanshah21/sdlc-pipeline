using System.Text;

namespace Factory.Orchestrator.Agents;

/// <summary>
/// Follows the Claude CLI's own session log (<c>&lt;config&gt;/projects/&lt;folder&gt;/&lt;session id&gt;.jsonl</c>) while the agent
/// runs, so the run page gets each step even when the CLI's output reaches the factory late (a pipe that is only flushed
/// in large chunks). The CLI writes an entry there as soon as a step happens, with its real time. Read only: the file is
/// opened with sharing for the CLI's writes and is never changed. The result is still read from the CLI's output.
/// </summary>
public sealed class ClaudeSessionLogTail : IAsyncDisposable
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>A line longer than this is skipped (a huge tool result); its step still arrives through the CLI's output.</summary>
    public const int MaxLineBytes = 16 * 1024 * 1024;

    private static readonly TimeSpan FindEvery = TimeSpan.FromSeconds(1);

    private readonly string _projectsDirectory;
    private readonly Func<string?> _sessionId;
    private readonly Action<string> _onLine;
    private readonly Action<string>? _onFound;
    private readonly TimeSpan _poll;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private readonly MemoryStream _partial = new();
    private Task? _loop;
    private string? _path;
    private long _offset;
    private DateTimeOffset _lastFind = DateTimeOffset.MinValue;
    private bool _skippingLongLine;

    /// <param name="projectsDirectory">The CLI's <c>projects</c> folder (see <see cref="ProjectsDirectoryFor"/>).</param>
    /// <param name="sessionId">The session id, once the CLI's first output line has given it; null until then.</param>
    /// <param name="onLine">Called with each complete line, on the tail's own thread, one line at a time.</param>
    /// <param name="onFound">Called once with the log's path when it is found.</param>
    public ClaudeSessionLogTail(string projectsDirectory, Func<string?> sessionId, Action<string> onLine, Action<string>? onFound = null,
        TimeSpan? pollInterval = null, TimeProvider? time = null)
    {
        _projectsDirectory = projectsDirectory;
        _sessionId = sessionId;
        _onLine = onLine;
        _onFound = onFound;
        _poll = pollInterval ?? DefaultPollInterval;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The log file, once found.</summary>
    public string? Path => Volatile.Read(ref _path);

    /// <summary>
    /// <c>&lt;config&gt;/projects</c>: the configured folder, else <c>CLAUDE_CONFIG_DIR</c> (from the agent's environment, then
    /// the factory's), else <c>~/.claude</c>.
    /// </summary>
    public static string ProjectsDirectoryFor(string? configuredDirectory, IReadOnlyDictionary<string, string>? agentEnvironment)
    {
        var config = !string.IsNullOrWhiteSpace(configuredDirectory) ? configuredDirectory
            : agentEnvironment is not null && agentEnvironment.TryGetValue("CLAUDE_CONFIG_DIR", out var fromAgent) && !string.IsNullOrWhiteSpace(fromAgent) ? fromAgent
            : Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } fromFactory ? fromFactory
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return System.IO.Path.Combine(config, "projects");
    }

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    /// <summary>Reads what is left (the CLI has exited) and stops.</summary>
    public async Task StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(false);
        }

        Poll();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stop.IsCancellationRequested)
        {
            await StopAsync().ConfigureAwait(false);
        }

        _stop.Dispose();
        await _partial.DisposeAsync().ConfigureAwait(false);
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_poll, _time, ct).ConfigureAwait(false);
                Poll();
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
    }

    /// <summary>One pass: find the log if not found yet, then read its new lines. Never throws.</summary>
    private void Poll()
    {
        try
        {
            if (Path is null && !TryFind())
            {
                return;
            }

            ReadNew();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file is being written or replaced: try again on the next pass.
        }
    }

    private bool TryFind()
    {
        var id = _sessionId();
        var now = _time.GetUtcNow();
        if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(['/', '\\', '.']) >= 0 || now - _lastFind < FindEvery || !Directory.Exists(_projectsDirectory))
        {
            return false;
        }

        _lastFind = now;
        var name = id + ".jsonl";
        foreach (var folder in Directory.EnumerateDirectories(_projectsDirectory))
        {
            var candidate = System.IO.Path.Combine(folder, name);
            if (File.Exists(candidate))
            {
                Volatile.Write(ref _path, candidate);
                _onFound?.Invoke(candidate);
                return true;
            }
        }

        return false;
    }

    private void ReadNew()
    {
        using var file = new FileStream(_path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
        if (file.Length < _offset)
        {
            _offset = 0; // rewritten: start over (steps already seen are dropped as duplicates)
            _partial.SetLength(0);
        }

        if (file.Length == _offset)
        {
            return;
        }

        file.Seek(_offset, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
        {
            _offset += read;
            var start = 0;
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != (byte)'\n')
                {
                    continue;
                }

                Append(buffer.AsSpan(start, i - start));
                EmitLine();
                start = i + 1;
            }

            Append(buffer.AsSpan(start, read - start));
        }
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        if (_skippingLongLine)
        {
            return;
        }

        if (_partial.Length + bytes.Length > MaxLineBytes)
        {
            _skippingLongLine = true;
            _partial.SetLength(0);
            return;
        }

        _partial.Write(bytes);
    }

    private void EmitLine()
    {
        var skipped = _skippingLongLine;
        _skippingLongLine = false;
        if (skipped || _partial.Length == 0)
        {
            _partial.SetLength(0);
            return;
        }

        var line = Encoding.UTF8.GetString(_partial.GetBuffer(), 0, (int)_partial.Length);
        _partial.SetLength(0);
        try
        {
            _onLine(line);
        }
#pragma warning disable CA1031 // A bad line must not stop the tail.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
