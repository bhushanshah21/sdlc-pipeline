using Factory.Orchestrator.Configuration;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Agents;

public enum FileChangeKind
{
    Modified,
    Added,
    Deleted,
    Renamed,

    /// <summary>Not tracked by git yet.</summary>
    New,
}

/// <summary>
/// One file that differs from the commit the agent started on. <paramref name="Added"/> and <paramref name="Deleted"/>
/// are line counts (null for binary or untracked files). <paramref name="ChangedBeforeAgent"/>: the file already had
/// uncommitted changes when the agent started (for example from an earlier dev attempt).
/// </summary>
public sealed record WorkingTreeFile(string Path, FileChangeKind Kind, int? Added, int? Deleted, bool ChangedBeforeAgent);

public sealed record WorkingTreeReport(bool Available, string? Branch, IReadOnlyList<WorkingTreeFile> Files, string? Error)
{
    public static WorkingTreeReport Unavailable(string error) => new(false, null, [], error);
}

/// <summary>What git says changed in an agent's working directory since it started.</summary>
public interface IWorkingTreeChanges
{
    /// <summary>The commit to compare against later and the paths that are already dirty. Never throws; nulls when git cannot tell.</summary>
    Task<(string? Head, IReadOnlyCollection<string> Dirty)> CaptureBaselineAsync(string workingDirectory, CancellationToken cancellationToken);

    /// <summary>Committed and uncommitted changes since <paramref name="baselineCommit"/>, plus untracked files.</summary>
    Task<WorkingTreeReport> ReadAsync(string workingDirectory, string? baselineCommit, IReadOnlyCollection<string> dirtyAtStart,
        CancellationToken cancellationToken);
}

/// <summary>
/// Asks git, with arguments passed as a list (no shell) so paths with spaces work on Windows too. Read only:
/// rev-parse, status and diff (two git calls per read). Results are cached for <see cref="CacheFor"/>, and callers that ask
/// for the same folder while git is still running share that one read, so several open tabs or agents cost one set of calls.
/// </summary>
public sealed class GitWorkingTreeChanges(IProcessRunner processRunner, IOptions<FactoryOptions> options, TimeProvider? time = null)
    : IWorkingTreeChanges
{
    public const int MaxFiles = 300;
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, Task<WorkingTreeReport> Report)> _cache = new(StringComparer.Ordinal);

    private string Git => string.IsNullOrWhiteSpace(options.Value.PullRequests.GitExecutablePath) ? "git" : options.Value.PullRequests.GitExecutablePath;

    public async Task<(string? Head, IReadOnlyCollection<string> Dirty)> CaptureBaselineAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        try
        {
            var head = await RunAsync(workingDirectory, ["rev-parse", "--verify", "HEAD"], cancellationToken).ConfigureAwait(false);
            var status = await RunAsync(workingDirectory, ["status", "--porcelain=v1", "-z", "--untracked-files=all"], cancellationToken).ConfigureAwait(false);
            var dirty = status.ExitCode == 0 ? ParseStatus(status.StandardOutput).Select(e => e.Path).ToHashSet(StringComparer.Ordinal) : [];
            return (head.ExitCode == 0 ? head.StandardOutput.Trim() : null, dirty);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (null, []); // git is not installed or the folder is gone: the run page falls back to the agent's own edits.
        }
    }

    public async Task<WorkingTreeReport> ReadAsync(string workingDirectory, string? baselineCommit, IReadOnlyCollection<string> dirtyAtStart,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dirtyAtStart);
        var key = workingDirectory + "\n" + baselineCommit;
        Task<WorkingTreeReport> read;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached) && (!cached.Report.IsCompleted || _time.GetUtcNow() - cached.At < CacheFor))
            {
                read = cached.Report; // fresh, or still running for another caller: share it
            }
            else
            {
                if (_cache.Count > 64)
                {
                    foreach (var done in _cache.Where(c => c.Value.Report.IsCompleted).Select(c => c.Key).ToList())
                    {
                        _cache.Remove(done);
                    }
                }

                // Not tied to one caller's token: a tab that closes must not cancel the read another tab is waiting for.
                read = ReadGuardedAsync(workingDirectory, baselineCommit, dirtyAtStart);
                _cache[key] = (_time.GetUtcNow(), read);
            }
        }

        var report = await read.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            // The cache time counts from when git answered, so a slow read is not repeated straight away.
            if (_cache.TryGetValue(key, out var entry) && ReferenceEquals(entry.Report, read))
            {
                _cache[key] = (_time.GetUtcNow(), read);
            }
        }

        return report;
    }

    private async Task<WorkingTreeReport> ReadGuardedAsync(string dir, string? baseline, IReadOnlyCollection<string> dirtyAtStart)
    {
        try
        {
            return await ReadUncachedAsync(dir, baseline, dirtyAtStart, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return WorkingTreeReport.Unavailable($"Could not run git: {ex.Message}");
        }
    }

    private async Task<WorkingTreeReport> ReadUncachedAsync(string dir, string? baseline, IReadOnlyCollection<string> dirtyAtStart, CancellationToken ct)
    {
        // -b puts the branch on the first entry, so no separate rev-parse is needed for it.
        var status = await RunAsync(dir, ["status", "--porcelain=v1", "-z", "-b", "--untracked-files=all"], ct).ConfigureAwait(false);
        if (status.TimedOut)
        {
            return WorkingTreeReport.Unavailable($"git status took longer than {GitTimeout.TotalSeconds:0}s; trying again shortly.");
        }

        if (status.ExitCode != 0)
        {
            return WorkingTreeReport.Unavailable(FirstLine(status.StandardError) ?? "This folder is not a git repository.");
        }

        var branch = ParseBranch(status.StandardOutput);
        var against = baseline;
        if (against is null)
        {
            var head = await RunAsync(dir, ["rev-parse", "--verify", "HEAD"], ct).ConfigureAwait(false);
            against = head.ExitCode == 0 ? head.StandardOutput.Trim() : null;
        }

        var files = new Dictionary<string, WorkingTreeFile>(StringComparer.Ordinal);
        if (against is not null)
        {
            // Working tree against the starting commit: covers what the agent committed and what it has not committed yet.
            // --raw and --numstat in one call: the change kinds first, then the line counts.
            var diff = await RunAsync(dir, ["diff", "--raw", "--numstat", "-z", "--no-renames", against, "--"], ct).ConfigureAwait(false);
            if (diff.ExitCode == 0)
            {
                var (kinds, counts) = ParseRawNumstat(diff.StandardOutput);
                foreach (var (kind, path) in kinds)
                {
                    counts.TryGetValue(path, out var lines);
                    files[path] = new WorkingTreeFile(path, kind, lines.Added, lines.Deleted, dirtyAtStart.Contains(path));
                }
            }
        }

        foreach (var entry in ParseStatus(status.StandardOutput))
        {
            if (entry.Untracked)
            {
                files.TryAdd(entry.Path, new WorkingTreeFile(entry.Path, FileChangeKind.New, null, null, dirtyAtStart.Contains(entry.Path)));
            }
            else if (against is null)
            {
                files.TryAdd(entry.Path, new WorkingTreeFile(entry.Path, entry.Kind, null, null, dirtyAtStart.Contains(entry.Path)));
            }
        }

        var list = files.Values
            .OrderBy(f => f.ChangedBeforeAgent)
            .ThenBy(f => f.Path, StringComparer.Ordinal)
            .Take(MaxFiles)
            .ToList();
        return new WorkingTreeReport(true, branch, list, null);
    }

    /// <summary>The "## branch...upstream [ahead 1]" entry of <c>git status -b</c>; "HEAD" when detached, as rev-parse prints.</summary>
    internal static string? ParseBranch(string statusOutput)
    {
        var first = statusOutput.Split('\0', 2)[0];
        if (!first.StartsWith("## ", StringComparison.Ordinal))
        {
            return null;
        }

        var text = first[3..];
        const string noCommits = "No commits yet on ";
        if (text.StartsWith(noCommits, StringComparison.Ordinal))
        {
            text = text[noCommits.Length..];
        }

        if (text.StartsWith("HEAD (no branch)", StringComparison.Ordinal))
        {
            return "HEAD";
        }

        var dots = text.IndexOf("...", StringComparison.Ordinal);
        if (dots >= 0)
        {
            text = text[..dots];
        }

        var space = text.IndexOf(' ', StringComparison.Ordinal);
        return (space >= 0 ? text[..space] : text).Trim() is { Length: > 0 } name ? name : null;
    }

    /// <summary>
    /// <c>git diff --raw --numstat -z --no-renames</c>: ":100644 100644 sha sha M\0path\0" entries, then
    /// "added\tdeleted\tpath\0" entries (binary files show "-\t-").
    /// </summary>
    internal static (IReadOnlyList<(FileChangeKind Kind, string Path)> Kinds, Dictionary<string, (int? Added, int? Deleted)> Counts) ParseRawNumstat(string output)
    {
        var kinds = new List<(FileChangeKind, string)>();
        var counts = new Dictionary<string, (int?, int?)>(StringComparer.Ordinal);
        var parts = output.Split('\0');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0)
            {
                continue;
            }

            if (part[0] == ':' && i + 1 < parts.Length)
            {
                var status = part.TrimEnd();
                var kind = status[^1] switch
                {
                    'A' => FileChangeKind.Added,
                    'D' => FileChangeKind.Deleted,
                    'R' => FileChangeKind.Renamed,
                    _ => FileChangeKind.Modified,
                };
                kinds.Add((kind, parts[++i]));
                continue;
            }

            var fields = part.Split('\t', 3);
            if (fields.Length == 3)
            {
                counts[fields[2]] = (int.TryParse(fields[0], out var a) ? a : null, int.TryParse(fields[1], out var d) ? d : null);
            }
        }

        return (kinds, counts);
    }

    private Task<ProcessResult> RunAsync(string dir, IReadOnlyList<string> args, CancellationToken ct) =>
        processRunner.RunAsync(new ProcessSpec(Git, args, dir, null, GitTimeout,
            new Dictionary<string, string> { ["GIT_OPTIONAL_LOCKS"] = "0" }), ct);

    /// <summary><c>git status --porcelain=v1 -z</c>: "XY path\0", with renames followed by "\0old".</summary>
    internal static IReadOnlyList<(string Path, FileChangeKind Kind, bool Untracked)> ParseStatus(string output)
    {
        var entries = new List<(string, FileChangeKind, bool)>();
        var parts = output.Split('\0');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length < 4)
            {
                continue;
            }

            var code = part[..2];
            if (code == "##")
            {
                continue; // the branch line of "git status -b"
            }

            var path = part[3..];
            if (code[0] is 'R' or 'C')
            {
                i++; // skip the original path
            }

            var kind = code switch
            {
                "??" => FileChangeKind.New,
                _ when code.Contains('D', StringComparison.Ordinal) => FileChangeKind.Deleted,
                _ when code.Contains('A', StringComparison.Ordinal) => FileChangeKind.Added,
                _ when code[0] is 'R' => FileChangeKind.Renamed,
                _ => FileChangeKind.Modified,
            };
            entries.Add((path, kind, code == "??"));
        }

        return entries;
    }

    /// <summary><c>git diff --name-status -z --no-renames</c>: "M\0path\0A\0path\0".</summary>
    internal static IReadOnlyList<(FileChangeKind Kind, string Path)> ParseNameStatus(string output)
    {
        var entries = new List<(FileChangeKind, string)>();
        var parts = output.Split('\0');
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            if (parts[i].Length == 0)
            {
                break;
            }

            var kind = parts[i][0] switch
            {
                'A' => FileChangeKind.Added,
                'D' => FileChangeKind.Deleted,
                'R' => FileChangeKind.Renamed,
                _ => FileChangeKind.Modified,
            };
            entries.Add((kind, parts[i + 1]));
        }

        return entries;
    }

    /// <summary><c>git diff --numstat -z --no-renames</c>: "added\tdeleted\tpath\0"; binary files show "-\t-".</summary>
    internal static Dictionary<string, (int? Added, int? Deleted)> ParseNumstat(string output)
    {
        var counts = new Dictionary<string, (int?, int?)>(StringComparer.Ordinal);
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = entry.Split('\t', 3);
            if (fields.Length == 3)
            {
                counts[fields[2]] = (int.TryParse(fields[0], out var a) ? a : null, int.TryParse(fields[1], out var d) ? d : null);
            }
        }

        return counts;
    }

    private static string? FirstLine(string text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim().Split('\n')[0].Trim();
}
