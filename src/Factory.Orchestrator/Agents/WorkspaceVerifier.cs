using System.Text;
using Factory.Orchestrator.Configuration;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Agents;

/// <summary>Result of the orchestrator's own build/test check of workspace/.</summary>
public sealed record WorkspaceVerification(bool Succeeded, string Command, string Output)
{
    public static WorkspaceVerification Skipped { get; } = new(true, "", "");
}

/// <summary>Where to verify, and with which commands (null uses Factory:Verification:Commands).</summary>
public sealed record WorkspaceTarget(string WorkingDirectory, IReadOnlyList<string>? Commands = null);

/// <summary>
/// Independently re-checks what the developer agent claims: after a reported success the orchestrator
/// runs the configured build and test commands in workspace/ and treats a failure like a failed attempt.
/// </summary>
public interface IWorkspaceVerifier
{
    Task<WorkspaceVerification> VerifyAsync(Guid runId, WorkspaceTarget target, CancellationToken cancellationToken);
}

/// <summary>Used in Simulated mode and in tests: trusts the developer's report.</summary>
public sealed class NoopWorkspaceVerifier : IWorkspaceVerifier
{
    public Task<WorkspaceVerification> VerifyAsync(Guid runId, WorkspaceTarget target, CancellationToken cancellationToken) =>
        Task.FromResult(WorkspaceVerification.Skipped);
}

/// <summary>Runs each <see cref="VerificationOptions.Commands"/> entry (no shell) and stops at the first failure.</summary>
public sealed class CommandWorkspaceVerifier(IProcessRunner processRunner, IOptions<FactoryOptions> options) : IWorkspaceVerifier
{
    private const int MaxOutputChars = 12_000;

    public async Task<WorkspaceVerification> VerifyAsync(Guid runId, WorkspaceTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var settings = options.Value.Verification;
        var commands = target.Commands ?? settings.Commands;
        if (!settings.Enabled || commands.Count == 0)
        {
            return WorkspaceVerification.Skipped;
        }

        foreach (var commandLine in commands.Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            var parts = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var spec = new ProcessSpec(parts[0], parts[1..], target.WorkingDirectory, null,
                TimeSpan.FromSeconds(Math.Max(1, settings.TimeoutSeconds)));
            ProcessResult result;
            try
            {
                result = await processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return new WorkspaceVerification(false, commandLine, $"Could not start '{parts[0]}': {ex.Message}");
            }

            if (result.TimedOut || result.ExitCode != 0)
            {
                var output = new StringBuilder()
                    .AppendLine(result.TimedOut ? $"Timed out after {settings.TimeoutSeconds}s." : $"Exit code {result.ExitCode}.")
                    .AppendLine(ErrorLines(result.StandardOutput))
                    .AppendLine(result.StandardError)
                    .ToString().Trim();
                return new WorkspaceVerification(false, commandLine, Tail(output));
            }
        }

        return new WorkspaceVerification(true, string.Join(" && ", commands), "");
    }

    /// <summary>Keeps compiler errors and failed-test lines; falls back to the tail of the output.</summary>
    internal static string ErrorLines(string output)
    {
        var lines = output.Split('\n')
            .Where(l => l.Contains(" error ", StringComparison.OrdinalIgnoreCase)
                || l.Contains("error CS", StringComparison.Ordinal)
                || l.Contains("Failed ", StringComparison.Ordinal)
                || l.TrimStart().StartsWith("Assert.", StringComparison.Ordinal)
                || l.Contains("Exception", StringComparison.Ordinal))
            .Select(l => l.TrimEnd())
            .Distinct()
            .Take(60)
            .ToList();
        return lines.Count > 0 ? string.Join('\n', lines) : Tail(output);
    }

    private static string Tail(string text) => text.Length <= MaxOutputChars ? text : "...\n" + text[^MaxOutputChars..];
}
