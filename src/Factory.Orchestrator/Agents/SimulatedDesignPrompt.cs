using System.Globalization;
using System.Text.RegularExpressions;

namespace Factory.Orchestrator.Agents;

/// <summary>Reads the revision, folder and tokens hash back out of the designer prompt built by PromptBuilder.Design.</summary>
internal static partial class SimulatedDesignPrompt
{
    public static (int Revision, string Directory, string TokensSha256) Values(string prompt)
    {
        var match = Pattern().Match(prompt);
        return match.Success
            ? (int.Parse(match.Groups["rev"].Value, CultureInfo.InvariantCulture), match.Groups["dir"].Value, match.Groups["sha"].Value)
            : (1, Design.DesignWorkspace.RevisionRelative(1), new string('0', 64));
    }

    [GeneratedRegex(@"revision = (?<rev>\d+), directory = ""(?<dir>design/rev-\d+)"", tokensSha256 = ""(?<sha>[0-9a-f]{64})""")]
    private static partial Regex Pattern();
}
