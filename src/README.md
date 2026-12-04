# pi-agent control plane

The real implementation of the event-driven design (ADR-0002..0007): one app host runs
the whole control plane as EventLog consumers. Repo overview + main flow: root `../README.md`;
component contracts: `../docs/{orchestrator,eventlog,run-worker,publisher,github-sync,persistence}.md`;
worker loop: `../docs/flows/`.

## Stack (finalized)

**.NET 10** (ASP.NET Core minimal APIs) · **PostgreSQL** via Npgsql + EF Core. The
central `Persistence/` project owns the EF model and migrations; standard CRUD uses EF
Core, while the EventLog keeps PostgreSQL-specific SQL for queue operations
(ADR-0004 amendment) · **xUnit** (some suites spin a Testcontainers postgres — Docker
required for `dotnet test`) · single-host deployment: services speak on the private
compose network; CI (`.github/workflows/ci.yml`) runs the .NET suites and the bridge
node test suite on every pull request.

## Layout

| path | what |
|---|---|
| `Platform/` | cross-module plumbing: JSON logging + correlation, `/healthz` `/readyz` `/metrics`, worker heartbeat loop, Docker-socket readiness |
| `Persistence/` | central EF Core model, PostgreSQL mapping, and versioned schema migrations |
| `Events/` | the EventLog module: typed event vocabulary (`Events/`), `IEventLog` + Postgres adapter (SKIP LOCKED claim, per-stream order, visibility timeout, dead-letter + replay), in-memory adapter, consumer runner (`Delivery/`) |
| `Orchestration/` | the Orchestrator — a pure event reactor: Workflow → Run state machines, command admission and wake rules, one active Run per Workflow, retry/cancel policy, publication routing; Postgres + in-memory state adapters |
| `GithubSync/` | the Poller — cursor-diff GitHub polling; command parsing at the edge (`start` / `stop` / `resume`; author permission travels in the payload); emits sync events + `user_command`; the working-set seam (registered repositories resolve from the DB per cycle, ADR-0010) |
| `Publisher/` | the only GitHub write path: a consumer of `publish_*` events, key-once idempotent; rate-limit handling lives here, nowhere else |
| `RunWorker/` | container provisioning + supervision: claims `run_scheduled`, writes the run tree (input.json pointers, secret binds), per-run tokens, the `POST /events` egress endpoint, the watchdog |
| `Hosts/AppHost/` | the single executable wiring all consumers behind worker gates (`Workers:*:Enabled`) + the registered-repositories Blazor UI (`/ui/repositories`, ADR-0010) |
| `Hosts/Migrator/` | one-shot executable that applies EF Core migrations before AppHost starts |
| `tests/` | `Architecture.Tests` (module boundaries), `AppHost.Tests` (the repositories UI + directory + working-set source), `Events.Tests`, `RunWorker.Tests`, `Platform.Tests`, `Workflow.Tests` |
| `Dockerfile` | one multi-stage build for AppHost and Migrator (`--build-arg SERVICE=AppHost` or `Migrator`) |

Outside `src/` (repo root):

| path | what |
|---|---|
| `deploy/config/` | configuration-plane JSON: `system.json` (`//` comments allowed) — mounted read-only at the config root; registered repositories live in the database instead (ADR-0010) |
| `agents/` | the agents: per-agent `agent.json` (name, clone_mode, tools, prompt) + baked prompt; `agents/_runtime/` is the shared runtime — the Runtime Bridge and MCP server sources, the ONE entry, the base Dockerfile |
| `deploy/` | `compose.yaml` (postgres + one-shot migrator + app-host + observability stack, private network `pi-agent-net`), `.env.example`, logging config (`logging/`) |
| `secrets/` | host-managed secret files (gitignored), mounted read-only into app-host and bound into agent containers at provisioning |

## Quick start

```sh
task stack                # postgres → migrator → app-host + logging stack; --wait gates a green start
                          # after any src/ change: task stack-rebuild first, then task stack
docker compose --env-file deploy/.env -f deploy/compose.yaml exec app-host curl -sf localhost:8080/healthz
task stack-logs           # each service logs JSON lines
open http://localhost:3000 # the same logs in one place: "Pi Agent Logs" dashboard (admin / GRAFANA_ADMIN_PASSWORD)
task stack-down
```

`task stack` copies `deploy/.env.example` → `deploy/.env` on first run. The app host
provisions agent containers itself over the Docker socket (`RunWorker`), so no external
orchestrator is involved; no host port is published for it (reach it through the compose
network — closes OBS-1).

Host-run debugging (Rider): `task dev-db` (postgres on 127.0.0.1:5432), run `Migrator` once
with `dev/env/shared.env`, then start AppHost with the same environment.

## Configuration plane

JSON in `deploy/config/` is the desired configuration; PostgreSQL holds the runtime state
(the EventLog + orchestration state + cursors + dead-letter + Publisher markers — nothing
else; there is no GitHub mirror, agents read GitHub themselves per ADR-0006).

- `system.json` — `github.bot_login` + operational knobs + the profile maps
  (`profile_secrets`, `profile_resume_session` — keyed by the agent profile).
- Registered repositories are **not** config plane: they live in the `orch_repository`
  table and are managed through the AppHost's `/ui/repositories` Blazor pages (ADR-0010).
- `agents/<name>/agent.json` — the agent's tools (a subset of the ONE catalog
  `agents/_runtime/tools.json`) + clone_mode + prompt path; the single source for the
  generated `mcp.json` (built into the image).

Before `task stack`: create the secret files and align identities

```sh
mkdir -p secrets && printf '<your-pat>' > secrets/github-sync-pat.txt   # gitignored
#   → the PAT's login (GET /user) must equal github.bot_login in deploy/config/system.json
printf '<your-write-pat>' > secrets/github-write-pat.txt               # the Publisher's single write path
```

Agent profiles name their own secrets in `deploy/config/system.json` (`profile_secrets`) —
the Orchestrator freezes the names into the Run at scheduling and the Run Worker binds the
host files read-only at `/run/secrets/<name>`: the write PAT for the azh-worker (git push
only, ADR-0001 carve-out). Missing secret file → fail-closed (`run_failed`, cause
`secret_missing`).

## Ports and exposure

| exposure | port | why |
|---|---|---|
| postgres | `127.0.0.1:5432` (dev only) | local pgAdmin/debugging |
| loki | `127.0.0.1:3100` | log lake |
| grafana | `127.0.0.1:3000` | the provisioned log dashboard |
| repositories UI | `127.0.0.1:8081` (dev only) | the AppHost's `/ui/repositories` Blazor pages (ADR-0010) |
| app-host, agent containers | private network only | no external exposure; health via `docker compose exec` |

## Metrics baseline

`/metrics` on the app host is a JSON baseline (`Platform/Http/PlatformEndpointExtensions.cs`):
liveness/readiness of the shared dependencies plus per-worker heartbeat state — a starting
point, not a metrics system; Grafana/Loki carry the observability load for now.

## Agent images

```sh
task build-agents          # agent-runtime-base:latest, then agent-<profile>:latest (idempotent, no version tags)
```

The shared runtime is assembled once as `agent-runtime-base` from `agents/_runtime/`
(pinned pi + Bridge + MCP bundle built at image build + the ONE
entry; OCI label `pi.version`). Each profile is a slim layer over it: `agent.json` + the
baked prompt + the baked skills (+ the .NET SDK for the azh-worker); `mcp.json` is
generated from the manifest at build. The stub agent (also on the base) drives the
failure/human levers (`RUN_WORKER_STUB_BEHAVIOR`: `succeed | no_completion | escalate |
bad_payload | … | worker_loop`) and the worker_loop lever's spec-approval gate
(`RUN_WORKER_STUB_SPEC_APPROVAL`).

## A Run end-to-end

`run_scheduled` (Orchestrator, all pointers filled from Workflow state) → the worker
writes the run tree (`input.json` — pointers only) and binds the profile's secrets →
container `pi-session-<id>` (image `agent-<profile>:latest`) → the shared entry clones by
`clone_mode` (`plain` / `branch-continue` / `pinned-review` — the review base is derived
locally via merge-base) → the Runtime Bridge launches pi in `--mode rpc` with the pointers
prompt → every communication tool call the bridge observes becomes one deterministic
`tool` callback (`POST /events`, per-run token) → the worker translates it into the typed
event on the root item's stream (dedup by `eventId`; the full payload is the JSONB audit)
→ the Orchestrator reacts (Status labels + system notifications via the Publisher,
escalations parked `waiting_for_human`, retry policy) → `report_completion` observed →
terminal `completed` (summary + git facts + session path) → `RunCompleted` (carries
Branch/CommitSha) → a Run that reported the PR it created itself (`pr_reported`) records
the head PR and delivers the Workflow; a Run with pushed commits but no reported PR parks
`waiting_for_human` with a system notification. A Run
without the observed completion call settles `run_failed` (`outcome_missing`) — the
retry policy takes over.
