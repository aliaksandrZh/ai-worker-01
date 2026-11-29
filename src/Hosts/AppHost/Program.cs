using Microsoft.Extensions.Hosting;
using PiAgent.Events.Delivery;
using PiAgent.Events.Postgres;
using PiAgent.GithubSync;
using PiAgent.Orchestration;
using PiAgent.RunWorker;
using PiAgent.Persistence;
using PiAgent.Publisher;
using PiAgent.Platform.Http;
using PiAgent.Platform.Logging;

// The single app host (docs/adr/0004): EventLog consumers register here stage by stage.
// So far: the EventLog + the Orchestrator reactor (docs/orchestrator.md).

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddPiJsonLogging("app-host");
builder.Services.AddPiPersistence(builder.Configuration);
builder.Services.AddEventLog(builder.Configuration);
builder.Services.AddOrchestrator(builder.Configuration);
builder.Services.AddPublisher(builder.Configuration);
builder.Services.AddGithubSync(builder.Configuration);

// the worker's hosted services (recovery, consumer, watchdog) must start AFTER SchemaBootstrap:
// provisioning inserts into run_container (FK → orch_run) and reads the run input pointers
builder.Services.AddRunWorker(builder.Configuration);

var app = builder.Build();
app.MapPiEndpoints();
app.MapRunWorker();
app.Run();


public partial class Program;
