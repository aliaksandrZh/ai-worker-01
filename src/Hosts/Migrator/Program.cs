using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiAgent.Persistence;

namespace PiAgent.Migrator;

public static class Program
{
    public static async Task Main(string[] args)
    {
        using var host = CreateHostBuilder(args).Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Migrator");
        var contextFactory = host.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();

        logger.LogInformation("Applying database migrations");

        await using var context = await contextFactory.CreateDbContextAsync();
        await context.Database.MigrateAsync();

        logger.LogInformation("Database migrations applied");
    }

    public static IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args)
            .ConfigureServices((context, services) => services.AddPiPersistence(context.Configuration));
}
