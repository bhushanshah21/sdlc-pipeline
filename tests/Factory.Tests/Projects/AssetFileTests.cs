using Factory.Orchestrator.Projects;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Projects;

public sealed class AssetFileTests
{
    [Fact]
    public void Hash_IgnoresLineEndingsAndBom_SoAWindowsCheckoutMatches()
    {
        var unix = "---\nname: qa\nversion: 1.0.0\n---\nBody\n";
        var windows = "\uFEFF" + unix.Replace("\n", "\r\n", StringComparison.Ordinal);

        Assert.Equal(AssetFile.Hash(unix), AssetFile.Hash(windows));
        Assert.Equal(64, AssetFile.Hash(unix).Length);
        Assert.NotEqual(AssetFile.Hash(unix), AssetFile.Hash(unix + "x"));
    }

    [Theory]
    [InlineData("---\nname: qa\nversion: 1.2.3\ndescription: x\n---\nbody", "1.2.3")]
    [InlineData("---\r\nversion: \"2.0.0-beta.1\"\r\npaths:\r\n  - \"**/*.sql\"\r\n---\r\n", "2.0.0-beta.1")]
    [InlineData("<!-- factory-template: claude-md, version: 1.4.0 -->\n# Rules", "1.4.0")]
    [InlineData("---\nname: qa\n---\nversion: 9.9.9 in the body does not count", null)]
    [InlineData("{ \"$schema\": \"x\" }", null)]
    public void ReadVersion_FromFrontmatterOrLeadingComment(string text, string? expected) =>
        Assert.Equal(expected, AssetFile.ReadVersion(text));

    [Fact]
    public void ReadName_FromAgentFrontmatter() =>
        Assert.Equal("reviewer-security", AssetFile.ReadName("---\nname: reviewer-security\nversion: 1.0.0\n---\n"));

    [Theory]
    [InlineData("1.0.0", "1.0.1", -1)]
    [InlineData("1.10.0", "1.9.9", 1)]
    [InlineData("2.0.0", "2.0.0", 0)]
    [InlineData(null, "0.0.1", -1)]
    [InlineData("1.0", "1.0.0", 0)]
    public void CompareVersions_IsNumericPerPart(string? a, string? b, int sign) =>
        Assert.Equal(sign, Math.Sign(AssetFile.CompareVersions(a, b)));

    [Theory]
    [InlineData(".claude/agents/qa.md", AssetKind.Agent)]
    [InlineData(".claude/rules/blazor.md", AssetKind.Rule)]
    [InlineData("CLAUDE.md", AssetKind.Instructions)]
    [InlineData(".sdlc/schemas/02_plan.schema.json", AssetKind.Schema)]
    [InlineData("backlog/README.md", AssetKind.Other)]
    public void KindOf_ClassifiesProjectPaths(string path, AssetKind kind) => Assert.Equal(kind, AssetFile.KindOf(path));

    [Fact]
    public void EveryMasterAgentAndRule_DeclaresASemanticVersion_AndAgentNamesMatchTheirFiles()
    {
        var templates = Path.Combine(RepoPaths.Root, "templates", "project");
        var agents = Directory.GetFiles(Path.Combine(templates, ".claude", "agents"), "*.md");
        var rules = Directory.GetFiles(Path.Combine(templates, ".claude", "rules"), "*.md");

        Assert.Equal(9, agents.Length);
        foreach (var file in agents.Concat(rules).Append(Path.Combine(templates, "CLAUDE.md")))
        {
            var text = File.ReadAllText(file);
            Assert.True(AssetFile.ReadVersion(text) is not null, $"{file} has no version line; bump it on every change.");
        }

        foreach (var agent in agents)
        {
            Assert.Equal(Path.GetFileNameWithoutExtension(agent), AssetFile.ReadName(File.ReadAllText(agent)));
        }
    }

    [Fact]
    public void MasterAgents_NoLongerReferToTheOldWorkspaceFolder()
    {
        var templates = Path.Combine(RepoPaths.Root, "templates", "project");
        foreach (var file in Directory.GetFiles(templates, "*.md", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("workspace/", text, StringComparison.Ordinal);
            Assert.DoesNotContain("SampleSales.sln", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheFactoryRoot_HoldsNoAgentsBacklogOrWorkspace_AnyMore()
    {
        // Checked by files, not folders: git can leave an empty folder behind after a pull.
        Assert.Empty(Files(".claude", "agents"));
        Assert.Empty(Files("workspace"));
        Assert.Empty(Files("backlog"));
        Assert.True(File.Exists(Path.Combine(RepoPaths.Root, "examples", "SampleSales", "SampleSales.sln")));
    }

    private static string[] Files(params string[] parts)
    {
        var dir = Path.Combine([RepoPaths.Root, .. parts]);
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories) : [];
    }

    [Fact]
    public void FactoryVersion_ComesFromTheAssembly()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+$", FactoryVersion.Current);
        Assert.StartsWith(FactoryVersion.Current, FactoryVersion.Build, StringComparison.Ordinal);
    }
}
