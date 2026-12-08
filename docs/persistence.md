# Persistence

PostgreSQL schema and migrations are owned by `src/Persistence/PiAgent.Persistence.csproj`.

`AppDbContext` defines the application tables and their relationships:

- `orch_workflow`, `orch_run` — the Workflow (one per Issue, carries the lifecycle
  status and the agent-branch/review-pin pointers) owns its Runs directly; the Task
  entity of the pipeline model is deleted (ADR-0007). The Workflow's id IS its
  **Workflow GUID** — an Orchestrator-generated uuid (ADR-0010), so a database reset's
  new numeric era can never remap downstream provisioning onto old rows; the id column
  carries no identity sequence and no separate GUID column exists
- `events`, `dead_letter`
- `run_container`
- `orch_vm` — one row per Workflow: the Incus VM's name and daemon port (ADR-0010)
- `publish_marker`
- `repository` — the repository registry (ADR-0011): registered repositories as rows
  (owner/name/enabled/allowlist/PR base branch) — the only configuration in the database

The initial schema is `Migrations/20261129000000_InitialCreate.cs`. The `Migrator` executable applies pending migrations with `Database.MigrateAsync()` as a separate one-shot container before AppHost starts. AppHost only registers the context factory; it does not own database migration lifecycle.

## Adding a migration

Install the EF Core CLI tool if it is not already available:

```sh
dotnet tool install --global dotnet-ef --version 10.0.15
```

Set the database connection string in the environment used by EF tooling:

```sh
export ConnectionStrings__DefaultDb='Host=127.0.0.1;Database=pi_agent;Username=pi_agent;Password=change-me'
```

Create and apply a migration from the repository root:

```sh
dotnet ef migrations add <MigrationName> \
  --project src/Persistence \
  --startup-project src/Hosts/Migrator

dotnet ef database update \
  --project src/Persistence \
  --startup-project src/Hosts/Migrator
```

EF tooling creates the context from the Migrator's `Program.CreateHostBuilder` and
`AddPiPersistence` registration. Keep entity configuration in `AppDbContext`; commit
both the generated migration and the updated `AppDbContextModelSnapshot`.

During the current development stage, the existing database can be reset to apply the
initial baseline. The initial migration is not a data migration from the old bootstrap DDL.

## Query and transaction ownership

All component SQL is raw Npgsql; EF Core is the migration/model surface (the `Migrator`,
`AppDbContext`) plus the wiring-time repository-registry read.
Keep PostgreSQL-specific SQL where its semantics are important:

- EventLog append deduplication and correlation-column writes.
- Queue claiming, acknowledgements, fail/poison transitions, and dead-letter replay.
- Idempotent inserts using `ON CONFLICT DO NOTHING`.

Orchestration state changes and events announcing those changes must stay atomic. The
Orchestrator unit of work therefore uses one raw Npgsql transaction
(`PostgresOrchestrationState`) and hands it to `EventQueueStore` via `WrapTransaction`; the
same transaction commits both the state and event rows.

Foreign keys from `events` and `dead_letter` to workflow and run, and from
`orch_run` to `orch_workflow`, use `ON DELETE RESTRICT`. Do not replace these with
cascading deletes. Event correlation is workflow + run + causation (`workflow_id`,
`run_id`, `causation_id`) — the `task_id` column is gone with the Task entity.
