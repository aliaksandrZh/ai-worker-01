using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiAgent.Events.Delivery;
using PiAgent.Persistence;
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
    /// the rest of the sync's configuration stays in the config plane's system.json.
    /// </summary>
    public static IServiceCollection AddGithubSync(this IServiceCollection services, IConfiguration configuration)
    {
        var configDir = configuration["PI_AGENT_CONFIG_DIR"] ?? "config";
        services.AddSingleton(sp =>
        {
            var fileConfig = SyncConfig.Read(configDir);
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
                BotLogin = fileConfig.BotLogin,
                PollIntervalSeconds = fileConfig.PollIntervalSeconds,
            };
        });

        if (configuration.GetValue<bool?>("Workers:GithubSync:Enabled") is not true)
            return services;

        services.AddSingleton<IGithubReadApi>(sp =>
        {
            var pat = PatFile.Read(configuration["PI_AGENT_GITHUB_PAT_FILE"], "PI_AGENT_GITHUB_PAT_FILE",
                "the sync polls with a fine-grained read-only PAT");
            return new RestGithubReadApi(GitHubHttp.Initialize(new HttpClient
            {
                BaseAddress = new Uri("https://api.github.com/"),
                Timeout = TimeSpan.FromSeconds(30),
            }, pat, "pi-agent-sync"));
        });
        services.AddHostedService<GithubSyncWorker>();
        return services;
    }
}
