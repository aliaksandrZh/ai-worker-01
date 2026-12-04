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

    // the parameter is required so a test can pass an ABSENT seam (github: null) —
    // a nullable default would coalesce that null back into the shared fake
    private RegisteredRepositoryDirectory NewDirectory(IGithubReadApi? github) =>
        new(fx.ContextFactory, github);

    public Task InitializeAsync() => fx.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task A_verified_add_persists_the_entry()
    {
        var result = await NewDirectory(_github).AddAsync(new("o", "r", null, Enabled: true));

        Assert.True(result.Persisted, result.Error);
        var entry = Assert.Single(await NewDirectory(_github).ListAsync());
        Assert.Equal("o", entry.Owner);
        Assert.Equal("r", entry.Name);
        Assert.Null(entry.DefaultBranch);
        Assert.True(entry.Enabled);
    }

    [Fact]
    public async Task An_unverified_add_is_rejected_and_persists_nothing()
    {
        _github.Verified = false;

        var result = await NewDirectory(_github).AddAsync(new("o", "r", null, Enabled: true));

        Assert.False(result.Persisted);
        Assert.NotNull(result.Error);
        Assert.Empty(await NewDirectory(_github).ListAsync());
    }

    [Fact]
    public async Task A_network_failure_on_verification_is_rejected_and_persists_nothing()
    {
        _github.Throws = true;

        var result = await NewDirectory(_github).AddAsync(new("o", "r", null, Enabled: true));

        Assert.False(result.Persisted);
        Assert.NotNull(result.Error);
        Assert.Empty(await NewDirectory(_github).ListAsync());
    }

    [Fact]
    public async Task Without_the_read_seam_every_write_is_rejected_fail_closed()
    {
        var result = await NewDirectory(github: null).AddAsync(new("o", "r", null, Enabled: true));

        Assert.False(result.Persisted);
        Assert.Contains("unavailable", result.Error);
        Assert.Empty(await NewDirectory(_github).ListAsync());
    }

    [Fact]
    public async Task A_duplicate_registration_is_rejected_case_insensitively()
    {
        var directory = NewDirectory(_github);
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
        var directory = NewDirectory(_github);

        Assert.False((await directory.AddAsync(new("", "r", null, Enabled: true))).Persisted);
        Assert.False((await directory.AddAsync(new("o", "", null, Enabled: true))).Persisted);
        Assert.False((await directory.AddAsync(new("o r", "r", null, Enabled: true))).Persisted);
        Assert.False((await directory.AddAsync(new("o", "r/x", null, Enabled: true))).Persisted);
        Assert.Empty(await directory.ListAsync());
    }

    [Fact]
    public async Task An_edit_persists_the_change_and_a_rename_keeps_one_row()
    {
        var directory = NewDirectory(_github);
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
        var directory = NewDirectory(_github);
        await directory.AddAsync(new("o", "r", null, Enabled: true));

        await directory.DeleteAsync("o", "r");

        Assert.Empty(await directory.ListAsync());
    }
}
