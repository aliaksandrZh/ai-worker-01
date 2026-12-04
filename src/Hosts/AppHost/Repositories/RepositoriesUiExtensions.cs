using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PiAgent.GithubSync;
using PiAgent.Persistence;

namespace PiAgent.AppHost.Repositories;

/// <summary>
/// AppHost wiring for the registered-repository UI (ADR-0010): the Postgres working-set
/// source (always registered — the sync worker resolves it per cycle when its gate is
/// on), the write directory (fail-closed on verification: without the sync's read API
/// every write is rejected), and the static-SSR Blazor pages under /ui/repositories.
/// No authentication in v1 — the UI publishes on 127.0.0.1 only (single-user localhost).
/// </summary>
public static class RepositoriesUiExtensions
{
    public static IServiceCollection AddRepositoriesUi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddRazorComponents();
        services.AddAntiforgery();

        services.AddSingleton<PostgresRegisteredRepositorySource>();
        services.AddSingleton<IRegisteredRepositorySource>(sp =>
            sp.GetRequiredService<PostgresRegisteredRepositorySource>());

        services.AddSingleton(sp => new RegisteredRepositoryDirectory(
            sp.GetRequiredService<IDbContextFactory<AppDbContext>>(),
            sp.GetService<IGithubReadApi>()));

        return services;
    }

    public static WebApplication MapRepositoriesUi(this WebApplication app)
    {
        app.UseAntiforgery();
        app.MapRazorComponents<Components.App>();

        // the index row actions: PRG over plain HTML forms (no JS, no circuit) — the
        // antiforgery token is rendered in-form by <AntiforgeryToken />
        app.MapPost("/ui/repositories/toggle", async (HttpRequest request, RegisteredRepositoryDirectory directory, CancellationToken ct) =>
        {
            var form = await request.ReadFormAsync(ct);
            var entry = await directory.FindAsync(Form(form, "owner"), Form(form, "name"), ct);
            if (entry is null)
                return Results.Redirect("/ui/repositories");
            var result = await directory.UpdateAsync(entry, entry with { Enabled = !entry.Enabled }, ct);
            return result.Persisted
                ? Results.Redirect("/ui/repositories")
                : Results.Redirect($"/ui/repositories?error={Uri.EscapeDataString(result.Error!)}");
        });

        app.MapPost("/ui/repositories/delete", async (HttpRequest request, RegisteredRepositoryDirectory directory, CancellationToken ct) =>
        {
            var form = await request.ReadFormAsync(ct);
            await directory.DeleteAsync(Form(form, "owner"), Form(form, "name"), ct);
            return Results.Redirect("/ui/repositories");
        });

        return app;
    }

    private static string Form(IFormCollection form, string key) => form[key].ToString();
}
