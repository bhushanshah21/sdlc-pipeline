using Factory.Orchestrator.Projects;

namespace Factory.Dashboard.Endpoints;

/// <summary>
/// Serves QA screenshots from .sdlc/runs/&lt;runId&gt;/ to the Run Detail page. Only PNG files that resolve inside
/// that run's own folder are served: no "..", no absolute paths, no symbolic links, no other file types.
/// </summary>
public static class ScreenshotEndpoints
{
    public const string RoutePrefix = "/run-files";

    /// <summary>URL for a screenshot path as recorded in 04_qa_report.json (relative to the run folder).</summary>
    public static string UrlFor(Guid runId, string relativePath) =>
        $"{RoutePrefix}/{runId:D}/{string.Join('/', relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString))}";

    public static IEndpointRouteBuilder MapRunScreenshots(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(RoutePrefix + "/{runId:guid}/{**path}", async (Guid runId, string? path, IProjectContextProvider projects, HttpContext http) =>
        {
            // Each run's files live in its own project's .sdlc/runs/<runId>/.
            ProjectContext context;
            try
            {
                context = await projects.ForRunAsync(runId, http.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is KeyNotFoundException or DirectoryNotFoundException)
            {
                return Results.NotFound();
            }

            if (!TryResolve(context.Paths.RunDirectory(runId), path, out var file))
            {
                return Results.NotFound();
            }

            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.CacheControl = "private, max-age=300";
            return Results.File(file, "image/png");
        });
        return endpoints;
    }

    private static readonly string[] Png = [".png"];

    /// <summary>Resolves <paramref name="relativePath"/> inside <paramref name="runDirectory"/>, or returns false.</summary>
    public static bool TryResolve(string runDirectory, string? relativePath, out string fullPath) =>
        TryResolve(runDirectory, relativePath, Png, out fullPath);

    /// <summary>As <see cref="TryResolve(string, string?, out string)"/>, for files with one of <paramref name="extensions"/>.</summary>
    public static bool TryResolve(string runDirectory, string? relativePath, IReadOnlyCollection<string> extensions, out string fullPath)
    {
        ArgumentNullException.ThrowIfNull(extensions);
        fullPath = "";
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Length > 260
            || relativePath.Contains('\\', StringComparison.Ordinal) || relativePath.Contains(':', StringComparison.Ordinal)
            || relativePath.Contains('\0', StringComparison.Ordinal) || Path.IsPathRooted(relativePath)
            || relativePath.Split('/').Any(segment => segment is ".." or "." || segment.Length == 0)
            || !extensions.Contains(Path.GetExtension(relativePath), StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var root = Path.GetFullPath(runDirectory);
        var candidate = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return false;
        }

        var info = new FileInfo(candidate);
        if (!info.Exists || info.LinkTarget is not null || HasLinkedParent(info.Directory, root))
        {
            return false;
        }

        fullPath = candidate;
        return true;
    }

    private static bool HasLinkedParent(DirectoryInfo? dir, string root)
    {
        for (; dir is not null && dir.FullName.Length > root.Length; dir = dir.Parent)
        {
            if (dir.LinkTarget is not null)
            {
                return true;
            }
        }

        return false;
    }
}
