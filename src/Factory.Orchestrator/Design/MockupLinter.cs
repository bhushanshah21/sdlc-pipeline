using System.Text.RegularExpressions;

namespace Factory.Orchestrator.Design;

public enum MockupRule
{
    /// <summary>A hex, rgb(), hsl() or named color instead of var(--color-…).</summary>
    LiteralColor,

    /// <summary>A font family written out instead of var(--font-family-…).</summary>
    LiteralFont,

    /// <summary>var(--x) where --x is neither a token nor defined in the mockup's own CSS.</summary>
    UnknownToken,

    /// <summary>A link, image, script or stylesheet outside the mockup folder.</summary>
    ExternalResource,

    /// <summary>iframe, object, embed, base, font tags or color attributes.</summary>
    ForbiddenMarkup,

    /// <summary>A screen does not link tokens.css.</summary>
    MissingTokensLink,

    /// <summary>A screen listed in 02_design.json has no file.</summary>
    MissingScreen,

    /// <summary>A file type other than .html, .css and .svg, or a file that is too large.</summary>
    UnsupportedFile,
}

/// <summary>One problem in a mockup, with the file (relative to the revision folder) and line.</summary>
public sealed record MockupViolation(string File, int Line, MockupRule Rule, string Message)
{
    public override string ToString() => $"{File}:{Line} [{Rule}] {Message}";
}

/// <summary>
/// Checks that mockups use only the project's design tokens: every color and font family through
/// <c>var(--…)</c>, every variable defined, and nothing loaded from outside the mockup folder. Runs on .html, .css
/// and .svg files written by the Designer Agent, after each attempt; violations go back to the agent.
/// The generated files (tokens.css, styles.html, index.html) and the audit/ folder are skipped.
/// </summary>
public static partial class MockupLinter
{
    public const int MaxFileBytes = 512 * 1024;
    public const int MaxFiles = 100;
    public const int MaxViolations = 50;

    private static readonly string[] Generated = [DesignTokenCss.FileName, DesignStyleSheet.FileName, DesignIndexPage.FileName];

    public static IReadOnlyList<MockupViolation> Lint(string revisionDirectory, DesignTokenSet tokens, IEnumerable<string> screenFiles)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(screenFiles);
        var root = Path.GetFullPath(revisionDirectory);
        var violations = new List<MockupViolation>();
        var files = Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
                .Where(f => !f.StartsWith("audit/", StringComparison.Ordinal) && !Generated.Contains(f, StringComparer.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToList()
            : [];

        var screens = screenFiles.ToHashSet(StringComparer.Ordinal);
        foreach (var missing in screens.Where(s => !files.Contains(s, StringComparer.Ordinal)))
        {
            violations.Add(new(missing, 0, MockupRule.MissingScreen, "02_design.json lists this screen, but the file was not written."));
        }

        if (files.Count > MaxFiles)
        {
            violations.Add(new(".", 0, MockupRule.UnsupportedFile, $"{files.Count} files; a design revision may hold at most {MaxFiles}."));
            return violations;
        }

        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var full = Path.Combine(root, file);
            var info = new FileInfo(full);
            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (info.LinkTarget is not null)
            {
                violations.Add(new(file, 0, MockupRule.UnsupportedFile, "Symbolic links are not allowed in mockups."));
            }
            else if (extension is not (".html" or ".css" or ".svg"))
            {
                violations.Add(new(file, 0, MockupRule.UnsupportedFile, "Only .html, .css and .svg files belong in a mockup; put scripts inline in the page."));
            }
            else if (info.Length > MaxFileBytes)
            {
                violations.Add(new(file, 0, MockupRule.UnsupportedFile, $"Larger than {MaxFileBytes / 1024} KB."));
            }
            else
            {
                sources[file] = File.ReadAllText(full);
            }
        }

        // Custom properties the mockups define themselves (e.g. --card-gap: var(--space-4)) count as known.
        var defined = new HashSet<string>(tokens.CssVariables, StringComparer.Ordinal);
        foreach (var (file, text) in sources)
        {
            foreach (var block in CssBlocks(text, Path.GetExtension(file).ToLowerInvariant()))
            {
                foreach (Match m in CustomPropertyDefinition().Matches(block.Text))
                {
                    defined.Add(m.Groups["name"].Value);
                }
            }
        }

        foreach (var (file, text) in sources)
        {
            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension is ".html" or ".svg")
            {
                CheckMarkup(file, text, extension, screens.Contains(file), violations);
            }

            foreach (var block in CssBlocks(text, extension))
            {
                CheckCss(file, text, block, defined, violations);
            }

            if (violations.Count >= MaxViolations)
            {
                break;
            }
        }

        return violations.Take(MaxViolations).ToList();
    }

    /// <summary>A piece of CSS inside a file: the whole of a .css file, a &lt;style&gt; block, or a style="" attribute.</summary>
    private sealed record CssBlock(string Text, int Offset, bool IsDeclarationList);

    private static IEnumerable<CssBlock> CssBlocks(string text, string extension)
    {
        if (extension == ".css")
        {
            yield return new CssBlock(text, 0, false);
            yield break;
        }

        foreach (Match m in StyleElement().Matches(text))
        {
            yield return new CssBlock(m.Groups["css"].Value, m.Groups["css"].Index, false);
        }

        foreach (Match m in StyleAttribute().Matches(text))
        {
            yield return new CssBlock(m.Groups["css"].Value, m.Groups["css"].Index, true);
        }

        foreach (Match m in SvgPaintAttribute().Matches(text))
        {
            yield return new CssBlock($"{m.Groups["attr"].Value}: {m.Groups["value"].Value}", m.Index, true);
        }
    }

    private static void CheckCss(string file, string text, CssBlock block, HashSet<string> defined, List<MockupViolation> violations)
    {
        var css = StripComments(block.Text);
        foreach (var (property, value, offset) in Declarations(css, block.IsDeclarationList))
        {
            var line = LineOf(text, block.Offset + offset);
            var prop = property.Trim().ToLowerInvariant();
            var bare = Strings().Replace(UrlFunction().Replace(value, "url()"), "\"\"");

            foreach (Match v in VarReference().Matches(bare))
            {
                var name = v.Groups["name"].Value;
                if (!defined.Contains(name))
                {
                    violations.Add(new(file, line, MockupRule.UnknownToken, $"{prop}: var({name}) is not a design token. Use one listed in tokens.css."));
                }
            }

            var withoutVars = VarReference().Replace(bare, "var()");
            if (HexColor().Match(withoutVars) is { Success: true } hex)
            {
                violations.Add(new(file, line, MockupRule.LiteralColor, $"{prop}: {hex.Value} is a literal color. Use var(--color-…) from tokens.css."));
            }
            else if (ColorFunction().Match(withoutVars) is { Success: true } fn)
            {
                violations.Add(new(file, line, MockupRule.LiteralColor, $"{prop}: {fn.Groups["fn"].Value}() is a literal color. Use var(--color-…) from tokens.css."));
            }
            else if (IsColorBearing(prop)
                     && Words().Matches(withoutVars).Select(w => w.Value.ToLowerInvariant()).FirstOrDefault(NamedColors.Contains) is { } named)
            {
                violations.Add(new(file, line, MockupRule.LiteralColor, $"{prop}: '{named}' is a literal color. Use var(--color-…) from tokens.css."));
            }

            if (prop is "font-family" && !OnlyVarsOrKeywords(withoutVars))
            {
                violations.Add(new(file, line, MockupRule.LiteralFont, $"font-family: {value.Trim()} names a font. Use var(--font-family-…)."));
            }
            else if (prop is "font" && !OnlyVarsOrKeywords(withoutVars))
            {
                violations.Add(new(file, line, MockupRule.LiteralFont, "The font shorthand names a font. Set font-family, font-size and font-weight from tokens instead."));
            }

            if (ExternalUrl().IsMatch(value))
            {
                violations.Add(new(file, line, MockupRule.ExternalResource, $"{prop} loads a file from outside the mockup folder."));
            }
        }

        foreach (Match import in ImportRule().Matches(css))
        {
            if (ExternalUrl().IsMatch(import.Value))
            {
                violations.Add(new(file, LineOf(text, block.Offset + import.Index), MockupRule.ExternalResource, "@import loads a stylesheet from outside the mockup folder."));
            }
        }
    }

    private static void CheckMarkup(string file, string text, string extension, bool isScreen, List<MockupViolation> violations)
    {
        foreach (Match m in ForbiddenElement().Matches(text))
        {
            violations.Add(new(file, LineOf(text, m.Index), MockupRule.ForbiddenMarkup, $"<{m.Groups["tag"].Value.ToLowerInvariant()}> is not allowed in a mockup."));
        }

        foreach (Match m in ColorAttribute().Matches(text))
        {
            violations.Add(new(file, LineOf(text, m.Index), MockupRule.ForbiddenMarkup, $"The {m.Groups["attr"].Value.ToLowerInvariant()} attribute sets a color. Use a class and var(--color-…)."));
        }

        foreach (Match m in ResourceAttribute().Matches(text))
        {
            var url = m.Groups["url"].Value.Trim();
            if (ExternalUrl().IsMatch(url) || url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add(new(file, LineOf(text, m.Index), MockupRule.ExternalResource,
                    $"{m.Groups["attr"].Value.ToLowerInvariant()}=\"{Shorten(url)}\" points outside the mockup folder. Link other screens with relative paths."));
            }
        }

        foreach (Match m in ScriptElement().Matches(text))
        {
            if (m.Groups["attrs"].Value.Contains("src", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add(new(file, LineOf(text, m.Index), MockupRule.ExternalResource, "Scripts must be inline; <script src> is not allowed."));
            }

            if (ScriptColor().Match(m.Groups["js"].Value) is { Success: true } color)
            {
                violations.Add(new(file, LineOf(text, m.Groups["js"].Index + color.Index), MockupRule.LiteralColor,
                    "The script sets a literal color. Toggle a class whose CSS uses var(--color-…)."));
            }
        }

        if (extension == ".html" && isScreen && !TokensLink().IsMatch(text))
        {
            violations.Add(new(file, 1, MockupRule.MissingTokensLink, "The screen does not link tokens.css (<link rel=\"stylesheet\" href=\"../tokens.css\">)."));
        }
    }

    /// <summary>Every "property: value" pair, with its offset in <paramref name="css"/>. Only innermost { } blocks hold declarations.</summary>
    private static IEnumerable<(string Property, string Value, int Offset)> Declarations(string css, bool isDeclarationList)
    {
        var bodies = new List<(int Start, int End)>();
        if (isDeclarationList)
        {
            bodies.Add((0, css.Length));
        }
        else
        {
            var stack = new Stack<(int Start, bool HasChild)>();
            for (var i = 0; i < css.Length; i++)
            {
                if (css[i] == '{')
                {
                    if (stack.Count > 0)
                    {
                        var top = stack.Pop();
                        stack.Push((top.Start, true));
                    }

                    stack.Push((i + 1, false));
                }
                else if (css[i] == '}' && stack.Count > 0)
                {
                    var (start, hasChild) = stack.Pop();
                    if (!hasChild)
                    {
                        bodies.Add((start, i));
                    }
                }
            }
        }

        foreach (var (start, end) in bodies)
        {
            var position = start;
            foreach (var part in css[start..end].Split(';'))
            {
                var colon = part.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0)
                {
                    var property = part[..colon];
                    if (PropertyName().IsMatch(property.Trim()))
                    {
                        yield return (property, part[(colon + 1)..], position + (part.Length - part.TrimStart().Length));
                    }
                }

                position += part.Length + 1;
            }
        }
    }

    private static bool IsColorBearing(string property) =>
        property.StartsWith("--", StringComparison.Ordinal) || property.Contains("color", StringComparison.Ordinal) || property is "background" or "border"
            or "border-top" or "border-right" or "border-bottom" or "border-left" or "border-block" or "border-inline" or "outline" or "fill" or "stroke"
            or "box-shadow" or "text-shadow" or "text-decoration" or "column-rule" or "stop-color" or "flood-color" or "lighting-color";

    private static bool OnlyVarsOrKeywords(string value) =>
        Words().Matches(VarReference().Replace(value, " ")).Select(w => w.Value.ToLowerInvariant())
            .All(w => w is "var" or "inherit" or "initial" or "unset" or "revert" or "important");

    private static string StripComments(string css) => CssComment().Replace(css, m => new string(' ', m.Length));

    private static int LineOf(string text, int index) => 1 + text.AsSpan(0, Math.Clamp(index, 0, text.Length)).Count('\n');

    private static string Shorten(string value) => value.Length <= 60 ? value : value[..60] + "…";

    /// <summary>The 148 CSS named colors (CSS Color Module Level 4). transparent and currentcolor are allowed.</summary>
    private static readonly HashSet<string> NamedColors = new(StringComparer.Ordinal)
    {
        "aliceblue", "antiquewhite", "aqua", "aquamarine", "azure", "beige", "bisque", "black", "blanchedalmond", "blue", "blueviolet", "brown",
        "burlywood", "cadetblue", "chartreuse", "chocolate", "coral", "cornflowerblue", "cornsilk", "crimson", "cyan", "darkblue", "darkcyan",
        "darkgoldenrod", "darkgray", "darkgreen", "darkgrey", "darkkhaki", "darkmagenta", "darkolivegreen", "darkorange", "darkorchid", "darkred",
        "darksalmon", "darkseagreen", "darkslateblue", "darkslategray", "darkslategrey", "darkturquoise", "darkviolet", "deeppink", "deepskyblue",
        "dimgray", "dimgrey", "dodgerblue", "firebrick", "floralwhite", "forestgreen", "fuchsia", "gainsboro", "ghostwhite", "gold", "goldenrod",
        "gray", "green", "greenyellow", "grey", "honeydew", "hotpink", "indianred", "indigo", "ivory", "khaki", "lavender", "lavenderblush",
        "lawngreen", "lemonchiffon", "lightblue", "lightcoral", "lightcyan", "lightgoldenrodyellow", "lightgray", "lightgreen", "lightgrey",
        "lightpink", "lightsalmon", "lightseagreen", "lightskyblue", "lightslategray", "lightslategrey", "lightsteelblue", "lightyellow", "lime",
        "limegreen", "linen", "magenta", "maroon", "mediumaquamarine", "mediumblue", "mediumorchid", "mediumpurple", "mediumseagreen",
        "mediumslateblue", "mediumspringgreen", "mediumturquoise", "mediumvioletred", "midnightblue", "mintcream", "mistyrose", "moccasin",
        "navajowhite", "navy", "oldlace", "olive", "olivedrab", "orange", "orangered", "orchid", "palegoldenrod", "palegreen", "paleturquoise",
        "palevioletred", "papayawhip", "peachpuff", "peru", "pink", "plum", "powderblue", "purple", "rebeccapurple", "red", "rosybrown",
        "royalblue", "saddlebrown", "salmon", "sandybrown", "seagreen", "seashell", "sienna", "silver", "skyblue", "slateblue", "slategray",
        "slategrey", "snow", "springgreen", "steelblue", "tan", "teal", "thistle", "tomato", "turquoise", "violet", "wheat", "white", "whitesmoke",
        "yellow", "yellowgreen",
    };

    [GeneratedRegex(@"<style\b[^>]*>(?<css>.*?)</style\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex StyleElement();

    [GeneratedRegex(@"\sstyle\s*=\s*(?:""(?<css>[^""]*)""|'(?<css>[^']*)')", RegexOptions.IgnoreCase)]
    private static partial Regex StyleAttribute();

    [GeneratedRegex(@"\s(?<attr>fill|stroke|stop-color|flood-color|lighting-color|color)\s*=\s*(?:""(?<value>[^""]*)""|'(?<value>[^']*)')", RegexOptions.IgnoreCase)]
    private static partial Regex SvgPaintAttribute();

    [GeneratedRegex(@"<script\b(?<attrs>[^>]*)>(?<js>.*?)</script\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptElement();

    [GeneratedRegex(@"<(?<tag>iframe|object|embed|base|font|frame|frameset|applet|portal)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ForbiddenElement();

    [GeneratedRegex(@"<[a-z][^>]*\s(?<attr>bgcolor|text|link|vlink|alink)\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex ColorAttribute();

    [GeneratedRegex(@"\s(?<attr>src|href|srcset|action|formaction|poster|data|xlink:href)\s*=\s*(?:""(?<url>[^""]*)""|'(?<url>[^']*)'|(?<url>[^\s>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex ResourceAttribute();

    [GeneratedRegex(@"<link\b[^>]*href\s*=\s*[""'](?:\.\./|\./)*tokens\.css[""']", RegexOptions.IgnoreCase)]
    private static partial Regex TokensLink();

    [GeneratedRegex(@"(?:^|[\s(""',])(?:https?:|ftp:|data:|file:|//)", RegexOptions.IgnoreCase)]
    private static partial Regex ExternalUrl();

    [GeneratedRegex(@"@import\b[^;]*;", RegexOptions.IgnoreCase)]
    private static partial Regex ImportRule();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CssComment();

    [GeneratedRegex(@"""[^""]*""|'[^']*'")]
    private static partial Regex Strings();

    [GeneratedRegex(@"url\([^)]*\)", RegexOptions.IgnoreCase)]
    private static partial Regex UrlFunction();

    [GeneratedRegex(@"var\(\s*(?<name>--[A-Za-z0-9_-]+)")]
    private static partial Regex VarReference();

    [GeneratedRegex(@"(?<![\w-])(?<name>--[A-Za-z0-9_-]+)\s*:")]
    private static partial Regex CustomPropertyDefinition();

    [GeneratedRegex(@"#[0-9a-fA-F]{3,8}(?![0-9a-zA-Z_-])")]
    private static partial Regex HexColor();

    [GeneratedRegex(@"(?<![\w-])(?<fn>rgba?|hsla?|hwb|lab|lch|oklab|oklch|color|color-mix|light-dark)\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex ColorFunction();

    [GeneratedRegex(@"[A-Za-z][A-Za-z-]*")]
    private static partial Regex Words();

    [GeneratedRegex(@"^-{0,2}[A-Za-z][A-Za-z0-9-]*$")]
    private static partial Regex PropertyName();

    [GeneratedRegex(@"[""'`]\s*(?:#[0-9a-fA-F]{3,8}\b|rgba?\(|hsla?\()", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptColor();
}
