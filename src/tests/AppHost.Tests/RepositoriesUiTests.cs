using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PiAgent.AppHost.Repositories;
using PiAgent.GithubSync;
using PiAgent.Persistence;
using PiAgent.Persistence.Entities;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.AppHost.Tests;

/// <summary>
/// The /ui/repositories pages over HTTP (static-SSR Blazor, Platform.Tests prior art):
/// the list renders the table, the add form's happy path lands a row, an unverified add
/// re-renders the error persisting nothing, and toggle/delete change the table. The read
/// API is a fake — no GitHub calls, no credentials.
/// </summary>
[Collection("PostgresLog")]
public sealed class RepositoriesUiTests(PostgresFixture fx) : IAsyncLifetime
{
    private readonly FakeReadApi _github = new();

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<WebApplication> NewAppAsync()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = fx.ConnectionString,
        }).Build();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddPiPersistence(configuration);
        builder.Services.AddSingleton<IGithubReadApi>(_github);
        builder.Services.AddRepositoriesUi(configuration);

        var app = builder.Build();
        app.MapRepositoriesUi();
        await app.StartAsync();
        return app;
    }

    private static HttpClient Client(WebApplication app) => app.GetTestClient();

    private static void AssertAccepted(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode || (int)response.StatusCode is 302 or 303,
            $"form post failed: {(int)response.StatusCode} {response.StatusCode}");
    }

    [Fact]
    public async Task The_index_lists_registered_repositories_with_main_fallback()
    {
        await using var app = await NewAppAsync();
        await SeedAsync(
            new RepositoryEntity { Owner = "octo", Name = "works", DefaultBranch = "develop", Enabled = true },
            new RepositoryEntity { Owner = "octo", Name = "nobra", DefaultBranch = null, Enabled = false });

        var html = await Client(app).GetStringAsync("/ui/repositories");

        Assert.Contains("octo", html);
        Assert.Contains("works", html);
        Assert.Contains("develop", html);
        Assert.Contains("nobra", html);
        Assert.Contains("main", html); // the blank-branch fallback rendering
        Assert.Contains("disabled", html);
    }

    [Fact]
    public async Task The_add_form_happy_path_lands_a_row()
    {
        await using var app = await NewAppAsync();
        var client = Client(app);

        var fields = await HiddenOf(app, "/ui/repositories/add");
        fields["Owner"] = "octo";
        fields["Name"] = "verified";
        fields["DefaultBranch"] = "trunk";
        fields["Enabled"] = "true";

        var add = await client.PostAsync("/ui/repositories/add", new FormUrlEncodedContent(fields));
        AssertAccepted(add);

        var entry = Assert.Single(await ListAsync());
        Assert.Equal("octo", entry.Owner);
        Assert.Equal("verified", entry.Name);
        Assert.Equal("trunk", entry.DefaultBranch);

        var index = await client.GetAsync("/ui/repositories");
        Assert.Contains("verified", await index.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_unverified_add_re_renders_the_error_and_lands_no_row()
    {
        _github.Verified = false;
        await using var app = await NewAppAsync();

        var fields = await HiddenOf(app, "/ui/repositories/add");
        fields["Owner"] = "octo";
        fields["Name"] = "ghost";
        fields["Enabled"] = "true";

        var add = await Client(app).PostAsync("/ui/repositories/add", new FormUrlEncodedContent(fields));

        var html = await add.Content.ReadAsStringAsync();
        Assert.Contains("GitHub verification failed", html);
        Assert.Empty(await ListAsync());
    }

    [Fact]
    public async Task Toggle_flips_the_enabled_flag()
    {
        await using var app = await NewAppAsync();
        await SeedAsync(new RepositoryEntity { Owner = "octo", Name = "works", Enabled = true });
        var client = Client(app);

        var fields = await HiddenOf(app, "/ui/repositories");
        fields["owner"] = "octo";
        fields["name"] = "works";

        var toggle = await client.PostAsync("/ui/repositories/toggle", new FormUrlEncodedContent(fields));
        AssertAccepted(toggle);

        Assert.False((await ListAsync()).Single().Enabled);
    }

    [Fact]
    public async Task Delete_removes_the_row()
    {
        await using var app = await NewAppAsync();
        await SeedAsync(new RepositoryEntity { Owner = "octo", Name = "works", Enabled = true });
        var client = Client(app);

        var fields = await HiddenOf(app, "/ui/repositories");
        fields["owner"] = "octo";
        fields["name"] = "works";

        var delete = await client.PostAsync("/ui/repositories/delete", new FormUrlEncodedContent(fields));
        AssertAccepted(delete);

        Assert.Empty(await ListAsync());
    }

    // ---- helpers --------------------------------------------------------------

    private async Task SeedAsync(params RepositoryEntity[] rows)
    {
        await using var context = await fx.ContextFactory.CreateDbContextAsync();
        context.AddRange(rows);
        await context.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<RegisteredRepositoryDirectory.Entry>> ListAsync()
    {
        var directory = new RegisteredRepositoryDirectory(fx.ContextFactory, _github);
        return await directory.ListAsync();
    }

    /// <summary>The hidden inputs the framework renders on the page (antiforgery token,
    /// form name): a form post must carry them verbatim. Returns a mutable dictionary so
    /// the test adds the model fields it is driving.</summary>
    private static async Task<Dictionary<string, string>> HiddenOf(WebApplication app, string path)
    {
        var html = await Client(app).GetStringAsync(path);
        var fields = new Dictionary<string, string>();
        foreach (var tag in InputTag.Matches(html).Select(m => m.Value))
        {
            if (TypeAttr.Match(tag).Groups["type"].Value != "hidden")
                continue;
            var name = NameAttr.Match(tag).Groups["name"].Value;
            if (name.Length > 0)
                fields[name] = ValueAttr.Match(tag).Groups["value"].Value;
        }
        return fields;
    }

    private static readonly Regex InputTag = new("""<input[^>]*>""", RegexOptions.Compiled);
    private static readonly Regex NameAttr = new("""name="(?<name>[^"]*)""", RegexOptions.Compiled);
    private static readonly Regex ValueAttr = new("""value="(?<value>[^"]*)""", RegexOptions.Compiled);
    private static readonly Regex TypeAttr = new("""type="(?<type>[^"]*)""", RegexOptions.Compiled);

}

internal sealed class FakeReadApi : IGithubReadApi
{
    public bool Verified { get; set; } = true;

    /// <summary>Simulates a network failure — GetRepositoryAsync throws.</summary>
    public bool Throws { get; set; }

    public Task<IReadOnlyList<GithubItem>> ListItemsAsync(string owner, string repo, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<GithubItem>>([]);

    public Task<IReadOnlyList<GithubComment>> ListCommentsAsync(string owner, string repo, long itemNumber, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<GithubComment>>([]);

    public Task<string?> GetPullHeadShaAsync(string owner, string repo, long prNumber, CancellationToken ct) =>
        Task.FromResult<string?>(null);

    public Task<IReadOnlyList<GithubReview>> ListReviewsAsync(string owner, string repo, long prNumber, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<GithubReview>>([]);

    public Task<string?> GetPermissionAsync(string owner, string repo, string login, CancellationToken ct) =>
        Task.FromResult<string?>(null);

    public async Task<bool> GetRepositoryAsync(string owner, string repo, CancellationToken ct)
    {
        if (Throws)
            throw new HttpRequestException("simulated network failure");
        return await Task.FromResult(Verified);
    }
}
