using Factory.Contracts.Artifacts;

namespace Factory.Orchestrator.Design;

/// <summary>
/// The Simulated designer's output: a Sales orders screen with a region filter, monthly totals and its empty, loading and
/// error states, styled only with design tokens. Also the example the tests and the designer agent's docs refer to.
/// </summary>
public static class SampleMockup
{
    public const string ScreenId = "sales-orders";

    public static DesignArtifact Design(Guid runId, string itemId, int revision, string tokensSha256) => new()
    {
        RunId = runId.ToString("D"),
        ItemId = itemId,
        Summary = "Sales orders page with a region filter above the orders table and a monthly totals table below it.",
        Revision = revision,
        Directory = DesignWorkspace.RevisionRelative(revision),
        TokensSha256 = tokensSha256,
        Screens =
        [
            new DesignScreen
            {
                Id = ScreenId,
                Name = "Sales orders",
                Route = "/sales",
                Purpose = "Sales managers filter orders by region and read the monthly totals.",
                File = $"{DesignWorkspace.ScreensFolder}/{ScreenId}.html",
                States =
                [
                    new DesignState { Name = "Default", Description = "Orders for all regions with monthly totals." },
                    new DesignState { Name = "Filtered", Description = "One region chosen; table and totals show that region only." },
                    new DesignState { Name = "Empty", Description = "No orders for the chosen region: a message and a reset link." },
                    new DesignState { Name = "Loading", Description = "Skeleton rows while orders load." },
                    new DesignState { Name = "Error", Description = "The database is unreachable: an alert with a retry button." },
                ],
                Fields =
                [
                    new DesignField { Label = "Region", Control = DesignControl.Select, Required = false, Notes = "All, North, South, East, West. Default All." },
                    new DesignField { Label = "Orders", Control = DesignControl.Table, Required = false, Notes = "Order, Customer, Region, Date, Total (right aligned)." },
                    new DesignField { Label = "Monthly totals", Control = DesignControl.Table, Required = false, Notes = "Month, Orders, Total amount." },
                ],
                Layout = "Page title, filter bar, orders table in a raised card, monthly totals card below.",
                Responsive = "Below 600px the filter takes the full width and each table row becomes a stacked card with labels.",
                Accessibility =
                [
                    "The region select has a visible label.",
                    "Tables have captions and column headers with scope.",
                    "The error alert uses role=alert; the loading state uses aria-busy.",
                ],
                TokensUsed =
                [
                    "color.surface.base", "color.surface.raised", "color.text.primary", "color.text.secondary", "color.brand.primary",
                    "color.brand.on-primary", "color.border.default", "color.status.danger-surface", "font.family.sans", "space.4", "radius.md",
                ],
            },
        ],
        TokenRequests = [],
        OpenQuestions = ["Should the monthly totals follow the region filter or always show every region?"],
    };

    public const string MockupCss = """
        body { margin: 0; background: var(--color-surface-base); color: var(--color-text-primary); font-family: var(--font-family-sans); font-size: var(--font-size-md); line-height: var(--font-line-height-normal); }
        main { max-width: var(--size-content-max); margin: 0 auto; padding: var(--space-6); }
        h1 { font-size: var(--font-size-xxl); margin: 0 0 var(--space-4); }
        h2 { font-size: var(--font-size-lg); margin: 0 0 var(--space-3); }
        .card { background: var(--color-surface-raised); border: var(--border-width-thin) solid var(--color-border-default); border-radius: var(--radius-md); padding: var(--space-4); margin-bottom: var(--space-6); box-shadow: var(--shadow-sm); }
        .filters { display: flex; gap: var(--space-3); align-items: end; margin-bottom: var(--space-4); }
        label { display: block; font-weight: var(--font-weight-medium); margin-bottom: var(--space-1); }
        select { min-height: var(--size-touch-target); padding: 0 var(--space-3); border: var(--border-width-thin) solid var(--color-border-strong); border-radius: var(--radius-sm); background: var(--color-surface-base); color: var(--color-text-primary); font-family: var(--font-family-sans); }
        select:focus, button:focus, a:focus { outline: var(--border-width-focus) solid var(--color-border-focus); outline-offset: 2px; }
        button { min-height: var(--size-touch-target); padding: 0 var(--space-4); border: 0; border-radius: var(--radius-sm); background: var(--color-brand-primary); color: var(--color-brand-on-primary); font-family: var(--font-family-sans); font-weight: var(--font-weight-medium); cursor: pointer; }
        button:hover { background: var(--color-brand-primary-hover); }
        table { width: 100%; border-collapse: collapse; }
        caption { text-align: left; color: var(--color-text-secondary); padding-bottom: var(--space-2); }
        th, td { padding: var(--space-2) var(--space-3); border-bottom: var(--border-width-thin) solid var(--color-border-default); text-align: left; }
        .num { text-align: right; font-family: var(--font-family-mono); }
        .states { display: flex; flex-wrap: wrap; gap: var(--space-2); margin-bottom: var(--space-4); }
        .states a { color: var(--color-text-link); }
        .alert { background: var(--color-status-danger-surface); border-radius: var(--radius-md); padding: var(--space-4); display: flex; justify-content: space-between; align-items: center; gap: var(--space-3); }
        .empty { color: var(--color-text-secondary); padding: var(--space-6) 0; text-align: center; }
        .skeleton td span { display: block; height: var(--space-3); background: var(--color-surface-sunken); border-radius: var(--radius-sm); }
        .state { display: none; }
        .state:target, .state.default { display: block; }
        .state:target ~ .state.default { display: none; }
        @media (max-width: 600px) {
          main { padding: var(--space-4); }
          .filters { flex-direction: column; align-items: stretch; }
          thead { display: none; }
          tr { display: block; border-bottom: var(--border-width-thin) solid var(--color-border-default); padding: var(--space-2) 0; }
          td { display: flex; justify-content: space-between; border: 0; padding: var(--space-1) 0; }
          td::before { content: attr(data-label); font-weight: var(--font-weight-medium); color: var(--color-text-secondary); }
        }
        """;

    public const string ScreenHtml = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Sales orders · mockup</title>
        <link rel="stylesheet" href="../tokens.css">
        <link rel="stylesheet" href="../mockup.css">
        </head>
        <body>
        <main>
          <h1>Sales orders</h1>
          <nav class="states" aria-label="Mockup states">
            <a href="#default">Default</a> <a href="#filtered">Filtered</a> <a href="#empty">Empty</a> <a href="#loading">Loading</a> <a href="#error">Error</a>
          </nav>
          <div class="filters">
            <div>
              <label for="region">Region</label>
              <select id="region"><option>All</option><option>North</option><option>South</option><option>East</option><option>West</option></select>
            </div>
          </div>
          <section id="filtered" class="state card" aria-label="Filtered: North">
            <table><caption>Orders in North</caption>
              <thead><tr><th scope="col">Order</th><th scope="col">Customer</th><th scope="col">Region</th><th scope="col">Date</th><th scope="col" class="num">Total</th></tr></thead>
              <tbody><tr><td data-label="Order">1001</td><td data-label="Customer">Contoso</td><td data-label="Region">North</td><td data-label="Date">2026-11-29</td><td data-label="Total" class="num">$1,250.00</td></tr></tbody>
            </table>
          </section>
          <section id="empty" class="state card"><p class="empty">No orders in West yet. <a href="#default">Show all regions</a></p></section>
          <section id="loading" class="state card" aria-busy="true" aria-label="Loading orders">
            <table><caption>Loading orders</caption><tbody class="skeleton"><tr><td><span></span></td><td><span></span></td><td><span></span></td></tr><tr><td><span></span></td><td><span></span></td><td><span></span></td></tr></tbody></table>
          </section>
          <section id="error" class="state"><div class="alert" role="alert"><span>The orders could not be loaded. The database did not answer.</span><button type="button">Try again</button></div></section>
          <section id="default" class="state default">
            <div class="card">
              <table><caption>Orders in all regions</caption>
                <thead><tr><th scope="col">Order</th><th scope="col">Customer</th><th scope="col">Region</th><th scope="col">Date</th><th scope="col" class="num">Total</th></tr></thead>
                <tbody>
                  <tr><td data-label="Order">1001</td><td data-label="Customer">Contoso</td><td data-label="Region">North</td><td data-label="Date">2026-11-29</td><td data-label="Total" class="num">$1,250.00</td></tr>
                  <tr><td data-label="Order">1002</td><td data-label="Customer">Fabrikam</td><td data-label="Region">South</td><td data-label="Date">2026-11-30</td><td data-label="Total" class="num">$980.50</td></tr>
                </tbody>
              </table>
            </div>
            <div class="card">
              <h2>Monthly totals</h2>
              <table><caption>Totals per month</caption>
                <thead><tr><th scope="col">Month</th><th scope="col" class="num">Orders</th><th scope="col" class="num">Total amount</th></tr></thead>
                <tbody><tr><td data-label="Month">2026-11</td><td data-label="Orders" class="num">2</td><td data-label="Total amount" class="num">$2,230.50</td></tr></tbody>
              </table>
            </div>
          </section>
        </main>
        </body>
        </html>
        """;

    /// <summary>Writes mockup.css and screens/sales-orders.html into a revision folder.</summary>
    public static async Task WriteAsync(string revisionDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.Combine(revisionDirectory, DesignWorkspace.ScreensFolder));
        await File.WriteAllTextAsync(Path.Combine(revisionDirectory, "mockup.css"), MockupCss, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(revisionDirectory, DesignWorkspace.ScreensFolder, $"{ScreenId}.html"), ScreenHtml, cancellationToken).ConfigureAwait(false);
    }
}
