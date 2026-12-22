using Factory.Dashboard.Components;
using Factory.Dashboard.Endpoints;
using Factory.Orchestrator.Hosting;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddMudServices();

// Intake provider, Claude agent runner, EF Core state store, workflow engine and background worker.
builder.Services.AddFactoryOrchestrator(builder.Configuration, builder.Environment.ContentRootPath);

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();

// QA screenshots for the Run Detail page's Desktop / Tablet / Mobile tabs (PNG only, inside the run folder).
app.MapRunScreenshots();

// Design-gate mockups, tokens.css, the style sheet and mockup screenshots (sandboxed; design/ folder only).
app.MapRunDesignFiles();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

/// <summary>Exposed for WebApplicationFactory-based smoke tests.</summary>
public partial class Program;
