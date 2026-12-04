using PiAgent.AppHost.Repositories;
using PiAgent.GithubSync;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.AppHost.Tests;

/// <summary>
/// The registered-repository directory — the one write path for orch_repository
/// (ADR-0010): validation, GitHub verification before persisting (fail-closed), and
/// duplicate rejection, against the real database.
/// </summary>
[Collection("PostgresLog")]
public sealed class RegisteredRepositoryDirectoryTests(PostgresFixture fx) : IAsyncLifetime
{
    private readonly FakeReadApi _github = new();

    private RegisteredRepositoryDirectory NewDirectory(IGithubReadApi? github = null) =>
        new(fx.ContextFactory, github ?? _github);

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_verified_add_persists_the_entry()
    {
        var result = await NewDirectory().AddAsync(new("o", "r", null, Enabled: true));

        Assert.True(result.Persisted, result.Error);
        var entry = Assert.Single(await NewDirectory().ListAsync());
        Assert.Equal("o", entry.Owner);
        Assert.Equal("r", entry.Name);
        Assert.Null(entry.DefaultBranch);
        Assert.True(entry.Enabled);
    }

    [Fact]
    public async Task An_unverified_add_is_rejected_and_persists_nothing()
    {
        _github.Verified = false;

        var result = await NewDirectory().AddAsync(new("o", "r", null, Enabled: true));

        Assert.False(result.Persisted);
        Assert.NotNull(result.Error);
        Assert.Empty(await NewDirectory().ListAsync());
    }

    [Fact]
    public async Task Without_the_read_seam_every_write_is_rejected_fail_closed()
    {
        var result = await NewDirectory(github: null).AddAsync(new("o", "r", null, Enabled: true));

        Assert.False(result.Persisted);
        Assert.Contains("unavailable", result.Error);
        Assert.Empty(await NewDirectory().ListAsync());
    }

    [Fact]
    public async Task A_duplicate_registration_is_rejected_case_insensitively()
    {
        var directory = NewDirectory();
        await directory.AddAsync(new("o", "r", null, Enabled: true));

        var same = await directory.AddAsync(new("o", "r", null, Enabled: true));
        var differentCase = await directory.AddAsync(new("O", "R", null, Enabled: true));

        Assert.False(same.Persisted);
        Assert.Contains("already registered", same.Error);
        Assert.False(differentCase.Persisted);
        Assert.Single(await directory.ListAsync());
    }

    [Fact]
    public async Task Format_validation_rejects_blank_and_separated_identifiers()
    {
        var directory = NewDirectory();

        Assert.False((await directory.AddAsync(new("", "r", null, Enabled: true))).Persisted);
        Assert.False((await directory.AddAsync(new("o", "", null, Enabled: true))).Persisted);
        Assert.False((await directory.AddAsync(new("o r", "r", null, Enabled: true))).Persisted);
        Assert.False((await directory.AddAsync(new("o", "r/x", null, Enabled: true))).Persisted);
        Assert.Empty(await directory.ListAsync());
    }

    [Fact]
    public async Task An_edit_persists_the_change_and_a_rename_keeps_one_row()
    {
        var directory = NewDirectory();
        await directory.AddAsync(new("o", "r", null, Enabled: true));
        var original = (await directory.ListAsync()).Single();

        var result = await directory.UpdateAsync(
            original, original with { Owner = "o", Name = "renamed", DefaultBranch = "develop" });

        Assert.True(result.Persisted, result.Error);
        var entry = Assert.Single(await directory.ListAsync());
        Assert.Equal("renamed", entry.Name);
        Assert.Equal("develop", entry.DefaultBranch);
    }

    [Fact]
    public async Task Delete_removes_the_row()
    {
        var directory = NewDirectory();
        await directory.AddAsync(new("o", "r", null, Enabled: true));

        await directory.DeleteAsync("o", "r");

        Assert.Empty(await directory.ListAsync());
    }

    private sealed class FakeReadApi : IGithubReadApi
    {
        public bool Verified { get; set; } = true;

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

        public Task<bool> GetRepositoryAsync(string owner, string repo, CancellationToken ct) =>
            Task.FromResult(Verified);
    }
}
