using System.Text.RegularExpressions;
using Factory.Contracts.Intake;
using Factory.Orchestrator.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Factory.Orchestrator.Intake;

/// <summary>
/// Pilot intake provider: every *.md file in backlog/ with YAML frontmatter is a work item.
/// Scans on demand and (optionally) watches the folder so the dashboard updates live.
/// </summary>
public sealed partial class MarkdownIntakeProvider : IIntakeProvider, IBacklogAuthoring, IBacklogChangeSource, IDisposable
{
    private static readonly string[] PriorityOrder = ["critical", "high", "medium", "low"];
    private static readonly Dictionary<string, string> TypePrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["feature"] = "FEAT",
        ["bug"] = "BUG",
        ["chore"] = "CHORE",
        ["spike"] = "SPIKE",
    };

    private readonly string _backlogDirectory;
    private readonly ILogger<MarkdownIntakeProvider> _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly FileSystemWatcher? _watcher;
    private Timer? _debounce;

    public MarkdownIntakeProvider(string backlogDirectory, bool watch = false, ILogger<MarkdownIntakeProvider>? logger = null)
    {
        _backlogDirectory = Path.GetFullPath(backlogDirectory);
        _logger = logger ?? NullLogger<MarkdownIntakeProvider>.Instance;
        Directory.CreateDirectory(_backlogDirectory);

        if (watch)
        {
            _watcher = new FileSystemWatcher(_backlogDirectory, "*.md")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            _watcher.Changed += OnFileEvent;
            _watcher.Created += OnFileEvent;
            _watcher.Deleted += OnFileEvent;
            _watcher.Renamed += OnFileEvent;
            _watcher.EnableRaisingEvents = true;
        }
    }

    public MarkdownIntakeProvider(FactoryPaths paths, FactoryOptions options, ILogger<MarkdownIntakeProvider> logger)
        : this(paths.BacklogDirectory, options.WatchBacklog, logger)
    {
    }

    public string Name => MarkdownBacklogParser.SourceName;

    public string BacklogDirectory => _backlogDirectory;

    public event EventHandler? BacklogChanged;

    /// <summary>Parses every file, returning good items and per-file errors (shown in the dashboard).</summary>
    public async Task<IReadOnlyList<BacklogParseResult>> ScanAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<BacklogParseResult>();
        foreach (var path in Directory.EnumerateFiles(_backlogDirectory, "*.md", SearchOption.TopDirectoryOnly)
                     .Order(StringComparer.OrdinalIgnoreCase))
        {
            if (Path.GetFileName(path).Equals("README.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var content = await ReadSharedAsync(path, cancellationToken).ConfigureAwait(false);
            var result = MarkdownBacklogParser.Parse(content, RelativeReference(path), File.GetLastWriteTimeUtc(path));
            if (!result.Success)
            {
                LogParseFailure(_logger, path, result.Error);
            }

            results.Add(result);
        }

        return results;
    }

    public async Task<IReadOnlyList<BacklogItem>> GetAllItemsAsync(CancellationToken cancellationToken = default)
    {
        var scan = await ScanAsync(cancellationToken).ConfigureAwait(false);
        return scan.Where(r => r.Success).Select(r => r.Item!).OrderBy(PriorityRank).ThenBy(i => i.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<BacklogItem>> GetPendingItemsAsync(CancellationToken cancellationToken = default)
    {
        var all = await GetAllItemsAsync(cancellationToken).ConfigureAwait(false);
        return all.Where(i => i.Status == BacklogStatus.Pending).ToList();
    }

    public async Task<BacklogItem?> GetItemAsync(string itemId, CancellationToken cancellationToken = default)
    {
        var found = await FindAsync(itemId, cancellationToken).ConfigureAwait(false);
        return found?.Item;
    }

    public Task MarkInProgressAsync(string itemId, CancellationToken cancellationToken = default) =>
        SetStatusAsync(itemId, BacklogStatus.InProgress, cancellationToken);

    public Task MarkCompletedAsync(string itemId, CancellationToken cancellationToken = default) =>
        SetStatusAsync(itemId, BacklogStatus.Completed, cancellationToken);

    public async Task<string> CreateItemAsync(NewBacklogItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.Title))
        {
            throw new ArgumentException("A title is required.", nameof(item));
        }

        var type = item.Type.Trim().ToLowerInvariant();
        if (!TypePrefixes.ContainsKey(type))
        {
            throw new ArgumentException($"Unknown item type '{item.Type}'. Use feature, bug, chore or spike.", nameof(item));
        }

        var priority = item.Priority.Trim().ToLowerInvariant();
        if (!PriorityOrder.Contains(priority))
        {
            throw new ArgumentException($"Unknown priority '{item.Priority}'. Use critical, high, medium or low.", nameof(item));
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var id = string.IsNullOrWhiteSpace(item.Id)
                ? await NextIdAsync(TypePrefixes[type], cancellationToken).ConfigureAwait(false)
                : item.Id.Trim();

            if (!SafeId().IsMatch(id))
            {
                throw new ArgumentException("Ids may only contain letters, digits, '.', '_' and '-'.", nameof(item));
            }

            var path = Path.Combine(_backlogDirectory, id + ".md");
            if (File.Exists(path) || await FindAsync(id, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new InvalidOperationException($"A backlog item with id '{id}' already exists.");
            }

            var content = MarkdownBacklogParser.Compose(id, type, priority, item.Title, item.Description);
            await File.WriteAllTextAsync(path, content, cancellationToken).ConfigureAwait(false);
            return id;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _debounce?.Dispose();
        _writeLock.Dispose();
    }

    private async Task SetStatusAsync(string itemId, string status, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var found = await FindAsync(itemId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Backlog item '{itemId}' was not found in {_backlogDirectory}.");

            var content = await ReadSharedAsync(found.Path, cancellationToken).ConfigureAwait(false);
            var updated = MarkdownBacklogParser.WithStatus(content, status);
            var temp = found.Path + ".tmp";
            await File.WriteAllTextAsync(temp, updated, cancellationToken).ConfigureAwait(false);
            File.Move(temp, found.Path, overwrite: true);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<(string Path, BacklogItem Item)?> FindAsync(string itemId, CancellationToken cancellationToken)
    {
        foreach (var path in Directory.EnumerateFiles(_backlogDirectory, "*.md", SearchOption.TopDirectoryOnly))
        {
            var content = await ReadSharedAsync(path, cancellationToken).ConfigureAwait(false);
            var result = MarkdownBacklogParser.Parse(content, RelativeReference(path), File.GetLastWriteTimeUtc(path));
            if (result.Item is { } item && item.Id.Equals(itemId, StringComparison.OrdinalIgnoreCase))
            {
                return (path, item);
            }
        }

        return null;
    }

    private async Task<string> NextIdAsync(string prefix, CancellationToken cancellationToken)
    {
        var scan = await ScanAsync(cancellationToken).ConfigureAwait(false);
        var max = scan.Where(r => r.Success)
            .Select(r => r.Item!.Id)
            .Where(id => id.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase))
            .Select(id => int.TryParse(id.AsSpan(prefix.Length + 1), out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();
        return $"{prefix}-{max + 1:000}";
    }

    private static async Task<string> ReadSharedAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private string RelativeReference(string path) =>
        "backlog/" + Path.GetRelativePath(_backlogDirectory, path).Replace('\\', '/');

    private static int PriorityRank(BacklogItem item)
    {
        var index = Array.IndexOf(PriorityOrder, item.Priority);
        return index < 0 ? PriorityOrder.Length : index;
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (e.FullPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Editors fire several events per save; collapse them into one notification.
        var timer = new Timer(_ => BacklogChanged?.Invoke(this, EventArgs.Empty), null, 300, Timeout.Infinite);
        Interlocked.Exchange(ref _debounce, timer)?.Dispose();
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex SafeId();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping backlog file {Path}: {Error}")]
    private static partial void LogParseFailure(ILogger logger, string path, string? error);
}
