using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PiAgent.Events.Delivery;
using PiAgent.Events.Postgres;
using PiAgent.RunWorker;
using PiAgent.Tests.Postgres;

namespace PiAgent.Workflow.Tests;

/// <summary>
/// Reuses the fixture's PostgreSQL stores across test hosts. The production stores each
/// own an NpgsqlDataSource; sharing them avoids leaving a connection pool per short-lived
/// test host while preserving the real PostgreSQL implementation.
/// </summary>
internal static class WorkflowTestServices
{
    private static readonly ConcurrentDictionary<string, RunRegistryStore> RunRegistries = new();

    public static void UseSharedEventLog(IServiceCollection services, PostgresFixture fixture)
    {
        services.RemoveAll<EventQueueStore>();
        services.AddSingleton(fixture.Log);
    }

    public static void UseSharedRunRegistry(IServiceCollection services, PostgresFixture fixture)
    {
        services.RemoveAll<RunRegistryStore>();
        var store = RunRegistries.GetOrAdd(fixture.ConnectionString, connectionString =>
            new RunRegistryStore(Options.Create(new EventLogOptions
            {
                ConnectionString = connectionString,
            })));
        services.AddSingleton(store);
    }
}
