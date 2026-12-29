using System.Net;
using System.Text;
using Factory.Contracts.Artifacts;

namespace Factory.Orchestrator.Design;

/// <summary>index.html of a design revision: every screen with its states, plus the color and style sheet. Generated, never by an agent.</summary>
public static class DesignIndexPage
{
    public const string FileName = "index.html";

    public static string Build(DesignArtifact design, string title)
    {
        ArgumentNullException.ThrowIfNull(design);
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset=\"utf-8\">");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>").Append(E(title)).AppendLine(" · mockups</title>");
        sb.Append("<link rel=\"stylesheet\" href=\"").Append(DesignTokenCss.FileName).AppendLine("\">");
        sb.AppendLine("<style>");
        sb.AppendLine("body { margin: 0; background: var(--color-surface-base, Canvas); color: var(--color-text-primary, CanvasText); font-family: var(--font-family-sans, system-ui, sans-serif); line-height: 1.5; }");
        sb.AppendLine("main { max-width: 960px; margin: 0 auto; padding: var(--space-6, 1.5rem); }");
        sb.AppendLine("a { color: var(--color-text-link, LinkText); }");
        sb.AppendLine("li { margin-bottom: var(--space-3, 0.75rem); }");
        sb.AppendLine(".muted { color: var(--color-text-secondary, GrayText); }");
        sb.AppendLine("</style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("<main>");
        sb.Append("<h1>").Append(E(title)).AppendLine("</h1>");
        sb.Append("<p>").Append(E(design.Summary)).AppendLine("</p>");
        sb.Append("<p class=\"muted\">Design revision ").Append(design.Revision).Append(" · <a href=\"").Append(DesignStyleSheet.FileName)
            .AppendLine("\">Color and style sheet</a></p>");
        sb.AppendLine("<h2>Screens</h2>");
        sb.AppendLine("<ul>");
        foreach (var screen in design.Screens)
        {
            sb.Append("<li><a href=\"").Append(E(screen.File)).Append("\">").Append(E(screen.Name)).Append("</a> <span class=\"muted\">(")
                .Append(E(screen.Route)).Append(")</span><br>").Append(E(screen.Purpose)).Append("<br><span class=\"muted\">States: ")
                .Append(E(string.Join(", ", screen.States.Select(s => s.Name)))).AppendLine("</span></li>");
        }

        sb.AppendLine("</ul>");
        if (design.OpenQuestions.Count > 0)
        {
            sb.AppendLine("<h2>Open questions</h2>");
            sb.AppendLine("<ul>");
            foreach (var question in design.OpenQuestions)
            {
                sb.Append("<li>").Append(E(question)).AppendLine("</li>");
            }

            sb.AppendLine("</ul>");
        }

        sb.AppendLine("</main>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    private static string E(string text) => WebUtility.HtmlEncode(text);
}
