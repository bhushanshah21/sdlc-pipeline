using Factory.Contracts.Intake;
using Factory.Orchestrator.Intake;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Intake;

public sealed class MarkdownIntakeProviderTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly MarkdownIntakeProvider _provider;

    public MarkdownIntakeProviderTests()
    {
        File.Copy(RepoPaths.SampleBacklog("FEAT-001.md"), _dir.Combine("FEAT-001.md"));
        File.Copy(RepoPaths.SampleBacklog("BUG-001.md"), _dir.Combine("BUG-001.md"));
        _provider = new MarkdownIntakeProvider(_dir.Path);
    }

    public void Dispose()
    {
        _provider.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public void Parse_ReadsFrontmatterFieldsAndBody_FromSampleFeature()
    {
        var content = File.ReadAllText(RepoPaths.SampleBacklog("FEAT-001.md"));

        var result = MarkdownBacklogParser.Parse(content, "backlog/FEAT-001.md");

        Assert.True(result.Success, result.Error);
        var item = result.Item!;
        Assert.Equal("FEAT-001", item.Id);
        Assert.Equal("feature", item.Type);
        Assert.Equal("high", item.Priority);
        Assert.Equal(BacklogStatus.Pending, item.Status);
        Assert.Equal("Add region filter and monthly totals to the Sales page", item.Title);
        Assert.Equal("markdown", item.Source);
        Assert.Equal("backlog/FEAT-001.md", item.SourceReference);
        Assert.StartsWith("# Add region filter", item.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("---", item.Description.Split('\n')[0], StringComparison.Ordinal);
        Assert.Equal("Sales Operations", item.Metadata["requested_by"]);
    }

    [Fact]
    public void Parse_ReadsSampleBug()
    {
        var result = MarkdownBacklogParser.Parse(File.ReadAllText(RepoPaths.SampleBacklog("BUG-001.md")), "backlog/BUG-001.md");

        Assert.True(result.Success, result.Error);
        Assert.Equal("BUG-001", result.Item!.Id);
        Assert.Equal("bug", result.Item.Type);
        Assert.Equal("medium", result.Item.Priority);
    }

    [Fact]
    public void Parse_HandlesWindowsLineEndingsAndByteOrderMark()
    {
        var content = "\uFEFF---\r\nid: CHORE-9\r\ntype: Chore\r\npriority: LOW\r\nstatus: pending\r\n---\r\n# Tidy logs\r\nBody\r\n";

        var result = MarkdownBacklogParser.Parse(content, "x.md");

        Assert.True(result.Success, result.Error);
        Assert.Equal("chore", result.Item!.Type);
        Assert.Equal("low", result.Item.Priority);
        Assert.Equal("Tidy logs", result.Item.Title);
    }

    [Fact]
    public void Parse_FallsBackToIdWhenThereIsNoTitleOrHeading()
    {
        var result = MarkdownBacklogParser.Parse("---\nid: SPIKE-1\ntype: spike\n---\nJust text.", "x.md");

        Assert.True(result.Success);
        Assert.Equal("SPIKE-1", result.Item!.Title);
        Assert.Equal("medium", result.Item.Priority);
        Assert.Equal(BacklogStatus.Pending, result.Item.Status);
    }

    [Theory]
    [InlineData("# No frontmatter\nbody", "does not start with a YAML frontmatter")]
    [InlineData("---\nid: X-1\ntype: bug\nbody without closing", "does not start with a YAML frontmatter")]
    [InlineData("---\ntype: bug\n---\nbody", "missing the required 'id'")]
    [InlineData("---\nid: X-1\n---\nbody", "missing the required 'type'")]
    [InlineData("---\nid: [unclosed\n---\nbody", "Invalid YAML")]
    [InlineData("---\n---\nbody", "empty")]
    public void Parse_ReportsClearErrorsForBadFiles(string content, string expected)
    {
        var result = MarkdownBacklogParser.Parse(content, "bad.md");

        Assert.False(result.Success);
        Assert.Contains(expected, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Done", BacklogStatus.Completed)]
    [InlineData("in_progress", BacklogStatus.InProgress)]
    [InlineData("todo", BacklogStatus.Pending)]
    [InlineData(null, BacklogStatus.Pending)]
    [InlineData("Blocked", "blocked")]
    public void Normalise_MapsCommonStatusSpellings(string? raw, string expected) =>
        Assert.Equal(expected, BacklogStatus.Normalise(raw));

    [Fact]
    public void Parse_KeepsQuotedYamlValuesIntact()
    {
        var result = MarkdownBacklogParser.Parse("---\nid: F-1\ntype: feature\ntitle: \"Fix: totals # wrong\"\nlabels: [sales, ui]\n---\n", "x.md");

        Assert.True(result.Success, result.Error);
        Assert.Equal("Fix: totals # wrong", result.Item!.Title);
        Assert.Equal("sales, ui", result.Item.Metadata["labels"]);
    }

    [Fact]
    public async Task GetPendingItemsAsync_ReturnsPendingItemsOrderedByPriority_AndSkipsInvalidFiles()
    {
        _dir.Write("BROKEN.md", "no frontmatter here");
        _dir.Write("README.md", "# Not an item");
        _dir.Write("DONE-1.md", "---\nid: DONE-1\ntype: chore\nstatus: done\n---\n");

        var pending = await _provider.GetPendingItemsAsync();
        var scan = await _provider.ScanAsync();

        Assert.Equal(["FEAT-001", "BUG-001"], pending.Select(i => i.Id));
        Assert.Contains(scan, r => !r.Success && r.SourceReference == "backlog/BROKEN.md");
        Assert.DoesNotContain(scan, r => r.SourceReference == "backlog/README.md");
    }

    [Fact]
    public async Task GetItemAsync_FindsByFrontmatterIdCaseInsensitively()
    {
        var item = await _provider.GetItemAsync("feat-001");

        Assert.NotNull(item);
        Assert.Equal("FEAT-001", item.Id);
        Assert.Null(await _provider.GetItemAsync("NOPE-1"));
    }

    [Fact]
    public async Task MarkInProgressAndCompleted_RewriteOnlyTheStatusLine()
    {
        var path = _dir.Combine("FEAT-001.md");
        var before = await File.ReadAllTextAsync(path);

        await _provider.MarkInProgressAsync("FEAT-001");
        var inProgress = await File.ReadAllTextAsync(path);
        await _provider.MarkCompletedAsync("FEAT-001");
        var completed = await _provider.GetItemAsync("FEAT-001");

        Assert.Equal(before.Replace("status: pending", "status: in-progress", StringComparison.Ordinal), inProgress);
        Assert.Equal(BacklogStatus.Completed, completed!.Status);
        Assert.DoesNotContain(await _provider.GetPendingItemsAsync(), i => i.Id == "FEAT-001");
    }

    [Fact]
    public void WithStatus_AddsStatusWhenMissing_AndKeepsCrlf()
    {
        var updated = MarkdownBacklogParser.WithStatus("---\r\nid: A-1\r\ntype: bug\r\n---\r\nBody", "in-progress");

        Assert.Equal("---\r\nid: A-1\r\ntype: bug\r\nstatus: in-progress\r\n---\r\nBody", updated);
    }

    [Fact]
    public async Task MarkInProgressAsync_ThrowsForUnknownItem() =>
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _provider.MarkInProgressAsync("MISSING-1"));

    [Fact]
    public async Task CreateItemAsync_WritesParsableFileWithNextNumber()
    {
        var id = await _provider.CreateItemAsync(new NewBacklogItem("feature", "low", "Export: totals to \"CSV\"", "Allow CSV export."));

        Assert.Equal("FEAT-002", id);
        var item = await _provider.GetItemAsync(id);
        Assert.NotNull(item);
        Assert.Equal("Export: totals to \"CSV\"", item.Title);
        Assert.Equal(BacklogStatus.Pending, item.Status);
        Assert.Contains("Allow CSV export.", item.Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("sub/dir")]
    [InlineData("FEAT-001")]
    public async Task CreateItemAsync_RejectsUnsafeOrDuplicateIds(string id)
    {
        var ex = await Record.ExceptionAsync(() => _provider.CreateItemAsync(new NewBacklogItem("feature", "low", "T", "D", id)));

        Assert.True(ex is ArgumentException or InvalidOperationException, ex?.GetType().Name);
        Assert.False(File.Exists(Path.GetFullPath(Path.Combine(_dir.Path, id + ".md"))) && id != "FEAT-001");
    }

    [Fact]
    public async Task CreateItemAsync_RejectsUnknownType() =>
        await Assert.ThrowsAsync<ArgumentException>(() => _provider.CreateItemAsync(new NewBacklogItem("epic", "low", "T", "D")));

    [Fact]
    public async Task Watcher_RaisesBacklogChangedWhenAFileIsAdded()
    {
        using var watched = new MarkdownIntakeProvider(_dir.Path, watch: true);
        var changed = new TaskCompletionSource();
        watched.BacklogChanged += (_, _) => changed.TrySetResult();

        _dir.Write("CHORE-001.md", "---\nid: CHORE-001\ntype: chore\n---\n");

        var finished = await Task.WhenAny(changed.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(changed.Task, finished);
    }
}
