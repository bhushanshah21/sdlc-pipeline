using Factory.Orchestrator.Design;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Design;

public sealed class MockupLinterTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly DesignTokenSet _tokens =
        DesignTokenParser.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root, "templates", "design", "tokens.json"))).Tokens!;

    public void Dispose() => _dir.Dispose();

    private const string Screen = "screens/home.html";

    private IReadOnlyList<MockupViolation> Lint(string html, string? css = null, params (string Path, string Text)[] extra)
    {
        Directory.CreateDirectory(_dir.Combine("screens"));
        File.WriteAllText(_dir.Combine("screens", "home.html"), html);
        if (css is not null)
        {
            File.WriteAllText(_dir.Combine("mockup.css"), css);
        }

        foreach (var (path, text) in extra)
        {
            File.WriteAllText(_dir.Combine(path.Split('/')), text);
        }

        return MockupLinter.Lint(_dir.Path, _tokens, [Screen]);
    }

    private static string Page(string body, string head = "") =>
        $"<!DOCTYPE html><html lang=\"en\"><head><link rel=\"stylesheet\" href=\"../tokens.css\">{head}</head><body>{body}</body></html>";

    [Fact]
    public async Task SampleMockup_FollowsEveryRule()
    {
        await SampleMockup.WriteAsync(_dir.Path, CancellationToken.None);
        await DesignWorkspace.PrepareAsync(_dir.Path, _tokens, "t", fresh: false, CancellationToken.None);

        var violations = MockupLinter.Lint(_dir.Path, _tokens, [$"screens/{SampleMockup.ScreenId}.html"]);

        Assert.Empty(violations);
    }

    [Theory]
    [InlineData(".card { background: #0b5cad; }", "#0b5cad is a literal color")]
    [InlineData(".card { color: rgb(0 0 0); }", "rgb() is a literal color")]
    [InlineData(".card { border: 1px solid hsla(0, 0%, 0%, .2); }", "hsla() is a literal color")]
    [InlineData(".card { background-color: white; }", "'white' is a literal color")]
    [InlineData("@media (max-width: 600px) { .card { outline-color: red; } }", "'red' is a literal color")]
    [InlineData(".card { --brand: #ff0000; }", "#ff0000 is a literal color")]
    [InlineData(".card { font-family: Arial, sans-serif; }", "names a font")]
    [InlineData(".card { font: 16px/1.5 Inter; }", "font shorthand")]
    [InlineData(".card { color: var(--color-brand-rainbow); }", "var(--color-brand-rainbow) is not a design token")]
    [InlineData(".card { background: url(https://cdn.example.com/x.png); }", "outside the mockup folder")]
    [InlineData("@import url(\"https://fonts.example.com/css\");", "@import loads a stylesheet")]
    public void Css_RejectsLiteralsUnknownTokensAndExternalFiles(string css, string expected)
    {
        var violations = Lint(Page("<h1>Hi</h1>", "<link rel=\"stylesheet\" href=\"../mockup.css\">"), css);

        Assert.Contains(violations, v => v.File == "mockup.css" && v.Message.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Css_AllowsTokensLocalVariablesIdSelectorsAndKeywords()
    {
        var css = """
            /* #ffffff in a comment is fine */
            #add, #fade { color: var(--color-text-primary); }
            .card { --gap: var(--space-4); gap: var(--gap); background: transparent; border-color: currentColor; transition: background-color var(--motion-fast); }
            .card::before { content: "red #fff"; }
            """;

        var violations = Lint(Page("<h1>Hi</h1>"), css);

        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("<p style=\"color: #333\">x</p>", "#333 is a literal color")]
    [InlineData("<svg><rect fill=\"#ff0000\" /></svg>", "#ff0000 is a literal color")]
    [InlineData("<table bgcolor=\"#eee\"></table>", "bgcolor attribute")]
    [InlineData("<font color=\"red\">x</font>", "<font> is not allowed")]
    [InlineData("<iframe src=\"x.html\"></iframe>", "<iframe> is not allowed")]
    [InlineData("<img src=\"https://example.com/a.png\" alt=\"\">", "points outside the mockup folder")]
    [InlineData("<a href=\"javascript:alert(1)\">x</a>", "points outside the mockup folder")]
    [InlineData("<img src=\"data:image/png;base64,AAAA\" alt=\"\">", "points outside the mockup folder")]
    [InlineData("<script src=\"app.js\"></script>", "<script src> is not allowed")]
    [InlineData("<script>document.body.style.color = '#f00';</script>", "literal color")]
    public void Markup_RejectsLiteralColorsForbiddenTagsAndExternalLinks(string body, string expected)
    {
        var violations = Lint(Page(body));

        Assert.Contains(violations, v => v.File == Screen && v.Message.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Markup_AllowsLinksBetweenScreensAndInlineStateScripts()
    {
        var body = """
            <a href="other.html">Next</a> <a href="#error">Error state</a> <a href="mailto:sales@example.com">Mail</a>
            <p style="color: var(--color-text-secondary); padding: var(--space-2)">Order #1234 is late</p>
            <script>document.querySelector('#x').classList.toggle('open');</script>
            """;

        var violations = Lint(Page(body), null, ("screens/other.html", Page("<p>2</p>")));

        Assert.Empty(violations);
    }

    [Fact]
    public void MissingScreenTokensLinkAndUnsupportedFiles_AreReported()
    {
        Directory.CreateDirectory(_dir.Combine("screens"));
        File.WriteAllText(_dir.Combine("screens", "home.html"), "<html><body>no tokens</body></html>");
        File.WriteAllText(_dir.Combine("app.js"), "alert(1)");

        var violations = MockupLinter.Lint(_dir.Path, _tokens, [Screen, "screens/missing.html"]);

        Assert.Contains(violations, v => v.Rule == MockupRule.MissingTokensLink && v.File == Screen);
        Assert.Contains(violations, v => v.Rule == MockupRule.MissingScreen && v.File == "screens/missing.html");
        Assert.Contains(violations, v => v.Rule == MockupRule.UnsupportedFile && v.File == "app.js");
    }

    [Fact]
    public void GeneratedFilesAndAuditFolder_AreNotLinted()
    {
        Directory.CreateDirectory(_dir.Combine("audit"));
        File.WriteAllText(_dir.Combine("audit", "ui-audit-report.json"), "{}");
        File.WriteAllText(_dir.Combine("tokens.css"), ":root { --x: #fff; }");

        var violations = Lint(Page("<h1>Hi</h1>"));

        Assert.Empty(violations);
    }

    [Fact]
    public void Violations_CarryTheLineNumber()
    {
        var violations = Lint(Page("<h1>Hi</h1>"), ".a { color: var(--color-text-primary); }\n.b {\n  color: #123456;\n}");

        var v = Assert.Single(violations);
        Assert.Equal(3, v.Line);
        Assert.Equal("mockup.css:3 [LiteralColor] color: #123456 is a literal color. Use var(--color-…) from tokens.css.", v.ToString());
    }
}
