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

// The single app host (docs/adr/0004): EventLog consumers register here stage by stage.
// So far: the EventLog + the Orchestrator reactor (docs/orchestrator.md).

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddPiJsonLogging("app-host");
// the settings file (ADR-0011) joins the config plane before any Settings group binds it
builder.Configuration.AddSettingsFile(builder.Configuration["PI_AGENT_CONFIG_DIR"]);
builder.Services.AddEventLog(builder.Configuration);
builder.Services.AddPiPersistence(builder.Configuration); // the shared EF model the Orchestration read side queries
builder.Services.AddOrchestrator(builder.Configuration);
builder.Services.AddPublisher(builder.Configuration);
builder.Services.AddGithubSync(builder.Configuration);

builder.Services.AddRunWorker(builder.Configuration);

var app = builder.Build();
app.MapPiEndpoints();
app.MapRunWorker();
app.Run();


public partial class Program;
