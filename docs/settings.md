# Settings inventory

Full inventory of configuration as found in the code (the ADR-0011 baseline).
Destinations per ADR-0011: **env** stays in `deploy/.env` (the machine plane —
everything compose or the machine resolves before or without .NET; a published port and
its .NET mirror stay together in env), **file** becomes a value in
`deploy/config/settings.json` (committed, explicit, reload-on-change), **repo-table**
moves into the repository registry in Postgres, **—** is dead or not a Setting.

## deploy/.env

| Variable | Feeds | Destination | Note |
|---|---|---|---|
| `POSTGRES_DB/USER/PASSWORD/HOST_PORT` | postgres, connection strings | env | the DB itself |
| `STORAGE_ROOT`, `STORAGE_HOST_ROOT` | compose bind, `RunWorker:WorkspaceHostRoot` | env | host paths |
| `SECRETS_DIR`, `SECRETS_HOST_DIR` | compose bind, `RunWorker:SecretsHostDir` | env | secret files |
| `RunWorker__StubBehavior` | `RunWorkerOptions.StubBehavior` | env | CI/test lever only |
| `RunWorker__StubSpecApproval` | `RunWorkerOptions.StubSpecApproval` | env | CI/test lever only |
| `RunWorker__IncusCallbackPort` | compose publish + `RunWorkerOptions.IncusCallbackPort` | env | publish value and its .NET mirror stay paired |
| `Incus__BaseImageFingerprint` | `IncusOptions.BaseImageFingerprint` | env | Bootstrap-repaired (Drift) |
| `Incus__Endpoint` | `IncusOptions.Endpoint` | env | |
| `INCUS_BRIDGE_IP` | `IncusOptions.BridgeIp`, compose publish | env | |
| `REGISTRY_HOST_PORT` | compose publish + `IncusOptions.RegistryPort` | env | publish value and its mirror stay paired |
| `LOKI_HOST_PORT`, `GRAFANA_HOST_PORT` | compose publish | env | |
| `GRAFANA_ADMIN_USER/PASSWORD` | grafana | env | |
| `PI_AGENT_GITHUB_PAT_FILE`, `PI_AGENT_GITHUB_WRITE_PAT_FILE` | sync read PAT, Publisher write PAT | env | secret file *paths* only |
| `RunWorker__ProvisionMode` | `RunWorkerEnvOptions.ProvisionMode` | env | machine posture (CI has no Incus); required — a missing value is a startup error |

Compose `environment:` constants (not `.env` variables): `RunWorker__WorkspaceRoot`,
`RunWorker__SecretsDir` — compose bind targets, paired with the mounts.

Removed from `.env`: `RunWorker__IdleSweepSeconds`,
`RunWorker__IdleVmStopMinutes` (→ file). Never added: `RunWorker__ImageTag`,
`RunWorker__AgentNetwork`, `RunWorker__CallbackBaseUrl` are Settings-file keys
(RunWorker group) — compose carries no duplicates of them. The dead
`Publisher__PatFile` was removed with its never-read DTO property.

The pinned service images and build-tool versions (Build group) reach docker compose
interpolation and docker build args through `deploy/config/settings-env.sh`, sourced by
the task recipes — compose carries `${VAR:?...}` references naming the settings key,
the Dockerfiles take the pins as build args with no defaults.

## deploy/config/settings.json (new)

The final inventory after ticket #132's consolidation (the groups the committed file
carries; every consumer reads the file, no duplicate active defaults remain in code,
Dockerfile ENV, Taskfile, compose or shell scripts):

| Setting | Note |
|---|---|
| `RunWorker:IdleSweepSeconds` (60) | |
| `RunWorker:IdleVmStopMinutes` (10) | |
| `RunWorker:RunTimeoutSeconds` (4·3600) | |
| `RunWorker:StopGraceSeconds` (60) | |
| `RunWorker:ContainerUserId` (1000) | |
| `RunWorker:AgentNetwork` (`pi-agent-net`) | compose's network topology keeps its own literal name (infrastructure) |
| `RunWorker:CallbackBaseUrl` (`http://app-host:8080`) | direct mode only |
| `RunWorker:ImageTag` (`latest`) | the task recipes build/tag/push `agent-<profile>:<ImageTag>`; profile Dockerfiles build FROM the base at this tag |
| `RunWorker:ContainerStartTimeoutSeconds` (30) | |
| `RunWorker:ContainerStatusPollIntervalSeconds` (1) | |
| `RunWorker:WatchdogPollIntervalSeconds` (30) | |
| `Incus:VmCpu` (6), `Incus:VmMemory` (`6GiB`) | future per-repo candidate |
| `Incus:MaxActiveVms` (3) | the VM capacity limit |
| `Incus:DaemonPortBase` (23000), `DaemonPortRange` (200) | |
| `Incus:VmStartTimeoutSeconds` (120), `DaemonRestartTimeoutSeconds` (30), `VmAgentBootTimeoutSeconds` (60) | |
| `Incus:WorkspaceRoot` (`/var/lib/pi-agent/workspaces`) | VM-internal path (no compose pairing) |
| `Incus:DaemonDropInName` (`40-tcp-listener.conf`) | the base image bakes the same name — the build script reads the same key |
| `Incus:BridgeNetwork` (`incusbr0`) | the build/bootstrap scripts read the same key |
| `Incus:DockerDaemonPort` (2375) | one value across the runtime and the image-building paths |
| `Incus:BaseImageAlias` (`azh-run-base`), `Incus:BaseImageBuildVm` (`azh-img-build`) | |
| `Incus:OperationWaitSeconds` (600) | |
| `Incus:ConnectTimeoutSeconds` (5) | |
| `Incus:ReadinessTimeoutSeconds` (3) | |
| `Incus:AgentBootPollIntervalSeconds` (1) | |
| `Incus:DaemonPollIntervalSeconds` (1) | |
| `Docker:SocketPath` (`/var/run/docker.sock`) | |
| `Docker:SocketConnectTimeoutSeconds` (5) | every socket/TCP Docker connect |
| `Docker:ReadinessConnectTimeoutSeconds` (2), `ReadinessRequestTimeoutSeconds` (3) | |
| `GitHub:HttpTimeoutSeconds` (30) | both GitHub clients |
| `GithubSync:PageSize` (100) | issues, comments, reviews |
| `Bridge:HttpDeliveryTimeoutSeconds` (30) | callback HTTP delivery |
| `Bridge:RetryBackoffSeconds` (`1,2,4,8,16,30`) | spooled events' retry sequence |
| `Bridge:TerminalRetryIntervalSeconds` (30) | never-dropped terminal retries |
| `Bridge:EmptySpoolPollIntervalMs` (200) | |
| `Bridge:RpcCommandTimeoutMs` (60000) | |
| `Bridge:StopSettleWaitMs` (30000), `StdinGraceMs` (10000), `SigtermGraceMs` (5000) | graceful-stop budgets |
| `Bridge:ChildProcessPollIntervalMs` (250), `ChildProcessWaitIntervalMs` (3000) | child-process termination checks |
| `Bridge:InputFile` (`/run/input.json`), `Workspace` (`/workspace`), `SessionDir` (`/session`), `LogsDir` (`/logs`), `SpoolDir` (`/spool`) | also the worker's container bind targets |
| `Bridge:MaxLogMb` (50) | |
| `Bridge:GitAuthorName` (`pi-coder-agent`), `GitAuthorEmail` (`pi-coder-agent@users.noreply.github.com`) | |
| `Bridge:AgentManifest` (`/opt/pi-agent/profile/agent.json`) | worker-injected |
| `Bridge:CcCompletionGuard` (empty = off) | deliberately off — the azh-worker's clarify/spec runs settle without a pushed branch |
| `Bridge:StubStayAlive` (false) | test switch |
| `Build:PiVersion` (1.6.0), `NodeImage`, `DotnetSdkImage`, `DotnetAspnetImage`, `DockerCliImage`, `DockerComposeImage`, `GhVersion` | build args from `settings-env.sh` |
| `Build:PostgresImage`, `RegistryImage`, `LokiImage`, `AlloyImage`, `GrafanaImage` | compose interpolation from `settings-env.sh` |
| `Build:DockerCeVersion` (5:29.10.1-1~ubuntu.24.04~noble), `Build:LazydockerVersion` (0.25.2) | rendered into the install script's pins and the published image description |
| `Orchestrator:MinCommandPermission` (`write`) | |
| `Orchestrator:WorkerProfile` (`azh-worker`) | profile *name*, not agent settings |
| `Orchestrator:MaxRunRetries` (2) | |
| `Orchestrator:DefaultBranchFallback` (`main`) | |
| `Orchestrator:ProfileSecrets` | names only; frozen in run_scheduled |
| `Orchestrator:ProfileResumeSession` | frozen in run_scheduled |
| `Orchestrator:StatusLabels` (5 labels) | |
| `Orchestrator:AwaitingUserLabel` (`awaiting-user`) | |
| `EventLog:PollIntervalSeconds` (2), `VisibilityTimeoutSeconds` (300), `MaxAttempts` (5), `Batch` (10) | delivery tuning |
| `GithubSync:PollIntervalSeconds` (60) | |
| `GithubSync:BotLogin` | |

Stays hardcoded *in code* or env-class wiring, not user-facing settings:
`RunWorker:WorkspaceHostRoot` / `SecretsHostDir` (compose-derived env overrides),
`Incus:CertificateFile`, `Incus:BridgeIp`, `Incus:ServerFingerprint`,
`Incus:BaseImageFingerprint`, `Incus:Endpoint`, `Incus:Project` (machine/machine-derived).

Dead: `Publisher:PatFile` — removed (bound but never read); the Publisher's credential
comes from `PI_AGENT_GITHUB_WRITE_PAT_FILE` (see the `.env` table).

The Bridge group's values reach the agent container as env injected by the Run Worker
(the `PI_*` / `BRIDGE_*` / `GIT_AUTHOR_*` / `AGENT_MANIFEST` / `CC_COMPLETION_GUARD` /
`STUB_STAY_ALIVE` variables): the bridge, the entry, the MCP server and the stub read
env and fail loudly when a value is missing — the image carries no second copy
(no Dockerfile ENV defaults, no inline fallbacks).

## Deferred: the Incus helper scripts' ENV variables (ticket #132, pending agreement)

The two base-image build version ENV knobs were later agreed INTO the settings file (the
owner's call after the initial deferral): they are now `Build:DockerCeVersion` and
`Build:LazydockerVersion` — the build script renders them into the install script's pins
and the published image description, and no longer accepts script-level overrides.

Still deferred, semantics unchanged, pending a separate decision:

| Variable | Script | Today's default / consumer | Purpose |
|---|---|---|---|
| `PROJECT` | `deploy/incus/projects/setup-azh-project.sh`, `teardown-azh-project.sh`, `bootstrap.sh` | default `azh` in each script | the Incus project the hardened transport is scoped to (the machine plane carries the same value as `Incus:Project` via compose) |
| `FORCE` | `deploy/incus/projects/teardown-azh-project.sh` | default off (`0`) | stops and deletes the project's instances before deleting a non-empty project |

## deploy/config/repositories.json → Postgres (repo-table)

| Key | Destination |
|---|---|
| `repositories[]` (owner/name/enabled) | **repo-table** |
| `repositories[].allowlist` | **repo-table** |
| `repositories[].default_branch` | **repo-table** |

## deploy/config/system.json → deleted

| Key | Destination |
|---|---|
| `github.bot_login`, `poll_interval` | file (`GithubSync`) |
| `profile_secrets`, `profile_resume_session` | file (`Orchestrator`) |
| `poll_overlap`, `per_page`, `max_concurrent_runs`, `startup_timeout`, `idle_timeout`, `max_run_duration`, `heartbeat_interval`, `max_log_size`, `max_artifact_size` | **—** dead — declared, never read (`per_page` now lives in the file as `GithubSync:PageSize`); drop, or re-create deliberately if a consumer wants it |

## Not settings (stays as is)

- Secret **values** in `secrets/` (never enter the file or DB), Grafana admin creds.
- Agent settings: profiles, Agent packages, Skills, baked image content — out of scope.
- `Taskfile.yml`, compose service topology, logging pipeline config in `deploy/logging/`.
