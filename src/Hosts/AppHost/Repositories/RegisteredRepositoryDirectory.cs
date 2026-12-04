using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PiAgent.GithubSync;
using PiAgent.Persistence;
using PiAgent.Persistence.Entities;

namespace PiAgent.AppHost.Repositories;

/// <summary>
/// The registered-repository directory (ADR-0010): the one write path for orch_repository —
/// validation, GitHub verification and persistence, used by the /ui Blazor pages.
///
/// Validation: owner and name non-blank, no whitespace or separator characters (they bind
/// to separate Owner/Name fields — never one owner/name string), duplicates rejected
/// case-insensitively; default_branch may stay blank (→ "main" at resolution time).
///
/// Verification (Q9): every add and edit calls GET /repos/{owner}/{name} with the sync
/// read PAT through IGithubReadApi BEFORE persisting — verified: persist; not verified:
/// reject, persist nothing. Fail-closed: when the read seam is not registered (sync worker
/// gate off in some dev wiring), verification is unavailable and every write is rejected
/// with that reason stated — never silently allowed.
/// </summary>
public sealed partial class RegisteredRepositoryDirectory(
    IDbContextFactory<AppDbContext> contexts,
    IGithubReadApi? github)
{
    public sealed record Entry(string Owner, string Name, string? DefaultBranch, bool Enabled);

    /// <summary>The outcome of a write: persisted, or the rejection reason for the UI.</summary>
    public sealed record Result(bool Persisted, string? Error = null)
    {
        public static Result Ok() => new(true);
        public static Result Rejected(string error) => new(false, error);
    }

    /// <summary>All registered repositories, index page order (owner, name).</summary>
    public async Task<IReadOnlyList<Entry>> ListAsync(CancellationToken ct = default)
    {
        await using var context = await contexts.CreateDbContextAsync(ct);
        var rows = await context.Repositories
            .AsNoTracking()
            .OrderBy(r => r.Owner).ThenBy(r => r.Name)
            .Select(r => new Entry(r.Owner, r.Name, r.DefaultBranch, r.Enabled))
            .ToListAsync(ct);
        return rows;
    }

    public async Task<Entry?> FindAsync(string owner, string name, CancellationToken ct = default)
    {
        await using var context = await contexts.CreateDbContextAsync(ct);
        var row = await FindRowAsync(context, owner, name, ct);
        return row is null
            ? null
            : new Entry(row.Owner, row.Name, row.DefaultBranch, row.Enabled);
    }

    public Task<Result> AddAsync(Entry input, CancellationToken ct = default) =>
        WriteAsync(original: null, input, ct);

    public Task<Result> UpdateAsync(Entry original, Entry updated, CancellationToken ct = default) =>
        WriteAsync(original, updated, ct);

    /// <summary>Removes the registration outright — no Workflow is touched (ADR-0010):
    /// active Runs continue under their own lifecycle; only future cycles stop seeing it.</summary>
    public async Task DeleteAsync(string owner, string name, CancellationToken ct = default)
    {
        await using var context = await contexts.CreateDbContextAsync(ct);
        var row = await FindRowAsync(context, owner, name, ct);
        if (row is not null)
        {
            context.Remove(row);
            await context.SaveChangesAsync(ct);
        }
    }

    private async Task<Result> WriteAsync(Entry? original, Entry input, CancellationToken ct)
    {
        var owner = input.Owner.Trim();
        var name = input.Name.Trim();
        var branch = string.IsNullOrWhiteSpace(input.DefaultBranch) ? null : input.DefaultBranch.Trim();

        if (!ValidGitHubName().IsMatch(owner))
            return Result.Rejected($"owner '{input.Owner}' is not a valid GitHub owner " +
                "(non-blank, no whitespace or separator characters)");
        if (!ValidGitHubName().IsMatch(name))
            return Result.Rejected($"name '{input.Name}' is not a valid GitHub repository name " +
                "(non-blank, no whitespace or separator characters)");

        await using var context = await contexts.CreateDbContextAsync(ct);

        var duplicate = await context.Repositories
            .AsNoTracking()
            .FirstOrDefaultAsync(r =>
                r.Owner.ToLower() == owner.ToLower() && r.Name.ToLower() == name.ToLower(), ct);
        // on edit, the row itself (matched by its unmodified owner/name) is not a duplicate
        if (duplicate is not null && (original is null || duplicate.Id != (await FindRowAsync(context, original.Owner, original.Name, ct))?.Id))
            return Result.Rejected($"{owner}/{name} is already registered");

        // GitHub verification before persisting (Q9) — fail-closed when unavailable
        if (github is null)
            return Result.Rejected("GitHub verification is unavailable (the read API is not " +
                "registered) — the write is rejected");
        bool verified;
        try
        {
            verified = await github.GetRepositoryAsync(owner, name, ct);
        }
        catch (HttpRequestException)
        {
            verified = false; // network failure — fail-closed, same convention as the REST adapter
        }
        if (!verified)
            return Result.Rejected($"GitHub verification failed: '{owner}/{name}' was not " +
                "found or is not visible to the sync PAT — nothing was saved");

        if (original is null)
        {
            context.Add(new RepositoryEntity
                { Owner = owner, Name = name, DefaultBranch = branch, Enabled = input.Enabled });
        }
        else
        {
            var row = await FindRowAsync(context, original.Owner, original.Name, ct);
            if (row is null)
                return Result.Rejected($"{original.Owner}/{original.Name} no longer exists");
            row.Owner = owner;
            row.Name = name;
            row.DefaultBranch = branch;
            row.Enabled = input.Enabled;
        }

        await context.SaveChangesAsync(ct);
        return Result.Ok();
    }

    private static async Task<RepositoryEntity?> FindRowAsync(
        AppDbContext context, string owner, string name, CancellationToken ct) =>
        await context.Repositories.FirstOrDefaultAsync(
            r => r.Owner.ToLower() == owner.ToLower() && r.Name.ToLower() == name.ToLower(), ct);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex ValidGitHubName();
}
