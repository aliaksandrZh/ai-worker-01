using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PiAgent.Persistence;

public static class PersistenceServiceCollectionExtensions
{
    public static IServiceCollection AddPiPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultDb")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultDb is not configured");
        services.AddDbContextFactory<AppDbContext>(options =>
            options.UseNpgsql(connectionString, postgres => postgres.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName))
                .UseSnakeCaseNamingConvention());
        services.AddHostedService<DatabaseMigrationService>();

        return services;
    }
}
