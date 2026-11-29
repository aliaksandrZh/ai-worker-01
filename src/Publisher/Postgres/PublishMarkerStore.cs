using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using PiAgent.Events;
using PiAgent.Events.Postgres;
using PiAgent.Persistence;
using PiAgent.Persistence.Entities;

namespace PiAgent.Publisher.Postgres;

public sealed class PostgresPublishMarkerStore(
    IDbContextFactory<AppDbContext> contextFactory,
    ILogger<PostgresPublishMarkerStore> logger) : IPublishMarkerStore
{
    public async Task<bool> ExistsAsync(string idempotencyKey, CancellationToken ct)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await context.PublishMarkers.AnyAsync(x => x.Key == idempotencyKey, ct);
    }

    public async Task InsertAsync(string idempotencyKey, IEventTransaction? tx, CancellationToken ct)
    {
        if (tx is not null)
        {
            var (connection, transaction) = EventQueueStore.Unwrap(tx);
            if (connection is not null && transaction is not null)
            {
                await using var command = new NpgsqlCommand(
                    "INSERT INTO publish_marker (key, published_at) VALUES (@key, now()) ON CONFLICT DO NOTHING",
                    connection,
                    transaction);
                command.Parameters.AddWithValue("key", idempotencyKey);
                await command.ExecuteNonQueryAsync(ct);
                logger.LogDebug("publish marker {key} written", idempotencyKey);
                return;
            }
        }

        // PostgreSQL-specific upsert keeps the marker insert idempotent.
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO publish_marker (key, published_at) VALUES ({idempotencyKey}, now()) ON CONFLICT DO NOTHING",
            ct);
        logger.LogDebug("publish marker {key} written", idempotencyKey);
    }
}
