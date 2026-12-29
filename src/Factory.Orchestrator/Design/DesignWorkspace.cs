using System.Text;

namespace Factory.Orchestrator.Design;

/// <summary>The folder of one design revision inside a run: .sdlc/runs/&lt;runId&gt;/design/rev-&lt;n&gt;/.</summary>
public static class DesignWorkspace
{
    public const string ScreensFolder = "screens";

    /// <summary>design/rev-&lt;n&gt;, relative to the run folder.</summary>
    public static string RevisionRelative(int revision) => $"design/rev-{Math.Max(1, revision)}";

    /// <summary>
    /// Writes tokens.css and styles.html (generated from the tokens, so an agent cannot change the palette) and creates
    /// screens/. With <paramref name="fresh"/> any earlier files of this revision are removed first (a resumed run).
    /// </summary>
    public static async Task PrepareAsync(string revisionDirectory, DesignTokenSet tokens, string title, bool fresh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var full = Path.GetFullPath(revisionDirectory);
        if (fresh && Directory.Exists(full))
        {
            Directory.Delete(full, recursive: true);
        }

        Directory.CreateDirectory(Path.Combine(full, ScreensFolder));
        await File.WriteAllTextAsync(Path.Combine(full, DesignTokenCss.FileName), DesignTokenCss.Build(tokens), cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(full, DesignStyleSheet.FileName), DesignStyleSheet.Build(tokens, title), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The feedback the designer gets when its mockups break the rules.</summary>
    public static string DescribeViolations(IReadOnlyList<string> violations)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"The orchestrator's mockup check found {violations.Count} problem(s). Fix every one; the next attempt is the last.");
        foreach (var v in violations.Take(MockupLinter.MaxViolations))
        {
            sb.Append("- ").AppendLine(v);
        }

        sb.Append("Use only var(--…) from tokens.css for colors and font families, link ../tokens.css from every screen, and keep every file inside the folder.");
        return sb.ToString();
    }
}
