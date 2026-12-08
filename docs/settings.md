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

| Setting | Source (pre-#132) | Note |
|---|---|---|
| `RunWorker:IdleSweepSeconds` (60) | migrated from `.env` (#122) | |
| `RunWorker:IdleVmStopMinutes` (10) | env | |
| `RunWorker:RunTimeoutSeconds` (4·3600) | hardcoded | |
| `RunWorker:StopGraceSeconds` (60) | hardcoded | |
| `RunWorker:ContainerUserId` (1000) | hardcoded | |
| `RunWorker:AgentNetwork` (`pi-agent-net`) | hardcoded | compose's network topology keeps its own literal name (infrastructure) |
| `RunWorker:CallbackBaseUrl` (`http://app-host:8080`) | hardcoded | direct mode only |
| `RunWorker:ImageTag` (`latest`) | hardcoded + Taskfile/compose `:latest` | the task recipes build/tag/push `agent-<profile>:<ImageTag>`; profile Dockerfiles build FROM the base at this tag |
| `RunWorker:ContainerStartTimeoutSeconds` (30) | hardcoded (`RunWorkerConsumer`) | |
| `RunWorker:ContainerStatusPollIntervalSeconds` (1) | hardcoded (`ContainerProvisioner`) | |
| `RunWorker:WatchdogPollIntervalSeconds` (30) | hardcoded (`RunWatchdog`) | |
| `Incus:VmCpu` (6), `Incus:VmMemory` (`6GiB`) | hardcoded | future per-repo candidate |
| `Incus:MaxActiveVms` (3) | hardcoded | the VM capacity limit |
| `Incus:DaemonPortBase` (23000), `DaemonPortRange` (200) | hardcoded | |
| `Incus:VmStartTimeoutSeconds` (120), `DaemonRestartTimeoutSeconds` (30), `VmAgentBootTimeoutSeconds` (60) | hardcoded | |
| `Incus:WorkspaceRoot` (`/var/lib/pi-agent/workspaces`) | hardcoded | VM-internal path (no compose pairing) |
| `Incus:DaemonDropInName` (`40-tcp-listener.conf`) | hardcoded | the base image bakes the same name — the build script reads the same key |
| `Incus:BridgeNetwork` (`incusbr0`) | hardcoded const + scripts | the build/bootstrap scripts read the same key |
| `Incus:DockerDaemonPort` (2375) | hardcoded (`WorkflowVmManager`, drop-in, install script) | one value across the runtime and the image-building paths |
| `Incus:BaseImageAlias` (`azh-run-base`), `Incus:BaseImageBuildVm` (`azh-img-build`) | hardcoded (`build-azh-run-base.sh`, `bootstrap.sh`) | |
| `Incus:OperationWaitSeconds` (600) | hardcoded (`IncusProvisioningClient`) | |
| `Incus:ConnectTimeoutSeconds` (5) | hardcoded (`IncusTlsClient`) | |
| `Incus:ReadinessTimeoutSeconds` (3) | hardcoded (`IncusReadinessCheck`) | |
| `Incus:AgentBootPollIntervalSeconds` (1) | hardcoded (`IncusProvisioningClient`) | |
| `Incus:DaemonPollIntervalSeconds` (1) | hardcoded (`WorkflowVmManager`) | |
| `Docker:SocketPath` (`/var/run/docker.sock`) | hardcoded (`DockerOptions` default) | |
| `Docker:SocketConnectTimeoutSeconds` (5) | hardcoded (`SocketHttpClient`) | every socket/TCP Docker connect |
| `Docker:ReadinessConnectTimeoutSeconds` (2), `ReadinessRequestTimeoutSeconds` (3) | hardcoded (`DockerSocketReadinessCheck`) | |
| `GitHub:HttpTimeoutSeconds` (30) | hardcoded (`GithubSync` + `Publisher` registrations) | both GitHub clients |
| `GithubSync:PageSize` (100) | hardcoded (`RestGithubReadApi` per_page) | issues, comments, reviews |
| `Bridge:HttpDeliveryTimeoutSeconds` (30) | hardcoded (`bridge.mjs`) | callback HTTP delivery |
| `Bridge:RetryBackoffSeconds` (`1,2,4,8,16,30`) | hardcoded (`bridge.mjs`) | spooled events' retry sequence |
| `Bridge:TerminalRetryIntervalSeconds` (30) | hardcoded (`bridge.mjs`) | never-dropped terminal retries |
| `Bridge:EmptySpoolPollIntervalMs` (200) | hardcoded (`bridge.mjs`) | |
| `Bridge:RpcCommandTimeoutMs` (60000) | hardcoded (`rpc.mjs`) | |
| `Bridge:StopSettleWaitMs` (30000), `StdinGraceMs` (10000), `SigtermGraceMs` (5000) | hardcoded (`stop.mjs`) | graceful-stop budgets |
| `Bridge:ChildProcessPollIntervalMs` (250), `ChildProcessWaitIntervalMs` (3000) | hardcoded (`stop.mjs`) | child-process termination checks |
| `Bridge:InputFile` (`/run/input.json`), `Workspace` (`/workspace`), `SessionDir` (`/session`), `LogsDir` (`/logs`), `SpoolDir` (`/spool`) | inline env fallbacks (`bridge.mjs`) | also the worker's container bind targets |
| `Bridge:MaxLogMb` (50) | inline env fallback (`bridge.mjs`) | |
| `Bridge:GitAuthorName` (`pi-coder-agent`), `GitAuthorEmail` (`pi-coder-agent@users.noreply.github.com`) | inline shell fallbacks (`entry`) | |
| `Bridge:AgentManifest` (`/opt/pi-agent/profile/agent.json`) | env-only fallback (`server.mjs`) | worker-injected |
| `Bridge:CcCompletionGuard` (empty = off) | env-only (`server.mjs`), never set | deliberately off — the azh-worker's clarify/spec runs settle without a pushed branch |
| `Bridge:StubStayAlive` (false) | env-only (`pi-stub.mjs`) | test switch |
| `Build:PiVersion` (1.6.0), `NodeImage`, `DotnetSdkImage`, `DotnetAspnetImage`, `DockerCliImage`, `DockerComposeImage`, `GhVersion` | Dockerfile ARG defaults | build args from `settings-env.sh` |
| `Build:PostgresImage`, `RegistryImage`, `LokiImage`, `AlloyImage`, `GrafanaImage` | compose `image:` literals | compose interpolation from `settings-env.sh` |
| `Orchestrator:MinCommandPermission` (`write`) | hardcoded | |
| `Orchestrator:WorkerProfile` (`azh-worker`) | hardcoded | profile *name*, not agent settings |
| `Orchestrator:MaxRunRetries` (2) | hardcoded | |
| `Orchestrator:DefaultBranchFallback` (`main`) | hardcoded | |
| `Orchestrator:ProfileSecrets` | migrated from system.json | names only; frozen in run_scheduled |
| `Orchestrator:ProfileResumeSession` | migrated from system.json | frozen in run_scheduled |
| `Orchestrator:StatusLabels` (5 labels) | hardcoded | |
| `Orchestrator:AwaitingUserLabel` (`awaiting-user`) | hardcoded | |
| `EventLog:PollIntervalSeconds` (2), `VisibilityTimeoutSeconds` (300), `MaxAttempts` (5), `Batch` (10) | hardcoded | delivery tuning |
| `GithubSync:PollIntervalSeconds` (60) | migrated from system.json `poll_interval` | |
| `GithubSync:BotLogin` | migrated from system.json `github.bot_login` | |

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

The script-specific ENV variables below were identified for centralization but a separate
decision is pending on whether they belong in the settings file or remain command-level
overrides. Their semantics are unchanged; they are recorded here as the agreed inventory:

| Variable | Script | Today's default / consumer | Purpose |
|---|---|---|---|
| `DOCKER_VERSION` | `deploy/incus/images/build-azh-run-base.sh` | default `5:29.10.1-1~ubuntu.24.04~noble` in the script; rendered into the install script's docker-ce pin and the published description | the base VM image's pinned docker-ce version |
| `LAZYDOCKER_VERSION` | `deploy/incus/images/build-azh-run-base.sh` | default `0.25.2` in the script; rendered into the install script's lazydocker pin, its checksum check and the published description | the pinned lazydocker release |
| `PROJECT` | `deploy/incus/projects/setup-azh-project.sh`, `teardown-azh-project.sh`, `bootstrap.sh` | default `azh` in each script | the Incus project the hardened transport is scoped to (the machine plane carries the same value as `Incus:Project` via compose) |
| `FORCE` | `deploy/incus/projects/teardown-azh-project.sh` | default off (`0`) | stops and deletes the project's instances before deleting a non-empty project |

A base-image build version move would additionally touch the published image description
and the install script's pins, so the decision should weigh both consumers together.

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
