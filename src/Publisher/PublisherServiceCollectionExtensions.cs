using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Platform.Config;
using PiAgent.Platform.GitHub;
using PiAgent.Platform.Secrets;
using PiAgent.Publisher.Github;
using PiAgent.Publisher.Postgres;

namespace PiAgent.Publisher;

public static class PublisherServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Publisher: the marker store, the REST write adapter (the only
    /// GitHub write credential for labels + system notifications), and the consumer
    /// under the Workers:Publisher gate.
    /// </summary>
    public static IServiceCollection AddPublisher(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PublisherOptions>().Bind(configuration.GetSection(PublisherOptions.SectionName));
        services.AddSettingsGroup<GitHubOptions>(configuration, GitHubOptions.SectionName, GitHubOptions.Validate);
        services.AddSingleton(sp => new PostgresPublishMarkerStore(
            new Npgsql.NpgsqlDataSourceBuilder(configuration.GetConnectionString("DefaultDb")
                ?? throw new InvalidOperationException("ConnectionStrings:DefaultDb is not configured")).Build(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<PostgresPublishMarkerStore>()));
        services.AddSingleton<IPublishMarkerStore>(sp => sp.GetRequiredService<PostgresPublishMarkerStore>());

        // the gate is a registration-time decision (WorkersOptions, ADR-0011): read once
        // here — a missing key fails naming Workers:Publisher:Enabled
        if (!configuration.ReadSettingsSection<WorkersOptions>(WorkersOptions.SectionName).Publisher.Enabled)
            return services;

        services.AddSingleton<IGithubWriteApi>(sp =>
        {
            var github = sp.GetRequiredService<IOptionsMonitor<GitHubOptions>>().CurrentValue;
            var pat = PatFile.Read(github.WritePatFile, "GitHub:WritePatFile",
                "the Publisher publishes with a repo-scoped contents+write PAT");
            return new RestGithubWriteApi(GitHubHttp.Initialize(new HttpClient
            {
                BaseAddress = new Uri("https://api.github.com/"),
                Timeout = TimeSpan.FromSeconds(github.HttpTimeoutSeconds),
            }, pat, "pi-agent-publisher"), pat);
        });

        services.AddSingleton<PublisherConsumer>();
        services.AddSingleton<IEventConsumer>(sp => sp.GetRequiredService<PublisherConsumer>());
        services.AddHostedService<EventConsumerRunner<PublisherConsumer>>();
        return services;
    }
}
