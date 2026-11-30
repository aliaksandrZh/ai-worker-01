# One app host: workers become in-process consumers

> **Amendment (persistence).** The database schema is owned centrally by
> `PiAgent.Persistence`: EF Core entities and Fluent configuration define the model,
> and versioned EF Core migrations create and evolve the PostgreSQL schema. A dedicated
> one-shot `Migrator` container applies pending migrations before AppHost starts; AppHost
> does not own the database migration lifecycle. Orchestration state, run registry,
> and publish markers use EF Core for ordinary CRUD; the EventLog keeps PostgreSQL-specific
> SQL for atomic queue operations, deduplication, and dead-letter transitions. The
> Orchestrator shares its EF transaction with event appends through the same Npgsql
> connection. The development database is reset before applying the initial baseline
> migration; existing data is not migrated.

Six executables (RuntimeApi, Orchestrator, Poller, OutboxWorker, BuildWorker,
HostMonitor) each pay the full host tax — Program.cs, DI, health/readyz/metrics
endpoints, heartbeat, Dockerfile, compose entry — on a single-host deployment where the
split buys nothing. We collapse them into **one long-running app host** where Poller,
Orchestration, Run Worker, Publisher and Build Worker are EventLog consumers
([ADR-0002](0002-event-log.md)), gated per instance by a `Workers:` section in the
config plane. The long-running compose stack shrinks to postgres and app; a one-shot
Migrator applies schema changes before AppHost starts. The backup/config-snapshot tooling
and observability stack remain separate. The app host's
entire HTTP surface is `/healthz`, `/readyz`, `/metrics` and the Bridge's
`POST /events` ([ADR-0003](0003-run-worker.md)); `OrchestrationApi` is deleted (tests
call the admission logic in-process, inspection reads the DB), and `MonitorTelemetryApi`
dies with HostMonitor — whose deletion needs no debate: it has no consumer of its
telemetry. The Docker socket is mounted once and shared by the two consumers that need
it. No ports are published to the host (closes OBS-1). Development databases start fresh:
existing schema and data are discarded and the initial EF Core migration becomes the
baseline, since the system has never reached production.

Why: in-process consumers keep every module interface exactly as designed at the
EventLog seam — if a module ever needs to split out again, it leaves as a consumer of
the same events, not as a new HTTP contract.
