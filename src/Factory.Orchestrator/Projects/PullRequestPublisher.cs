using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Projects;

/// <summary>Bound from "Factory:PullRequests".</summary>
public sealed class PullRequestOptions
{
    /// <summary>Master switch. Projects also need a GitHub repository and OpenPullRequests on.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>git on PATH, or a full path.</summary>
    public string GitExecutablePath { get; set; } = "git";

    /// <summary>GitHub CLI on PATH, or a full path (gh.exe on Windows). Uses the credentials of `gh auth login` on this machine.</summary>
    public string GhExecutablePath { get; set; } = "gh";

    public int TimeoutSeconds { get; set; } = 120;
}

/// <summary>Push the feature branch and open (or update) its pull request.</summary>
public sealed record PullRequestRequest(
    string WorkingDirectory,
    string GitHubRepository,
    string RemoteName,
    string BaseBranch,
    string HeadBranch,
    string Title,
    string Body,
    bool Draft);

public sealed record PullRequestResult(bool Succeeded, string? Url, int? Number, bool Created, string? Error)
{
    public static PullRequestResult Failed(string error) => new(false, null, null, false, error);
}

/// <summary>Opens pull requests in a project's repository. <see cref="GhCliPullRequestPublisher"/> in production; fakes in tests.</summary>
public interface IPullRequestPublisher
{
    Task<PullRequestResult> PublishAsync(PullRequestRequest request, CancellationToken cancellationToken);
}

/// <summary>Used when pull requests are turned off: reports why and does nothing.</summary>
public sealed class DisabledPullRequestPublisher : IPullRequestPublisher
{
    public Task<PullRequestResult> PublishAsync(PullRequestRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(PullRequestResult.Failed("Pull requests are turned off (Factory:PullRequests:Enabled = false)."));
}

/// <summary>
/// <c>git push &lt;remote&gt; &lt;branch&gt;</c> (never forced), then <c>gh pr list</c> to find an open pull request for the
/// branch: <c>gh pr edit</c> refreshes its title and description, otherwise <c>gh pr create</c> opens one against the
/// project's default branch. The description goes on stdin (<c>--body-file -</c>). Never merges.
/// </summary>
public sealed partial class GhCliPullRequestPublisher(IProcessRunner processRunner, IOptions<FactoryOptions> options) : IPullRequestPublisher
{
    private static readonly IReadOnlyDictionary<string, string> NonInteractive = new Dictionary<string, string>
    {
        ["GH_PROMPT_DISABLED"] = "1",
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["NO_COLOR"] = "1",
    };

    public async Task<PullRequestResult> PublishAsync(PullRequestRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = options.Value.PullRequests;
        if (!SafeRef().IsMatch(request.HeadBranch) || !SafeRef().IsMatch(request.BaseBranch) || !SafeRef().IsMatch(request.RemoteName))
        {
            return PullRequestResult.Failed($"Refusing unusual branch or remote names ('{request.HeadBranch}', '{request.BaseBranch}', '{request.RemoteName}').");
        }

        var git = settings.GitExecutablePath;
        var gh = settings.GhExecutablePath;

        var exists = await RunAsync(git, request.WorkingDirectory, null, cancellationToken, "rev-parse", "--verify", "--quiet", $"refs/heads/{request.HeadBranch}")
            .ConfigureAwait(false);
        if (exists.Result is not { ExitCode: 0 })
        {
            return PullRequestResult.Failed(exists.Error ?? $"The branch '{request.HeadBranch}' does not exist in {request.WorkingDirectory}; nothing to push.");
        }

        var push = await RunAsync(git, request.WorkingDirectory, null, cancellationToken,
            "push", "--set-upstream", request.RemoteName, $"refs/heads/{request.HeadBranch}:refs/heads/{request.HeadBranch}").ConfigureAwait(false);
        if (push.Result is not { ExitCode: 0 })
        {
            return PullRequestResult.Failed(push.Error ?? $"git push to '{request.RemoteName}' failed: {Tail(push.Result!)}");
        }

        var list = await RunAsync(gh, request.WorkingDirectory, null, cancellationToken,
            "pr", "list", "--repo", request.GitHubRepository, "--head", request.HeadBranch, "--state", "open", "--json", "number,url", "--limit", "1")
            .ConfigureAwait(false);
        if (list.Result is not { ExitCode: 0 })
        {
            return PullRequestResult.Failed(list.Error ?? $"gh pr list failed: {Tail(list.Result!)}");
        }

        var existing = ParseList(list.Result.StandardOutput);
        if (existing is { } open)
        {
            var edit = await RunAsync(gh, request.WorkingDirectory, request.Body, cancellationToken,
                "pr", "edit", open.Number.ToString(CultureInfo.InvariantCulture), "--repo", request.GitHubRepository,
                "--title", request.Title, "--body-file", "-").ConfigureAwait(false);
            return edit.Result is { ExitCode: 0 }
                ? new PullRequestResult(true, open.Url, open.Number, Created: false, null)
                : PullRequestResult.Failed(edit.Error ?? $"gh pr edit failed: {Tail(edit.Result!)}");
        }

        var create = new List<string>
        {
            "pr", "create", "--repo", request.GitHubRepository, "--base", request.BaseBranch, "--head", request.HeadBranch,
            "--title", request.Title, "--body-file", "-",
        };
        if (request.Draft)
        {
            create.Add("--draft");
        }

        var created = await RunAsync(gh, request.WorkingDirectory, request.Body, cancellationToken, [.. create]).ConfigureAwait(false);
        if (created.Result is not { ExitCode: 0 })
        {
            return PullRequestResult.Failed(created.Error ?? $"gh pr create failed: {Tail(created.Result!)}");
        }

        var url = created.Result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => l.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        return new PullRequestResult(true, url, NumberFromUrl(url), Created: true, null);
    }

    internal static (int Number, string Url)? ParseList(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            foreach (var pr in doc.RootElement.EnumerateArray())
            {
                if (pr.TryGetProperty("number", out var number) && number.TryGetInt32(out var n) && pr.TryGetProperty("url", out var url))
                {
                    return (n, url.GetString() ?? "");
                }
            }
        }
        catch (JsonException)
        {
            // Treated as "no open pull request".
        }

        return null;
    }

    internal static int? NumberFromUrl(string? url)
    {
        var match = url is null ? Match.Empty : PullNumber().Match(url);
        return match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    private async Task<(ProcessResult? Result, string? Error)> RunAsync(string fileName, string workingDirectory, string? stdin,
        CancellationToken ct, params string[] args)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(5, options.Value.PullRequests.TimeoutSeconds));
        try
        {
            var result = await processRunner.RunAsync(new ProcessSpec(fileName, args, workingDirectory, stdin, timeout, NonInteractive), ct)
                .ConfigureAwait(false);
            return result.TimedOut ? (result, $"'{fileName} {args[0]}' timed out after {timeout.TotalSeconds:0}s.") : (result, null);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (null, $"Could not start '{fileName}'. Is it installed and on PATH? {ex.Message}");
        }
    }

    private static string Tail(ProcessResult result)
    {
        var text = (result.StandardError.Trim().Length > 0 ? result.StandardError : result.StandardOutput).Trim();
        return text.Length <= 800 ? text : "..." + text[^800..];
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/-]{0,199}$")]
    private static partial Regex SafeRef();

    [GeneratedRegex(@"/pull/(\d+)")]
    private static partial Regex PullNumber();
}
