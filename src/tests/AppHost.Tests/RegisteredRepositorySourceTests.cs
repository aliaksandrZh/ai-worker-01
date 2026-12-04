using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PiAgent.AppHost.Repositories;
using PiAgent.GithubSync;
using PiAgent.Persistence;
using PiAgent.Persistence.Entities;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.AppHost.Tests;

/// <summary>
/// The Postgres registered-repository source against the real database (ADR-0010):
/// enabled-only, deterministically sorted, and resolved fresh per call — a row inserted
/// after construction is visible on the next resolution (the no-restart requirement).
/// </summary>
[Collection("PostgresLog")]
public sealed class RegisteredRepositorySourceTests(PostgresFixture fx) : IAsyncLifetime
{
    public Task InitializeAsync() => fx.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Returns_enabled_repositories_sorted()
    {
        await SeedAsync(
            new RepositoryEntity { Owner = "b", Name = "r2", Enabled = false },
            new RepositoryEntity { Owner = "a", Name = "r2", Enabled = true },
            new RepositoryEntity { Owner = "a", Name = "r1", Enabled = true });

        var source = new PostgresRegisteredRepositorySource(fx.ContextFactory);

        Assert.Equal(
        [
            new SyncConfig.RepoConfig("a", "r1"),
            new SyncConfig.RepoConfig("a", "r2"),
        ],
        await source.GetEnabledAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Resolves_fresh_per_call_no_restart()
    {
        var source = new PostgresRegisteredRepositorySource(fx.ContextFactory);
        Assert.Empty(await source.GetEnabledAsync(CancellationToken.None));

        await SeedAsync(new RepositoryEntity { Owner = "late", Name = "added", Enabled = true });

        Assert.Equal(
            [new SyncConfig.RepoConfig("late", "added")],
            await source.GetEnabledAsync(CancellationToken.None));
    }

    private async Task SeedAsync(params RepositoryEntity[] rows)
    {
        await using var context = await fx.ContextFactory.CreateDbContextAsync();
        context.AddRange(rows);
        await context.SaveChangesAsync();
    }
}
