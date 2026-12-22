using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Design;

// Design tokens for a project repository:
//   dotnet run --project tools/Factory.DesignTokens -- check <project folder or tokens.json>
//   dotnet run --project tools/Factory.DesignTokens -- build <project folder>
//   dotnet run --project tools/Factory.DesignTokens -- init  <project folder>
// check: validates design/tokens.json and prints every contrast pair; exit 1 on an error or a failing pair (for CI).
// build: check, then regenerate design/tokens.css and design/styles.html.
// init:  copy the factory default into a project that has no design/tokens.json (never overwrites), then build.
if (args.Length != 2 || args[0] is not ("check" or "build" or "init"))
{
    Console.Error.WriteLine("Usage: Factory.DesignTokens (check | build | init) <project folder | tokens.json>");
    return 2;
}

var target = Path.GetFullPath(args[1]);
var cancel = CancellationToken.None;
try
{
    if (args[0] == "init")
    {
        var factoryRoot = FactoryPaths.DiscoverRepositoryRoot(AppContext.BaseDirectory)
                          ?? FactoryPaths.DiscoverRepositoryRoot(Directory.GetCurrentDirectory())
                          ?? throw new InvalidOperationException("Run this from inside the factory repository.");
        var seeded = await DesignTokenStore.SeedAsync(target, DesignTokenStore.DefaultTokensPath(factoryRoot), cancel);
        Console.WriteLine(seeded.Count == 0
            ? $"{DesignTokenStore.TokensRelativePath} already exists in {target}; nothing was changed."
            : string.Join(Environment.NewLine, seeded.Select(c => $"{c.Action,-10} {c.Path}")));
        return 0;
    }

    var file = File.Exists(target) ? target : DesignTokenStore.TokensPath(target);
    if (!File.Exists(file))
    {
        Console.Error.WriteLine($"No tokens file at {file}. Run 'init' first.");
        return 2;
    }

    var result = DesignTokenParser.Parse(await File.ReadAllTextAsync(file, cancel));
    foreach (var error in result.Errors)
    {
        Console.Error.WriteLine($"error: {error}");
    }

    if (result.Tokens is not { } tokens || !result.Succeeded)
    {
        return 1;
    }

    var contrast = tokens.CheckContrast();
    Console.WriteLine($"{tokens.Tokens.Count} tokens, {contrast.Count} contrast pairs ({file}).");
    foreach (var r in contrast)
    {
        Console.WriteLine($"  {(r.Passes ? "pass" : "FAIL")}  {r.RatioText,8} (needs {r.RequiredText})  {r.Check.Foreground} on {r.Check.Background}");
    }

    foreach (var warning in result.Warnings.Where(w => !w.Contains("WCAG 2.1 AA asks", StringComparison.Ordinal)))
    {
        Console.WriteLine($"warning: {warning}");
    }

    if (args[0] == "build")
    {
        if (File.Exists(target))
        {
            Console.Error.WriteLine("build takes the project folder, not the tokens file.");
            return 2;
        }

        foreach (var change in await DesignTokenStore.BuildAsync(target, cancel))
        {
            Console.WriteLine($"{change.Action,-10} {change.Path}");
        }
    }

    return contrast.Any(r => !r.Passes) ? 1 : 0;
}
catch (InvalidDataException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
