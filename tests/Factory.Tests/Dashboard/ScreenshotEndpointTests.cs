using Factory.Dashboard.Endpoints;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Dashboard;

public sealed class ScreenshotEndpointTests : IDisposable
{
    private readonly TempDirectory _root = new();
    private readonly string _runDir;

    public ScreenshotEndpointTests()
    {
        _runDir = _root.Combine("runs", "run-a");
        _root.Write("runs/run-a/qa/cycle-1-attempt-1/screenshots/desktop/home.png", "png");
        _root.Write("runs/run-a/04_qa_report.json", "{}");
        _root.Write("runs/run-b/secret.png", "other run");
    }

    public void Dispose() => _root.Dispose();

    [Fact]
    public void ResolvesAPngInsideTheRunFolder()
    {
        Assert.True(ScreenshotEndpoints.TryResolve(_runDir, "qa/cycle-1-attempt-1/screenshots/desktop/home.png", out var path));
        Assert.Equal(_root.Combine("runs", "run-a", "qa", "cycle-1-attempt-1", "screenshots", "desktop", "home.png"), path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("04_qa_report.json")]
    [InlineData("../run-b/secret.png")]
    [InlineData("qa/../../run-b/secret.png")]
    [InlineData("./qa/cycle-1-attempt-1/screenshots/desktop/home.png")]
    [InlineData("qa//cycle-1-attempt-1/screenshots/desktop/home.png")]
    [InlineData("qa\\cycle-1-attempt-1\\screenshots\\desktop\\home.png")]
    [InlineData("/etc/passwd.png")]
    [InlineData("C:/Windows/win.png")]
    [InlineData("qa/missing.png")]
    public void RefusesAnythingElse(string? relative) =>
        Assert.False(ScreenshotEndpoints.TryResolve(_runDir, relative, out _));

    [Fact]
    public void RefusesSymbolicLinks_ThatPointOutsideTheRunFolder()
    {
        var link = _root.Combine("runs", "run-a", "linked.png");
        try
        {
            File.CreateSymbolicLink(link, _root.Combine("runs", "run-b", "secret.png"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return; // Symbolic links need extra rights on some Windows machines.
        }

        Assert.False(ScreenshotEndpoints.TryResolve(_runDir, "linked.png", out _));
    }

    [Fact]
    public void UrlFor_EscapesEachSegment()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");

        Assert.Equal("/run-files/11111111-2222-3333-4444-555555555555/qa/screens%20hots/home.png",
            ScreenshotEndpoints.UrlFor(id, "qa/screens hots/home.png"));
    }
}
