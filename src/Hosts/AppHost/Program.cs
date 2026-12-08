using Microsoft.Extensions.Hosting;
using PiAgent.Events.Delivery;
using PiAgent.Events.Postgres;
using PiAgent.GithubSync;
using PiAgent.Orchestration;
using PiAgent.Persistence;
using PiAgent.RunWorker;
using PiAgent.Publisher;
using PiAgent.Platform.Config;
using PiAgent.Platform.Http;
using PiAgent.Platform.Logging;

// The single app host (docs/adr/0004): every EventLog consumer module registers here.

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddPiJsonLogging("app-host");
// Config source order (ADR-0011): the settings file first, the environment variables
// after it — the committed settings.json is the single home of every setting, and the
// env (deploy/.env through compose; dev/env/shared.env for a host-run app host) remains
// the override channel for machine-specific values. The file's location comes straight
// from the process environment: the config stack does not exist yet at this point.
builder.Configuration.Sources.Clear();
builder.Configuration.AddSettingsFile(Environment.GetEnvironmentVariable("PI_AGENT_CONFIG_DIR"));
builder.Configuration.AddEnvironmentVariables();
if (args.Length > 0)
    builder.Configuration.AddCommandLine(args);
builder.Services.AddEventLog(builder.Configuration);
builder.Services.AddPiPersistence(builder.Configuration); // the shared EF model (registry reads + migrations)
builder.Services.AddOrchestrator(builder.Configuration);
builder.Services.AddPublisher(builder.Configuration);
builder.Services.AddGithubSync(builder.Configuration);

builder.Services.AddRunWorker(builder.Configuration);

var app = builder.Build();
app.MapPiEndpoints();
app.MapRunWorker();
app.Run();


public partial class Program;
