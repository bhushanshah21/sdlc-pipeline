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
/// rev-parse, status and diff. Results are cached for <see cref="CacheFor"/> so several open tabs cost one set of calls.
/// </summary>
public sealed class GitWorkingTreeChanges(IProcessRunner processRunner, IOptions<FactoryOptions> options, TimeProvider? time = null)
    : IWorkingTreeChanges
{
    public const int MaxFiles = 300;
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, WorkingTreeReport Report)> _cache = new(StringComparer.Ordinal);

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
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached) && _time.GetUtcNow() - cached.At < CacheFor)
            {
                return cached.Report;
            }
        }

        WorkingTreeReport report;
        try
        {
            report = await ReadUncachedAsync(workingDirectory, baselineCommit, dirtyAtStart, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            report = WorkingTreeReport.Unavailable($"Could not run git: {ex.Message}");
        }

        lock (_gate)
        {
            if (_cache.Count > 64)
            {
                _cache.Clear();
            }

            _cache[key] = (_time.GetUtcNow(), report);
        }

        return report;
    }

    private async Task<WorkingTreeReport> ReadUncachedAsync(string dir, string? baseline, IReadOnlyCollection<string> dirtyAtStart, CancellationToken ct)
    {
        var status = await RunAsync(dir, ["status", "--porcelain=v1", "-z", "--untracked-files=all"], ct).ConfigureAwait(false);
        if (status.ExitCode != 0)
        {
            return WorkingTreeReport.Unavailable(FirstLine(status.StandardError) ?? "This folder is not a git repository.");
        }

        var branch = await RunAsync(dir, ["rev-parse", "--abbrev-ref", "HEAD"], ct).ConfigureAwait(false);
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
            var names = await RunAsync(dir, ["diff", "--name-status", "-z", "--no-renames", against, "--"], ct).ConfigureAwait(false);
            var numbers = await RunAsync(dir, ["diff", "--numstat", "-z", "--no-renames", against, "--"], ct).ConfigureAwait(false);
            var counts = numbers.ExitCode == 0 ? ParseNumstat(numbers.StandardOutput) : [];
            if (names.ExitCode == 0)
            {
                foreach (var (kind, path) in ParseNameStatus(names.StandardOutput))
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
        return new WorkingTreeReport(true, branch.ExitCode == 0 ? branch.StandardOutput.Trim() : null, list, null);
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
