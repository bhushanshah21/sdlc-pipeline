using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Orchestrator.Projects;

namespace Factory.Orchestrator.Design;

/// <summary>What a token holds. Matches the W3C Design Tokens Community Group "$type" names the factory supports.</summary>
public enum DesignTokenType { Color, Dimension, FontFamily, FontWeight, Number, Shadow, Duration }

/// <summary>Who a contrast pair is for: body text (4.5:1), large text 18pt+ or 14pt bold (3:1), or UI parts such as borders and focus rings (3:1).</summary>
public enum ContrastUse { Text, LargeText, Ui }

/// <summary>
/// One design token, e.g. <c>color.brand.primary</c> = <c>#0b5cad</c>, emitted as the CSS variable
/// <c>--color-brand-primary</c>. An alias (<c>{color.brand.primary}</c>) keeps <see cref="AliasOf"/> and becomes
/// <c>var(--color-brand-primary)</c> in CSS, so changing the original changes every alias.
/// </summary>
public sealed record DesignToken(string Name, DesignTokenType Type, string Value, string? AliasOf, string? Description)
{
    /// <summary>The group the token sits in: "color.brand" for "color.brand.primary".</summary>
    public string Group => Name.Contains('.', StringComparison.Ordinal) ? Name[..Name.LastIndexOf('.')] : Name;

    public string CssVariable => DesignTokenNames.CssVariable(Name);
}

/// <summary>A pair of color tokens that must meet WCAG 2.1 AA contrast.</summary>
public sealed record ContrastCheck(string Foreground, string Background, ContrastUse Use);

/// <summary>A checked pair: the ratio, what WCAG 2.1 AA asks for this use, and whether it passes.</summary>
public sealed record ContrastResult(ContrastCheck Check, string ForegroundValue, string BackgroundValue, double Ratio, double Required)
{
    public bool Passes => Math.Round(Ratio, 2) >= Required;

    public string RatioText => Ratio.ToString("0.00", CultureInfo.InvariantCulture) + ":1";

    public string RequiredText => Required.ToString("0.#", CultureInfo.InvariantCulture) + ":1";
}

/// <summary>A parsed, fully resolved tokens file.</summary>
public sealed record DesignTokenSet(IReadOnlyList<DesignToken> Tokens, IReadOnlyList<ContrastCheck> ContrastChecks, string Sha256)
{
    private readonly Dictionary<string, DesignToken> _byName = Tokens.ToDictionary(t => t.Name, StringComparer.Ordinal);

    public DesignToken? Find(string name) => _byName.GetValueOrDefault(name);

    public bool Contains(string name) => _byName.ContainsKey(name);

    /// <summary>The literal value after following aliases, e.g. "#0b5cad" for an alias of color.brand.primary.</summary>
    public string Resolve(string name)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var token = _byName[name];
        while (token.AliasOf is { } next)
        {
            if (!seen.Add(token.Name))
            {
                throw new InvalidDataException($"Token '{name}' is part of an alias loop.");
            }

            token = _byName[next];
        }

        return token.Value;
    }

    public IEnumerable<DesignToken> OfType(DesignTokenType type) => Tokens.Where(t => t.Type == type);

    /// <summary>Every CSS variable the tokens define, e.g. --color-brand-primary.</summary>
    public IReadOnlySet<string> CssVariables => Tokens.Select(t => t.CssVariable).ToHashSet(StringComparer.Ordinal);

    /// <summary>Runs every contrast pair. Pairs that name a missing or non-color token were already rejected by the parser.</summary>
    public IReadOnlyList<ContrastResult> CheckContrast() => ContrastChecks.Select(c =>
    {
        var fg = Resolve(c.Foreground);
        var bg = Resolve(c.Background);
        return new ContrastResult(c, fg, bg, ColorContrast.Ratio(fg, bg), ColorContrast.Required(c.Use));
    }).ToList();
}

/// <summary>The outcome of reading a tokens file: the tokens, or every problem found (never both silently).</summary>
public sealed record DesignTokenParseResult(DesignTokenSet? Tokens, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public bool Succeeded => Tokens is not null && Errors.Count == 0;
}

public static partial class DesignTokenNames
{
    /// <summary>"color.brand.primary" -> "--color-brand-primary".</summary>
    public static string CssVariable(string name) => "--" + name.Replace('.', '-');

    public static bool IsValidSegment(string segment) => SegmentPattern().IsMatch(segment);

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex SegmentPattern();
}

/// <summary>
/// Reads design/tokens.json: nested groups whose leaves are <c>{ "$value": ..., "$type": ..., "$description": ... }</c>
/// (the W3C Design Tokens Community Group format), with <c>$type</c> inherited from the enclosing group and aliases
/// written as <c>"{color.brand.primary}"</c>. The top-level <c>$contrast</c> array lists the pairs to check against WCAG AA.
/// The file is project data: values that could break out of CSS or HTML (<c>; { } &lt; &gt;</c>) are refused.
/// </summary>
public static partial class DesignTokenParser
{
    public const int MaxFileBytes = 256 * 1024;
    public const int MaxTokens = 1000;
    private const int MaxDepth = 8;

    public static DesignTokenParseResult Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var errors = new List<string>();
        var warnings = new List<string>();
        if (json.Length > MaxFileBytes)
        {
            return new(null, [$"The tokens file is larger than {MaxFileBytes / 1024} KB."], warnings);
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            return new(null, [$"The tokens file is not valid JSON: {ex.Message}"], warnings);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new(null, ["The tokens file must be a JSON object of token groups."], warnings);
            }

            var raw = new List<(string Name, DesignTokenType Type, JsonElement Value, string? Description)>();
            var contrast = new List<(JsonElement Element, int Index)>();
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "$contrast" when property.Value.ValueKind == JsonValueKind.Array:
                        contrast.AddRange(property.Value.EnumerateArray().Select((e, i) => (e.Clone(), i)));
                        break;
                    case "$contrast":
                        errors.Add("$contrast must be an array of { \"foreground\", \"background\", \"use\" } pairs.");
                        break;
                    case "$description" or "$schema" or "$extensions":
                        break;
                    default:
                        Walk(property.Name, property.Value, null, 1, raw, errors);
                        break;
                }
            }

            if (raw.Count > MaxTokens)
            {
                errors.Add($"The file defines {raw.Count} tokens; the limit is {MaxTokens}.");
            }

            var tokens = new List<DesignToken>();
            foreach (var (name, type, value, description) in raw)
            {
                if (TryReadValue(name, type, value, errors, out var text, out var alias))
                {
                    tokens.Add(new DesignToken(name, type, text, alias, description));
                }
            }

            var byName = tokens.ToDictionary(t => t.Name, StringComparer.Ordinal);
            foreach (var token in tokens.Where(t => t.AliasOf is not null))
            {
                CheckAlias(token, byName, errors);
            }

            var checks = new List<ContrastCheck>();
            foreach (var (element, index) in contrast)
            {
                if (TryReadContrast(element, index, byName, errors, out var check))
                {
                    checks.Add(check);
                }
            }

            if (tokens.All(t => t.Type != DesignTokenType.Color))
            {
                errors.Add("The file defines no color tokens.");
            }

            if (checks.Count == 0 && errors.Count == 0)
            {
                warnings.Add("No $contrast pairs are listed, so no color pair is checked against WCAG AA.");
            }

            if (errors.Count > 0)
            {
                return new(null, errors, warnings);
            }

            var set = new DesignTokenSet(tokens, checks, AssetFile.Hash(json));
            foreach (var failed in set.CheckContrast().Where(r => !r.Passes))
            {
                warnings.Add($"{failed.Check.Foreground} on {failed.Check.Background} is {failed.RatioText}; WCAG 2.1 AA asks for {failed.RequiredText} ({Describe(failed.Check.Use)}).");
            }

            return new(set, errors, warnings);
        }
    }

    public static string Describe(ContrastUse use) => use switch
    {
        ContrastUse.Text => "body text",
        ContrastUse.LargeText => "large text",
        _ => "UI part",
    };

    private static void Walk(string name, JsonElement node, DesignTokenType? inherited, int depth,
        List<(string, DesignTokenType, JsonElement, string?)> raw, List<string> errors)
    {
        var segment = name[(name.LastIndexOf('.') + 1)..];
        if (!DesignTokenNames.IsValidSegment(segment))
        {
            errors.Add($"'{name}': token and group names use lower-case letters, digits and dashes (e.g. primary-hover).");
            return;
        }

        if (node.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"'{name}': expected a group object or a token with \"$value\".");
            return;
        }

        if (depth > MaxDepth)
        {
            errors.Add($"'{name}': groups are nested more than {MaxDepth} levels deep.");
            return;
        }

        var type = inherited;
        if (node.TryGetProperty("$type", out var typeElement))
        {
            if (TryParseType(typeElement, out var parsed))
            {
                type = parsed;
            }
            else
            {
                errors.Add($"'{name}': unknown $type {typeElement}. Use color, dimension, fontFamily, fontWeight, number, shadow or duration.");
                return;
            }
        }

        if (node.TryGetProperty("$value", out var value))
        {
            if (type is null)
            {
                errors.Add($"'{name}': no $type on the token or any group above it.");
                return;
            }

            var description = node.TryGetProperty("$description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            if (description is not null && UnsafeText().IsMatch(description))
            {
                errors.Add($"'{name}': $description may not contain < or >.");
                return;
            }

            raw.Add((name, type.Value, value.Clone(), description));
            return;
        }

        foreach (var child in node.EnumerateObject())
        {
            if (child.Name.StartsWith('$'))
            {
                continue;
            }

            Walk($"{name}.{child.Name}", child.Value, type, depth + 1, raw, errors);
        }
    }

    private static bool TryParseType(JsonElement element, out DesignTokenType type)
    {
        type = default;
        return element.ValueKind == JsonValueKind.String && element.GetString() switch
        {
            "color" => Set(DesignTokenType.Color, out type),
            "dimension" => Set(DesignTokenType.Dimension, out type),
            "fontFamily" => Set(DesignTokenType.FontFamily, out type),
            "fontWeight" => Set(DesignTokenType.FontWeight, out type),
            "number" => Set(DesignTokenType.Number, out type),
            "shadow" => Set(DesignTokenType.Shadow, out type),
            "duration" => Set(DesignTokenType.Duration, out type),
            _ => false,
        };

        static bool Set(DesignTokenType value, out DesignTokenType type)
        {
            type = value;
            return true;
        }
    }

    private static bool TryReadValue(string name, DesignTokenType type, JsonElement value, List<string> errors, out string text, out string? alias)
    {
        text = "";
        alias = null;
        if (value.ValueKind == JsonValueKind.String && AliasPattern().Match(value.GetString()!) is { Success: true } match)
        {
            alias = match.Groups["name"].Value;
            text = value.GetString()!;
            return true;
        }

        string? problem = null;
        switch (type)
        {
            case DesignTokenType.Color:
                text = value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim().ToLowerInvariant() : "";
                problem = ColorContrast.TryParseHex(text, out _) ? null : "a color is a hex value such as #0b5cad, #fff or #0b5cad80, or an alias such as {color.brand.primary}";
                break;
            case DesignTokenType.Dimension:
                text = value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : value.ValueKind == JsonValueKind.Number && value.GetDouble() == 0 ? "0" : "";
                problem = DimensionPattern().IsMatch(text) ? null : "a dimension is a number with px, rem, em or % (e.g. 1rem, 8px), or 0";
                break;
            case DesignTokenType.FontFamily:
                var families = value.ValueKind switch
                {
                    JsonValueKind.String => [value.GetString()!],
                    JsonValueKind.Array => value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList(),
                    _ => new List<string>(),
                };
                problem = families.Count == 0 || families.Any(f => !FontNamePattern().IsMatch(f))
                    ? "a font family is a name or a list of names (letters, digits, spaces, dashes)"
                    : null;
                text = string.Join(", ", families.Select(QuoteFamily));
                break;
            case DesignTokenType.FontWeight:
                text = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
                problem = WeightPattern().IsMatch(text) ? null : "a font weight is 100 to 900 or normal/bold";
                break;
            case DesignTokenType.Number:
                text = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : "";
                problem = text.Length > 0 ? null : "a number token holds a JSON number, e.g. 1.5";
                break;
            case DesignTokenType.Duration:
                text = value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
                problem = DurationPattern().IsMatch(text) ? null : "a duration is a number with ms or s, e.g. 150ms";
                break;
            case DesignTokenType.Shadow:
                text = value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
                problem = text.Length is > 0 and <= 200 && !UnsafeCss().IsMatch(text) ? null : "a shadow is a CSS box-shadow value such as 0 1px 2px #0000001f";
                break;
        }

        if (problem is null && type != DesignTokenType.FontFamily && UnsafeCss().IsMatch(text))
        {
            problem = "values may not contain ; { } < > \\ or quotes outside font names";
        }

        if (problem is not null)
        {
            errors.Add($"'{name}' ({type}): {problem}. Found {Shorten(value.GetRawText())}.");
            return false;
        }

        return true;
    }

    private static void CheckAlias(DesignToken token, Dictionary<string, DesignToken> byName, List<string> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { token.Name };
        var current = token;
        while (current.AliasOf is { } next)
        {
            if (!byName.TryGetValue(next, out var target))
            {
                errors.Add($"'{token.Name}' points to '{next}', which is not defined.");
                return;
            }

            if (!seen.Add(target.Name))
            {
                errors.Add($"'{token.Name}' is part of an alias loop ({string.Join(" -> ", seen)} -> {target.Name}).");
                return;
            }

            if (target.Type != token.Type)
            {
                errors.Add($"'{token.Name}' is a {token.Type} but points to '{target.Name}', a {target.Type}.");
                return;
            }

            current = target;
        }
    }

    private static bool TryReadContrast(JsonElement element, int index, Dictionary<string, DesignToken> byName, List<string> errors, out ContrastCheck check)
    {
        check = null!;
        string? Text(string key) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var fg = Text("foreground");
        var bg = Text("background");
        var use = Text("use") ?? "text";
        if (fg is null || bg is null)
        {
            errors.Add($"$contrast[{index}] needs \"foreground\" and \"background\" token names.");
            return false;
        }

        foreach (var name in new[] { fg, bg })
        {
            if (!byName.TryGetValue(name, out var token))
            {
                errors.Add($"$contrast[{index}] names '{name}', which is not defined.");
                return false;
            }

            if (token.Type != DesignTokenType.Color)
            {
                errors.Add($"$contrast[{index}] names '{name}', which is not a color.");
                return false;
            }
        }

        ContrastUse? parsed = use switch
        {
            "text" => ContrastUse.Text,
            "large-text" => ContrastUse.LargeText,
            "ui" => ContrastUse.Ui,
            _ => null,
        };
        if (parsed is null)
        {
            errors.Add($"$contrast[{index}] has use '{use}'; use text, large-text or ui.");
            return false;
        }

        check = new ContrastCheck(fg, bg, parsed.Value);
        return true;
    }

    private static string QuoteFamily(string family)
    {
        var trimmed = family.Trim();
        return GenericFamilies.Contains(trimmed) || !trimmed.Contains(' ', StringComparison.Ordinal) ? trimmed : $"\"{trimmed}\"";
    }

    private static readonly HashSet<string> GenericFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        "serif", "sans-serif", "monospace", "cursive", "fantasy", "system-ui", "ui-sans-serif", "ui-serif", "ui-monospace", "ui-rounded",
    };

    private static string Shorten(string raw) => raw.Length <= 60 ? raw : raw[..60] + "…";

    [GeneratedRegex(@"^\{(?<name>[a-z0-9]+(?:-[a-z0-9]+)*(?:\.[a-z0-9]+(?:-[a-z0-9]+)*)+)\}$")]
    private static partial Regex AliasPattern();

    [GeneratedRegex(@"^(0|-?\d+(\.\d+)?(px|rem|em|%))$")]
    private static partial Regex DimensionPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 \-]{0,63}$")]
    private static partial Regex FontNamePattern();

    [GeneratedRegex(@"^([1-9]00|normal|bold)$")]
    private static partial Regex WeightPattern();

    [GeneratedRegex(@"^\d+(\.\d+)?(ms|s)$")]
    private static partial Regex DurationPattern();

    [GeneratedRegex(@"[;{}<>\\""']|/\*|\*/")]
    private static partial Regex UnsafeCss();

    [GeneratedRegex("[<>]")]
    private static partial Regex UnsafeText();
}
