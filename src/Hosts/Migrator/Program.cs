using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiAgent.Persistence;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddPiPersistence(builder.Configuration);

using var host = builder.Build();
var logger = host.Services.GetRequiredService<ILogger<Program>>();
var contextFactory = host.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();

logger.LogInformation("Applying database migrations");

await using var context = await contextFactory.CreateDbContextAsync();
await context.Database.MigrateAsync();

logger.LogInformation("Database migrations applied");
