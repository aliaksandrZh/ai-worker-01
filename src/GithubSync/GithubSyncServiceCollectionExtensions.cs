using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Events.Delivery;
using PiAgent.Persistence;
using PiAgent.Platform.Config;
using PiAgent.Platform.GitHub;
using PiAgent.Platform.Secrets;
using PiAgent.GithubSync.Github;

namespace PiAgent.GithubSync;

public static class GithubSyncServiceCollectionExtensions
{
    /// <summary>
    /// Registers the GitHub sync adapter: the read client (a read-only PAT) and the worker
    /// under the Workers:GithubSync gate. Detection is stateless — no cursor tables; the
    /// EventLog's unique (type, eventId) index is the sync's only memory (docs/github-sync.md).
    /// The registered repositories come from the repository registry in Postgres (ADR-0011);
    /// the rest of the sync's configuration is the GithubSync Settings group — the settings
    /// file (ADR-0011).
    /// </summary>
    public static IServiceCollection AddGithubSync(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(sp =>
        {
            var connectionString = configuration.GetConnectionString("DefaultDb")
                ?? throw new InvalidOperationException("ConnectionStrings:DefaultDb is not configured");
            return new SyncConfig
            {
                // enabled rows with a well-formed owner/name; disabled or malformed rows are not polled
                Repositories = [.. RepositoryRegistry.Read(connectionString)
                    .Where(r => r.Enabled
                                && !string.IsNullOrWhiteSpace(r.Owner)
                                && !string.IsNullOrWhiteSpace(r.Name))
                    .Select(r => new SyncConfig.RepoConfig(r.Owner, r.Name))],
            };
        });

        services.AddSettingsGroup<GitHubOptions>(configuration, GitHubOptions.SectionName, GitHubOptions.Validate);

        // the gate is a registration-time decision (WorkersOptions, ADR-0011): read once
        // here — a missing key fails naming Workers:GithubSync:Enabled
        if (!configuration.ReadSettingsSection<WorkersOptions>(WorkersOptions.SectionName).GithubSync.Enabled)
            return services;

        // the GithubSync Settings group (ADR-0011): reload-aware, a missing or invalid key
        // fails host startup naming the key (the worker reads it at startup)
        services.AddSettingsGroup<GithubSyncOptions>(
            configuration, GithubSyncOptions.SectionName, GithubSyncOptions.Validate);

        services.AddSingleton<IGithubReadApi>(sp =>
        {
            var github = sp.GetRequiredService<IOptionsMonitor<GitHubOptions>>().CurrentValue;
            var sync = sp.GetRequiredService<IOptionsMonitor<GithubSyncOptions>>().CurrentValue;
            var pat = PatFile.Read(github.SyncPatFile, "GitHub:SyncPatFile",
                "the sync polls with a fine-grained read-only PAT");
            return new RestGithubReadApi(GitHubHttp.Initialize(new HttpClient
            {
                BaseAddress = new Uri("https://api.github.com/"),
                Timeout = TimeSpan.FromSeconds(github.HttpTimeoutSeconds),
            }, pat, "pi-agent-sync"), sync.PageSize);
        });
        services.AddHostedService<GithubSyncWorker>();
        return services;
    }
}
