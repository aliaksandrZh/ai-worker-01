using Microsoft.EntityFrameworkCore;
using PiAgent.GithubSync;
using PiAgent.Persistence;

namespace PiAgent.AppHost.Repositories;

/// <summary>
/// The Postgres working-set source (ADR-0010): the enabled registered repositories,
/// resolved fresh over the shared EF context factory every call — the sync worker calls
/// it at the top of each poll cycle, so UI changes apply without a restart. Lives in the
/// AppHost composition: GithubSync owns only the shallow seam, not the database access.
/// </summary>
public sealed class PostgresRegisteredRepositorySource(IDbContextFactory<AppDbContext> contexts)
    : IRegisteredRepositorySource
{
    public async Task<IReadOnlyList<SyncConfig.RepoConfig>> GetEnabledAsync(CancellationToken ct)
    {
        await using var context = await contexts.CreateDbContextAsync(ct);
        var rows = await context.Repositories
            .AsNoTracking()
            .Where(r => r.Enabled)
            .OrderBy(r => r.Owner)
            .ThenBy(r => r.Name)
            .Select(r => new { r.Owner, r.Name })
            .ToListAsync(ct);
        return rows.Select(r => new SyncConfig.RepoConfig(r.Owner, r.Name)).ToList();
    }
}
