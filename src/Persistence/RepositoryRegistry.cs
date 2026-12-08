using Microsoft.EntityFrameworkCore;
using PiAgent.Persistence.Entities;

namespace PiAgent.Persistence;

/// <summary>
/// Read-side access to the repository registry (ADR-0011): registered repositories as
/// Postgres rows — the registry is the only configuration that lives in Postgres. The
/// sync reads the enabled rows as its polling set; the Orchestrator reads the per-row
/// PR base branch (GLOSSARY "Repository settings"). Registering a repository is a data
/// operation: insert a row (and restart the wiring-time readers).
/// </summary>
public static class RepositoryRegistry
{
    /// <summary>All registry rows, ordered owner/name — wiring-time readers filter further.</summary>
    public static IReadOnlyList<RepositoryEntity> Read(string connectionString)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        using var context = new AppDbContext(options);
        return [.. context.Repositories.AsNoTracking()
            .OrderBy(r => r.Owner).ThenBy(r => r.Name)];
    }
}
