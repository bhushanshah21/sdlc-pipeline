using System.Diagnostics;
using System.Text;

namespace Factory.Orchestrator.Agents;

/// <summary>Everything needed to start one child process. Arguments are passed as a list, never through a shell.</summary>
public sealed record ProcessSpec(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string? StandardInput,
    TimeSpan Timeout,
    IReadOnlyDictionary<string, string>? Environment = null)
{
    /// <summary>
    /// Called with each stdout line as it arrives, while the process runs. Return true to keep the line in
    /// <see cref="ProcessResult.StandardOutput"/>, false to drop it (long streams need not be held in memory).
    /// An exception thrown by the callback is swallowed and the line is kept.
    /// </summary>
    public Func<string, bool>? OnStandardOutputLine { get; init; }
}

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError, TimeSpan Duration, bool TimedOut);

/// <summary>Abstraction over <see cref="Process"/> so the agent runner can be tested without the Claude CLI.</summary>
public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken);
}

public sealed class ProcessRunner : IProcessRunner
{
    public async Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var startInfo = new ProcessStartInfo
        {
            FileName = spec.FileName,
            WorkingDirectory = spec.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in spec.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (spec.Environment is not null)
        {
            foreach (var (key, value) in spec.Environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = startInfo };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var onLine = spec.OnStandardOutputLine;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null || !Keep(onLine, e.Data))
            {
                return;
            }

            lock (stdout)
            {
                stdout.AppendLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (stderr) { stderr.AppendLine(e.Data); } } };

        var stopwatch = Stopwatch.StartNew();
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start '{spec.FileName}'.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (spec.StandardInput is not null)
        {
            await process.StandardInput.WriteAsync(spec.StandardInput.AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        process.StandardInput.Close();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(spec.Timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            if (!timedOut)
            {
                throw;
            }
        }

        // Make sure asynchronous output handlers have drained.
        if (!timedOut)
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        stopwatch.Stop();
        string output, error;
        lock (stdout) { output = stdout.ToString(); }
        lock (stderr) { error = stderr.ToString(); }
        return new ProcessResult(timedOut ? -1 : process.ExitCode, output, error, stopwatch.Elapsed, timedOut);
    }

    private static bool Keep(Func<string, bool>? onLine, string line)
    {
        if (onLine is null)
        {
            return true;
        }

        try
        {
            return onLine(line);
        }
#pragma warning disable CA1031 // Progress reporting must never stop the output from being read.
        catch (Exception)
#pragma warning restore CA1031
        {
            return true;
        }
    }
}
