using System.Text.Json;
using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Design;

/// <summary>One screen to capture: its id and its file relative to the revision folder (screens/&lt;id&gt;.html).</summary>
public sealed record MockupScreen(string Id, string File);

/// <param name="RevisionDirectory">Absolute folder of the design revision (served as the site root).</param>
/// <param name="RevisionRelative">The same folder relative to the run folder, e.g. design/rev-1, for the recorded paths.</param>
public sealed record MockupCaptureRequest(Guid RunId, string RevisionDirectory, string RevisionRelative, IReadOnlyList<MockupScreen> Screens, string AuditToolScript);

public sealed record MockupCaptureResult(MockupCaptureStatus Status, string? Message, IReadOnlyList<MockupScreenshot> Screenshots, IReadOnlyList<AccessibilityFinding> Accessibility)
{
    public static MockupCaptureResult Skipped(string message) => new(MockupCaptureStatus.Skipped, message, [], []);

    public static MockupCaptureResult Failed(string message) => new(MockupCaptureStatus.Failed, message, [], []);
}

/// <summary>Takes Desktop and Mobile screenshots of each mockup and runs the WCAG 2.1 AA scan on them.</summary>
public interface IMockupCapture
{
    Task<MockupCaptureResult> CaptureAsync(MockupCaptureRequest request, CancellationToken cancellationToken);
}

/// <summary>Simulated mode and tests: no browser.</summary>
public sealed class NoopMockupCapture(string reason = "Screenshots are not taken in Simulated mode.") : IMockupCapture
{
    public Task<MockupCaptureResult> CaptureAsync(MockupCaptureRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(MockupCaptureResult.Skipped(reason));
}

/// <summary>
/// Runs tools/playwright-audit/audit.mjs with <c>--serve</c>: it serves the revision folder on a random loopback port,
/// captures each screen at Desktop (1440x900) and Mobile (390x844) and scans it with axe-core. A failure to run is
/// recorded and never fails the run, because the mockups themselves can still be reviewed in the dashboard.
/// </summary>
public sealed class PlaywrightMockupCapture(IProcessRunner processes, IOptions<FactoryOptions> options) : IMockupCapture
{
    public const string AuditFolder = "audit";
    private static readonly DeviceKind[] Devices = [DeviceKind.Desktop, DeviceKind.Mobile];

    public async Task<MockupCaptureResult> CaptureAsync(MockupCaptureRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = options.Value.Design;
        if (!settings.CaptureScreenshots)
        {
            return MockupCaptureResult.Skipped("Screenshots are turned off (Factory:Design:CaptureScreenshots).");
        }

        if (!File.Exists(request.AuditToolScript))
        {
            return MockupCaptureResult.Failed($"The audit tool was not found at {request.AuditToolScript}.");
        }

        var output = Path.Combine(request.RevisionDirectory, AuditFolder);
        var routes = string.Join(',', request.Screens.Select(s => "/" + s.File));
        var spec = new ProcessSpec(settings.NodeExecutable,
            [request.AuditToolScript, "--serve", request.RevisionDirectory, "--routes", routes, "--devices", string.Join(',', Devices), "--output-dir", output,
                "--wait-until", "load"],
            Path.GetDirectoryName(request.AuditToolScript)!, null, TimeSpan.FromSeconds(Math.Max(10, settings.CaptureTimeoutSeconds)));

        ProcessResult result;
        try
        {
            result = await processes.RunAsync(spec, cancellationToken).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return MockupCaptureResult.Failed($"Could not start '{settings.NodeExecutable}': {ex.Message}");
        }

        if (result.TimedOut)
        {
            return MockupCaptureResult.Failed($"The audit timed out after {spec.Timeout.TotalSeconds:0}s.");
        }

        if (result.ExitCode != 0)
        {
            var reason = (string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError).Trim();
            return MockupCaptureResult.Failed($"The audit exited with {result.ExitCode}: {Clip(reason, 600)}");
        }

        var reportPath = Path.Combine(output, "ui-audit-report.json");
        if (!File.Exists(reportPath))
        {
            return MockupCaptureResult.Failed("The audit finished without writing ui-audit-report.json.");
        }

        try
        {
            return Parse(await File.ReadAllTextAsync(reportPath, cancellationToken).ConfigureAwait(false), request);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return MockupCaptureResult.Failed($"ui-audit-report.json could not be read: {ex.Message}");
        }
    }

    /// <summary>Maps ui-audit-report.json results (route = /screens/&lt;id&gt;.html) back to screens.</summary>
    internal static MockupCaptureResult Parse(string reportJson, MockupCaptureRequest request)
    {
        using var doc = JsonDocument.Parse(reportJson);
        var byRoute = request.Screens.ToDictionary(s => "/" + s.File, StringComparer.Ordinal);
        var shots = new List<MockupScreenshot>();
        var findings = new List<AccessibilityFinding>();
        var errors = new List<string>();
        foreach (var result in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            var route = result.GetProperty("route").GetString() ?? "";
            if (!byRoute.TryGetValue(route, out var screen) || !Enum.TryParse<DeviceKind>(result.GetProperty("device").GetString(), out var device))
            {
                continue;
            }

            if (result.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            {
                errors.Add($"{screen.Id} ({device}): {error.GetString()}");
                continue;
            }

            var viewport = result.GetProperty("viewport");
            var shot = result.GetProperty("screenshot").GetString() ?? "";
            if (shot.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(shot))
            {
                continue;
            }

            shots.Add(new MockupScreenshot
            {
                ScreenId = screen.Id,
                Device = device,
                Width = viewport.GetProperty("width").GetInt32(),
                Height = viewport.GetProperty("height").GetInt32(),
                Path = $"{request.RevisionRelative}/{AuditFolder}/{shot}",
                HorizontalOverflow = result.GetProperty("horizontalOverflow").GetProperty("detected").GetBoolean(),
            });

            foreach (var v in result.GetProperty("accessibility").GetProperty("violations").EnumerateArray())
            {
                findings.Add(new AccessibilityFinding
                {
                    Route = route,
                    Device = device,
                    RuleId = v.GetProperty("id").GetString() ?? "",
                    Impact = Enum.TryParse<AccessibilityImpact>(v.GetProperty("impact").GetString(), ignoreCase: true, out var impact) ? impact : AccessibilityImpact.Minor,
                    Wcag = v.TryGetProperty("wcag", out var wcag) ? wcag.EnumerateArray().Select(w => w.GetString() ?? "").ToList() : [],
                    Description = v.TryGetProperty("help", out var help) ? help.GetString() ?? "" : "",
                    HelpUrl = v.TryGetProperty("helpUrl", out var url) ? url.GetString() ?? "" : "",
                    NodeCount = v.TryGetProperty("nodeCount", out var nodes) ? nodes.GetInt32() : 0,
                });
            }
        }

        var message = $"{shots.Count} screenshot(s), {findings.Count} WCAG 2.1 AA violation(s)" +
                      (errors.Count == 0 ? "." : $"; {errors.Count} page(s) could not be captured: {string.Join("; ", errors.Take(3))}");
        return new MockupCaptureResult(shots.Count == 0 && errors.Count > 0 ? MockupCaptureStatus.Failed : MockupCaptureStatus.Captured, message, shots, findings);
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}
