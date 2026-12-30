using Factory.Orchestrator.Agents;

namespace Factory.Dashboard.Components.Shared;

/// <summary>
/// Runs an action shortly after it is asked for, once for any number of asks in between: an agent can report many steps
/// a second, and the page needs one render for them, not one each. Never runs twice at the same time.
/// </summary>
public sealed class CoalescingTrigger(TimeSpan delay, Func<Task> action, CancellationToken stopping)
{
    private int _queued;

    /// <summary>Asks for a run. Returns false when one is already queued (it will see this change too).</summary>
    public bool Request()
    {
        if (stopping.IsCancellationRequested || Interlocked.CompareExchange(ref _queued, 1, 0) != 0)
        {
            return false;
        }

        _ = RunSoonAsync();
        return true;
    }

    private async Task RunSoonAsync()
    {
        try
        {
            await Task.Delay(delay, stopping).ConfigureAwait(false);
            // Cleared before running, so a step that arrives while the page renders queues the next render.
            Interlocked.Exchange(ref _queued, 0);
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The page closed.
        }
#pragma warning disable CA1031 // One failed render must not stop the next ones.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        finally
        {
            Interlocked.Exchange(ref _queued, 0);
        }
    }
}

/// <summary>What the live progress panel shows and when it asks git; kept apart from the markup so it can be tested.</summary>
public static class LiveProgressScheduling
{
    /// <summary>Shortest gap between git reads for one page.</summary>
    public static readonly TimeSpan GitEvery = TimeSpan.FromSeconds(5);

    /// <summary>Longest gap, when git is slow (a large repository, a busy disk during a test run).</summary>
    public static readonly TimeSpan GitAtMost = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The wait before the next git read: at least <see cref="GitEvery"/>, and three times what the last read took, so a
    /// slow git never runs more than about a quarter of the time.
    /// </summary>
    public static TimeSpan NextGitDelay(TimeSpan lastReadTook)
    {
        var scaled = TimeSpan.FromTicks(Math.Max(0, lastReadTook.Ticks) * 3);
        return scaled < GitEvery ? GitEvery : scaled > GitAtMost ? GitAtMost : scaled;
    }

    /// <summary>
    /// The sessions to ask git about: the shown ones that are running, plus a shown finished one once (its final changes).
    /// Hidden earlier agents are not read until they are shown.
    /// </summary>
    public static IReadOnlyList<AgentProgressSnapshot> GitDue(IEnumerable<AgentProgressSnapshot> shown, IReadOnlySet<Guid> readAfterFinishing)
    {
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(readAfterFinishing);
        return shown.Where(s => s.WorkingDirectory is not null && (s.IsActive || !readAfterFinishing.Contains(s.SessionKey))).ToList();
    }

    /// <summary>The "Now" line for a running agent: the command it is waiting on and for how long, or that it is thinking.</summary>
    public static string NowLine(AgentProgressSnapshot session, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Running.Count > 0)
        {
            var newest = session.Running[^1];
            var others = session.Running.Count - 1;
            return $"{newest.Summary} (running for {Duration(nowUtc - newest.StartedUtc)})" +
                   (others > 0 ? $", and {others} more step{(others == 1 ? "" : "s")} running" : "");
        }

        var thinking = session.ThinkingSinceUtc == default ? session.LastActivityUtc : session.ThinkingSinceUtc;
        return $"Thinking about the next step ({Duration(nowUtc - thinking)})";
    }

    public static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        return span.TotalSeconds < 60 ? $"{(int)span.TotalSeconds}s"
            : span.TotalMinutes < 60 ? $"{(int)span.TotalMinutes}m {span.Seconds:00}s"
            : $"{(int)span.TotalHours}h {span.Minutes:00}m";
    }
}
