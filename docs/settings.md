# Settings inventory

Full inventory of configuration as found in the code (the ADR-0011 baseline).
Destinations per ADR-0011: **file** becomes a value in `deploy/config/settings.json`
(committed, explicit, reload-on-change) — including every machine value, no separate
machine plane (the ADR-0011 amendment); **env** keeps only what compose itself consumes
or interpolates, and while compose still forwards `Section__Name` lines those lines are
*overrides* of the settings file (the host loads the file under the environment
variables — env wins only where the machine must differ); **repo-table** moves into the
repository registry in Postgres, **—** is dead or not a Setting.

## deploy/.env (the compose infrastructure plane)

Every application, RunWorker, Incus, Runtime Bridge and deployment/build setting —
including every machine value — lives in the settings file; **compose forwards no app
settings** (the ADR-0011 amendment). The app host's `environment:` is exactly two keys:
`PI_AGENT_CONFIG_DIR` (the config plane's location — the one thing the settings file
cannot carry itself) and the secret-bearing `ConnectionStrings__DefaultDb`. The port
publishes pair with the settings-file mirrors — keep them in step when changing a port.
A host-run app host (`task dev-app`) overrides its paths through `dev/env/shared.env`
(that is the override channel: env sits above the file).

| Variable | Feeds | Note |
|---|---|---|
| `POSTGRES_DB/USER/PASSWORD/HOST_PORT` | postgres, connection strings | the DB itself |
| `STORAGE_ROOT`, `STORAGE_HOST_ROOT` | the compose bind of the run tree | host paths; the file's `RunWorker:WorkspaceRoot`/`WorkspaceHostRoot` are the .NET mirrors — edit the bind pair and the file keys together (a host-run app host overrides them through shared.env) |
| `SECRETS_DIR`, `SECRETS_HOST_DIR` | the compose bind of the secret files | the file's `RunWorker:SecretsDir`/`SecretsHostDir` are the .NET mirrors — same pairing |
| `INCUS_BRIDGE_IP` | the app-host and registry publishes on the bridge | shapes the publishes; its value is exported from the settings file (`Incus:BridgeIp`) by `settings-env.sh` — no `.env` variable carries it |
| `REGISTRY_HOST_PORT` | the registry publish | the file's `Incus:RegistryPort` is the .NET mirror |
| `LOKI_HOST_PORT`, `GRAFANA_HOST_PORT` | the observability publishes | |
| `GRAFANA_ADMIN_USER/PASSWORD` | grafana | third-party image credentials |

Removed from `.env` (all of them settings-file keys now, compose forwards nothing):
`RunWorker__IdleSweepSeconds`, `RunWorker__IdleVmStopMinutes`, the stub levers
(`RunWorker__StubBehavior`/`StubSpecApproval`), `RunWorker__ProvisionMode`,
`RunWorker__IncusCallbackPort`, `Incus__Endpoint`, `Incus__Project`,
`Incus__ServerFingerprint`, `Incus__RegistryPort`, `Incus__CertificateFile`, and —
with the machine-plane collapse — the `PI_AGENT_GITHUB_PAT_FILE`/
`PI_AGENT_GITHUB_WRITE_PAT_FILE` env keys (the paths became `GitHub:SyncPatFile`/
`WritePatFile`) and the `Incus__BaseImageFingerprint` env line (Bootstrap re-syncs
`Incus:BaseImageFingerprint` into the file; an empty-default override would blank the
file's value for every stack that leaves it unset).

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
| `RunWorker:WorkspaceRoot` (`/var/lib/pi-agent/runs`), `SecretsDir` (`/etc/pi-agent/secrets`) | the worker's container-view bind targets, paired with the compose mounts |
| `RunWorker:WorkspaceHostRoot`, `SecretsHostDir` (same defaults) | the ABSOLUTE HOST bind sources; empty = the container-view value / secrets mounts off |
| `RunWorker:ProvisionMode` (`incus`) | the provisioning posture (ADR-0010); read once at registration and pinned |
| `RunWorker:StubBehavior` (`succeed`), `StubSpecApproval` (false) | the stub's scenario levers |
| `RunWorker:IncusCallbackPort` (8080) | the per-VM callback base's port |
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

Also settings-file keys (the ADR-0011 amendment — no separate machine plane):
`GitHub:SyncPatFile` / `WritePatFile` (secret-file PATHS — the values stay in the
host-managed files), the `Workers` group (the four gates), `Incus:Endpoint`,
`Incus:CertificateFile`, `Incus:Project`, `Incus:ServerFingerprint` (empty = accept
as-is), `Incus:BaseImageFingerprint` (empty = the readiness gate fails closed;
Bootstrap re-syncs it after every base-image rebuild), `Incus:BridgeIp`,
`Incus:RegistryPort`.

Dead: `Publisher:PatFile` — removed (bound but never read); the Publisher's credential
comes from `GitHub:WritePatFile` (see the `.env` table).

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
