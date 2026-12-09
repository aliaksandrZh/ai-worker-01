# pi-agent control plane

The real implementation of the event-driven design (ADR-0002..0007): one app host runs
the whole control plane as EventLog consumers. Repo overview + main flow: root `../README.md`;
component contracts: `../docs/{orchestrator,eventlog,run-worker,publisher,github-sync,persistence}.md`;
worker loop: `../docs/flows/`.

## Stack (finalized)

**.NET 10** (ASP.NET Core minimal APIs) · **PostgreSQL** via Npgsql + EF Core. The
central `Persistence/` project owns the EF model and migrations; component SQL is raw
Npgsql (the EventLog's queue operations and the state/marker stores — ADR-0004 amendment) · **xUnit** (some suites spin a Testcontainers postgres — Docker
required for `dotnet test`) · single-host deployment: services speak on the private
compose network; CI (`.github/workflows/ci.yml`) runs the .NET suites and the bridge
node test suite on every pull request.

## Layout

| path | what |
|---|---|
| `Platform/` | cross-module plumbing: JSON logging + correlation, `/healthz` `/readyz` `/metrics`, Docker-socket readiness |
| `Persistence/` | central EF Core model, PostgreSQL mapping, and versioned schema migrations |
| `Events/` | the EventLog module: typed event vocabulary (`Events/`), `IEventLog` + Postgres adapter (SKIP LOCKED claim, per-stream order, visibility timeout, dead-letter + replay), in-memory adapter, consumer runner (`Delivery/`) |
| `Orchestration/` | the Orchestrator — a pure event reactor: Workflow → Run state machines, command admission and wake rules, one active Run per Workflow, retry/cancel policy, publication routing; Postgres + in-memory state adapters |
| `GithubSync/` | the sync — stateless GitHub polling (the fingerprint is the cursor); command parsing at the edge (`start` / `stop` / `resume`; author permission travels in the payload); emits sync events + `user_command` |
| `Publisher/` | the only GitHub write path: a consumer of `publish_*` events, key-once idempotent; rate-limit handling lives here, nowhere else |
| `RunWorker/` | container provisioning + supervision: claims `run_scheduled`, writes the run tree (input.json pointers, secret binds), per-run tokens, the `POST /events` egress endpoint, the watchdog |
| `Hosts/AppHost/` | the single executable wiring all consumers behind worker gates (`Workers:*:Enabled`) |
| `Hosts/Migrator/` | one-shot executable that applies EF Core migrations before AppHost starts |
| `tests/` | `Architecture.Tests` (module boundaries), `Events.Tests`, `RunWorker.Tests`, `Platform.Tests`, `Workflow.Tests` |
| `Dockerfile` | one multi-stage build for AppHost and Migrator (`--build-arg SERVICE=AppHost` or `Migrator`) |

Outside `src/` (repo root):

| path | what |
|---|---|
| `deploy/config/` | configuration-plane JSON: `settings.json` (`//` comments allowed) — mounted read-only at the config root |
| `agents/` | the agents: per-agent `agent.json` (name, clone_mode, tools, system_prompt/prompt path) + baked prompt; `agents/_runtime/` is the shared runtime — the Runtime Bridge and MCP server sources, the ONE entry, the base Dockerfile |
| `deploy/` | `compose.yaml` (postgres + one-shot migrator + app-host + observability stack, private network `pi-agent-net`), `.env.example`, logging config (`logging/`) |
| `secrets/` | host-managed secret files (gitignored), mounted read-only into app-host and bound into agent containers at provisioning |

## Quick start

```sh
task run                  # postgres → migrator → app-host + logging stack; --wait gates a green start
                          # after any src/ change: task rebuild first, then task run
# compose parses the whole file, so even an exec needs the settings-exported build values
source deploy/config/settings-env.sh \
  && docker compose --env-file deploy/.env -f deploy/compose.yaml exec app-host curl -sf localhost:8080/healthz
task log                  # each service logs JSON lines
open http://localhost:3000 # the same logs in one place: "Pi Agent Logs" dashboard (admin / GRAFANA_ADMIN_PASSWORD)
task down
```

`task run` copies `deploy/.env.example` → `deploy/.env` on first run. The app host
provisions agent containers itself over the Docker socket (`RunWorker`), so no external
orchestrator is involved; no host port is published for it (reach it through the compose
network).

Host-run debugging (Rider): `task dev-db` (postgres on 127.0.0.1:5432), then `task dev-app`
(migrator + app-host with the right environment).

## Configuration plane

JSON in `deploy/config/` is the desired configuration; PostgreSQL holds the runtime state
(the EventLog + orchestration state + dead-letter + Publisher markers — nothing else;
there is no GitHub mirror, agents read GitHub themselves per ADR-0006). The
repository registry is the one exception (ADR-0011): registered repositories are Postgres
rows, not configuration-plane JSON — registering a repository is a data operation.

- `settings.json` — the settings file (ADR-0011): the Settings groups, every value
  explicit (`GithubSync`, the `Orchestrator` group with the profile maps
  `ProfileSecrets`/`ProfileResumeSession` — keyed by the agent profile).
- `agents/<name>/agent.json` — the agent's tools (a subset of the ONE catalog
  `agents/_runtime/tools.json`) + clone_mode + prompt path; the single source for the
  generated `mcp.json` (built into the image).

Before `task run`: create the secret files and align identities

```sh
mkdir -p secrets && printf '<your-pat>' > secrets/github-sync-pat.txt   # gitignored
#   → the PAT's login (GET /user) must equal GithubSync:BotLogin in deploy/config/settings.json
printf '<your-write-pat>' > secrets/github-write-pat.txt               # the agent-side write path (gh + git push)
```

Agent profiles name their own secrets in `deploy/config/settings.json`
(`Orchestrator:ProfileSecrets`) —
the Orchestrator freezes the names into the Run at scheduling and the Run Worker binds the
host files read-only at `/run/secrets/<name>`: the write PAT for the azh-worker (its own
GitHub writes — git push and `gh`, ADR-0008). Missing secret file → fail-closed
(`run_failed`, cause `secret_missing`).

## Ports and exposure

| exposure | port | why |
|---|---|---|
| postgres | `127.0.0.1:5432` (dev only) | local pgAdmin/debugging |
| loki | `127.0.0.1:3100` | log lake |
| grafana | `127.0.0.1:3000` | the provisioned log dashboard |
| app-host, agent containers | private network only | no external exposure; health via `docker compose exec` |

## Metrics baseline

`/metrics` on the app host is a minimal JSON baseline — service name + timestamp
(`Platform/Http/PlatformEndpointExtensions.cs`); liveness/readiness live on `/healthz`
`/readyz`. Grafana/Loki carry the observability load.

## Agent images

```sh
task build-agents          # agent-runtime-base:latest, then agent-<profile>:latest (idempotent, no version tags)
```

The shared runtime is assembled once as `agent-runtime-base` from `agents/_runtime/`
(pinned pi + Bridge + MCP bundle built at image build + the ONE
entry; OCI label `pi.version`). Each profile is a slim layer over it: `agent.json` + the
baked prompt + the baked skills (+ the .NET SDK for the azh-worker); `mcp.json` is
generated from the manifest at build. The stub agent (also on the base) drives the
failure/human levers (`RunWorker:StubBehavior` in the settings file — `succeed |
no_completion | escalate | bad_payload | … | worker_loop`) and the worker_loop lever's
spec-approval gate (`RunWorker:StubSpecApproval`).

## A Run end-to-end

`run_scheduled` (Orchestrator, all pointers filled from Workflow state) → the worker
writes the run tree (`input.json` — pointers only) and binds the profile's secrets →
container `pi-session-<id>` (image `agent-<profile>:latest`) → the shared entry clones by
`clone_mode` (`plain` / `branch-continue` / `pinned-review` / `none` — the review base is
derived locally via merge-base) → the Runtime Bridge launches pi in `--mode rpc` with the pointers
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
