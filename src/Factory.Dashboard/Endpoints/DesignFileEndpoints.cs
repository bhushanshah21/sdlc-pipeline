using Factory.Orchestrator.Projects;

namespace Factory.Dashboard.Endpoints;

/// <summary>
/// Serves a run's design files (.sdlc/runs/&lt;runId&gt;/design/…: mockups, tokens.css, the style sheet and the mockup
/// screenshots) so a person can click through them at the design gate. Agent-written HTML is served in a CSP sandbox
/// without same-origin rights: its scripts cannot read the dashboard's cookies, call it, open connections or submit
/// forms. Only .html, .css, .svg and .png files inside the run's own design/ folder are served.
/// </summary>
public static class DesignFileEndpoints
{
    public const string RoutePrefix = "/design-files";

    public const string SandboxPolicy = "sandbox allow-scripts; connect-src 'none'; form-action 'none'; base-uri 'none'; object-src 'none'";

    private static readonly string[] Extensions = [".html", ".css", ".svg", ".png"];

    /// <summary>URL for a path relative to the run folder, e.g. design/rev-1/screens/orders.html.</summary>
    public static string UrlFor(Guid runId, string relativePath) =>
        $"{RoutePrefix}/{runId:D}/{string.Join('/', relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString))}";

    public static IEndpointRouteBuilder MapRunDesignFiles(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(RoutePrefix + "/{runId:guid}/{**path}", async (Guid runId, string? path, IProjectContextProvider projects, HttpContext http) =>
        {
            if (path is null || !path.StartsWith("design/", StringComparison.Ordinal))
            {
                return Results.NotFound();
            }

            ProjectContext context;
            try
            {
                context = await projects.ForRunAsync(runId, http.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is KeyNotFoundException or DirectoryNotFoundException)
            {
                return Results.NotFound();
            }

            if (!ScreenshotEndpoints.TryResolve(context.Paths.RunDirectory(runId), path, Extensions, out var file))
            {
                return Results.NotFound();
            }

            var headers = http.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "no-store";
            headers["Referrer-Policy"] = "no-referrer";
            headers.ContentSecurityPolicy = SandboxPolicy;
            return Results.File(file, Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".html" => "text/html; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                ".svg" => "image/svg+xml",
                _ => "image/png",
            });
        });
        return endpoints;
    }
}
