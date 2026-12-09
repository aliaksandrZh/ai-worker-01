# Settings inventory

Full inventory of configuration as found in the code (the ADR-0011 baseline).
Destinations per ADR-0011: **file** becomes a value in `deploy/config/settings.json`
(committed, explicit, reload-on-change) — including every machine value, no separate
machine plane (the ADR-0011 amendment); **env** keeps only the credential pairs and the
config-plane location (compose consumes them; the .NET config loads the settings file
under the environment variables, so a host-run app host can still override through
`dev/env/shared.env`); **repo-table** moves into the repository registry in Postgres,
**—** is dead or not a Setting.

## deploy/.env (the two secrets)

Every setting — application, RunWorker, Incus, Runtime Bridge, the machine values, the
compose stack's identity (the `Deploy` group) and the build pins — lives in the settings
file; `deploy/config/settings-env.sh` exports it for docker compose interpolation and
docker build args. The app host's `environment:` is exactly two keys:
`PI_AGENT_CONFIG_DIR` (the config plane's location — the one thing the settings file
cannot carry itself) and the secret-bearing `ConnectionStrings__DefaultDb`. A host-run
app host (`task dev-app`) overrides its paths through `dev/env/shared.env` (that is the
override channel: env sits above the file).

deploy/.env carries ONLY the credential pairs (ADR-0001 — secrets never enter the
committed file; each user name travels with its password):

| Variable | Feeds |
|---|---|
| `POSTGRES_USER`, `POSTGRES_PASSWORD` | postgres, the connection strings |
| `GRAFANA_ADMIN_USER`, `GRAFANA_ADMIN_PASSWORD` | grafana |

Removed from `.env` (all of them settings-file keys now, exported by `settings-env.sh`):
`POSTGRES_DB`/`POSTGRES_HOST_PORT` (`Deploy`), the bind sources `STORAGE_ROOT`/
`SECRETS_DIR` (`RunWorker:WorkspaceHostRoot`/`SecretsHostDir` — one value for the
compose bind source and the .NET mirror), `REGISTRY_HOST_PORT` (`Incus:RegistryPort`),
`LOKI/GRAFANA_HOST_PORT` (`Deploy`), `INCUS_BRIDGE_IP` (`Incus:BridgeIp`), the
app-configuration keys of earlier states (the worker gates, the
stub levers, `RunWorker__ProvisionMode`, the `Incus__*` transport keys, the
`PI_AGENT_GITHUB_*_PAT_FILE` paths → `GitHub:SyncPatFile`/`WritePatFile`), and the
dead `Publisher__PatFile` DTO key.

The pinned service images and build-tool versions (Build group) reach docker compose
interpolation and docker build args through `deploy/config/settings-env.sh`, sourced by
the task recipes — compose carries `${VAR:?...}` references naming the settings key,
the Dockerfiles take the pins as build args with no defaults.

## deploy/config/settings.json — the full matrix

Delivery paths (how a value reaches its consumer):

- **options** — the .NET group binds the settings-file section; the consumer reads it
  through `IOptionsMonitor` (reload-on-change: an edited file applies at the point of use)
- **snapshot** — read once at registration through the same validated bind
  (`ReadSettingsSection`): a flip applies at the next host start
- **export** — `settings-env.sh` exports the key as an env variable; docker compose
  interpolates it (`${VAR:?…}`) or the Dockerfiles take it as a build arg
- **script** — a shell script reads the key straight from the file (`settings-read.sh`)
- **inject** — the Run Worker writes it into the agent container's environment
- **compose-env** — compose `environment:` / interpolation from `deploy/.env`

| Setting (committed value) | Delivery | Consumer | Purpose |
|---|---|---|---|
| `Orchestrator:MinCommandPermission` (`write`) | options | Orchestrator reactor | the minimum GitHub permission a command author must have |
| `Orchestrator:WorkerProfile` (`azh-worker`) | options | Orchestrator (frozen into `run_scheduled`); the Run Worker keys the run tree/container/session mounts on it | the agent profile every Run runs on (a profile *name*, not agent settings) |
| `Orchestrator:MaxRunRetries` (2) | options | Orchestrator | auto-retries of a failed Run before the Workflow parks for a human |
| `Orchestrator:DefaultBranchFallback` (`main`) | options | Orchestrator | the PR base branch for a repository with no registry branch (per-repo branches live in Postgres) |
| `Orchestrator:ProfileSecrets` | options → frozen in `run_scheduled` | the Run Worker mounts the files at `/run/secrets/<name>` | secret NAMES per profile — values never travel through configuration |
| `Orchestrator:ProfileResumeSession` | options → frozen in `run_scheduled` | the worker mounts the resumed Run's session directory | profiles whose `/resume` continues the previous Run's pi session |
| `Orchestrator:StatusLabels` (5 labels) | options | the worker's `report_progress` | the fixed Status label vocabulary; unknown statuses are logged, never published |
| `Orchestrator:AwaitingUserLabel` (`awaiting-user`) | options | the Orchestrator's park/resume paths | the overlay label when a Workflow parks for a human |
| `EventLog:PollIntervalSeconds` (2), `VisibilityTimeoutSeconds` (300), `MaxAttempts` (5), `Batch` (10) | options | the EventLog delivery machinery | outbox polling, lease visibility, retry budget, batch size |
| `GithubSync:PollIntervalSeconds` (60) | options | `GithubSyncWorker` | the sync's poll cadence |
| `GithubSync:BotLogin` | options | `GithubSyncWorker` | which comments count as bot notifications (never resume triggers) |
| `GithubSync:PageSize` (100) | options | the sync's REST read API | `per_page` for issues, comments, reviews |
| `GitHub:HttpTimeoutSeconds` (30) | options | both GitHub HTTP clients (sync read, Publisher write) | the shared client timeout |
| `GitHub:SyncPatFile` / `WritePatFile` | snapshot | `PatFile.Read` at registration (sync / Publisher) | secret-file PATHS — the values stay in the host-managed files (ADR-0001) |
| `Workers:{Orchestrator,Publisher,GithubSync,RunWorker}:Enabled` | snapshot | each module's `AddX` registration | which EventLog consumers this instance registers (docs/eventlog.md invariant 7) |
| `RunWorker:RunTimeoutSeconds` (4·3600) | options | `RunWatchdog` | the watchdog's ceiling per Run |
| `RunWorker:StopGraceSeconds` (60) | options | `RunWatchdog` | how long a stop waits before the container is killed |
| `RunWorker:ContainerUserId` (1000) | options | the provisioner / `RunTree` | the uid agent containers run as; the per-Run tree is chowned to it |
| `RunWorker:IdleSweepSeconds` (60), `IdleVmStopMinutes` (10) | options | `VmIdleSweeper` (incus) | the idle VM safety net's cadence and threshold |
| `RunWorker:AgentNetwork` (`pi-agent-net`) | options | the provisioner | the network agent containers join (compose's own topology keeps its literal name) |
| `RunWorker:CallbackBaseUrl` (`http://app-host:8080`) | options | the provisioner (direct mode) | the events endpoint base as agent containers see it |
| `RunWorker:ImageTag` (`latest`) | export → `AGENT_IMAGE_TAG` | the task recipes (build/tag/push), the provisioner's image ref, the profile Dockerfiles' FROM | the agent image tag |
| `RunWorker:ContainerStartTimeoutSeconds` (30), `ContainerStatusPollIntervalSeconds` (1) | options | the provisioner | how long a starting container may take, and the state-poll interval |
| `RunWorker:WatchdogPollIntervalSeconds` (30) | options | `RunWatchdog` | the sweep cadence |
| `RunWorker:WorkspaceRoot` (`/var/lib/pi-agent/runs`), `SecretsDir` (`/etc/pi-agent/secrets`) | options | the worker's container-view mounts | the compose bind TARGETS, paired with the compose mounts |
| `RunWorker:WorkspaceHostRoot`, `SecretsHostDir` | export → `STORAGE_ROOT` / `SECRETS_DIR` + options | the compose bind source; the worker's host-view binds (resolved by the host daemon) | one value for the bind source and the .NET mirror; empty = fallback / secrets mounts off |
| `RunWorker:ProvisionMode` (`incus`) | snapshot (pinned at registration) | the registration gate + every posture reader | the provisioning posture (ADR-0010): direct or one VM per Workflow |
| `RunWorker:StubBehavior` / `StubSpecApproval` | inject → `STUB_BEHAVIOR` / `STUB_SPEC_APPROVAL` | only the stub (`pi-stub.mjs`) | the scenario levers; real profiles ignore them |
| `RunWorker:IncusCallbackPort` (8080) | options | the consumer's per-VM callback base | the app host port published on the Incus bridge |
| `Incus:Endpoint` (`https://10.154.34.1:8443`) | options | the restricted TLS client (ticket #92) | the daemon's HTTPS listener (the unix socket is retired) |
| `Incus:CertificateFile` | options | the TLS client | the client certificate's PEM bundle — a host-managed secret file; empty → readiness fails closed |
| `Incus:Project` (`azh`) | options | the TLS client, the VM lifecycle | the project every provisioned VM lives in (the trust-store certificate is restricted to it) |
| `Incus:ServerFingerprint` (empty) | options | the TLS client | optional SHA-256 pin of the daemon's self-signed certificate; empty = accept as-is |
| `Incus:BaseImageFingerprint` | options | the Incus readiness gate | the base VM image the gate requires; empty → fails closed; Bootstrap re-syncs it |
| `Incus:BridgeIp` | export → `INCUS_BRIDGE_IP` + options | the publishes; the VM manager (NAT-proxy listen, daemon endpoint, callback base host) | the bridge's host-side IPv4 — read from configuration (a restricted certificate sees a redacted network config) |
| `Incus:RegistryPort` (5000) | export → `REGISTRY_HOST_PORT` + options | the registry publish; the VM daemons' `daemon.json` mirror | one value for the publish and its .NET mirror |
| `Incus:VmCpu` (6), `VmMemory` (`6GiB`), `MaxActiveVms` (3) | options | the provisioner's create payload; the claim deferral | the VM resource limits and the capacity ceiling |
| `Incus:DaemonPortBase` (23000), `DaemonPortRange` (200) | options | `WorkflowVmManager` | the per-VM daemon port allocation |
| `Incus:VmStartTimeoutSeconds` (120), `DaemonRestartTimeoutSeconds` (30), `VmAgentBootTimeoutSeconds` (60) | options | the VM lifecycle | start / daemon-restart / agent-boot budgets |
| `Incus:WorkspaceRoot` (`/var/lib/pi-agent/workspaces`) | options | the VM manager | the VM-internal per-Run workspace root (no host pairing) |
| `Incus:DaemonDropInName` (`40-tcp-listener.conf`) | script + options | the base-image build script; the drift-repair baseline | the docker systemd drop-in's file name — image and worker can never disagree |
| `Incus:BridgeNetwork` (`incusbr0`) | script + options | the build/bootstrap scripts; the VM manager's nic parent | the managed bridge network |
| `Incus:DockerDaemonPort` (2375) | script + options | the build script (the baked drop-in); the VM manager | the Docker TCP listener port inside each VM |
| `Incus:BaseImageAlias` (`azh-run-base`), `BaseImageBuildVm` (`azh-img-build`) | script + options | the build script; Bootstrap | the base image identity and the throwaway build VM |
| `Incus:OperationWaitSeconds` (600) | options | the provisioner's `/wait` blocks | one VM operation's ceiling |
| `Incus:ConnectTimeoutSeconds` (5) | options | the TLS transport | the connect ceiling |
| `Incus:ReadinessTimeoutSeconds` (3) | options | `IncusReadinessCheck` | one readiness check's ceiling |
| `Incus:AgentBootPollIntervalSeconds` (1), `DaemonPollIntervalSeconds` (1) | options | the VM lifecycle polls | the polling intervals |
| `Docker:SocketPath` (`/var/run/docker.sock`) | options | the Docker readiness check + `SocketHttpClient` | the Engine Unix socket path |
| `Docker:SocketConnectTimeoutSeconds` (5) | options | every socket/TCP Docker connect | the connect budget |
| `Docker:ReadinessConnectTimeoutSeconds` (2), `ReadinessRequestTimeoutSeconds` (3) | options | the Docker readiness check | the readiness budgets |
| `Bridge:*` (the operational group) | inject → `BRIDGE_*` / `PI_*` env | `bridge.mjs`, `rpc.mjs`, `stop.mjs`, `entry`, `server.mjs`, `pi-stub.mjs` | the agent container's operational settings: delivery timeout, retry backoff, spool poll, RPC/stop budgets, container paths (`InputFile`, `Workspace`, `SessionDir`, `LogsDir`, `SpoolDir` — also the worker's bind targets), the log cap, git author identity, the MCP manifest fallback, the completion guard, the stub's stay-alive switch; the bridge reads the injected env and fails loudly when a value is missing |
| `Deploy:PostgresDb` (`pi_agent`) | export → `POSTGRES_DB` | compose: the postgres env, the healthcheck, the connection strings' `Database=` | the database name |
| `Deploy:PostgresHostPort` (5432) | export → `POSTGRES_HOST_PORT` | compose: the development-only publish | the pgAdmin port |
| `Deploy:LokiHostPort` (3100), `GrafanaHostPort` (3000) | export → `LOKI/GRAFANA_HOST_PORT` | compose: the observability publishes | the development-only LogQL / dashboard ports |
| `Build:PiVersion`, `NodeImage`, `DotnetSdkImage`, `DotnetAspnetImage`, `DockerCliImage`, `DockerComposeImage`, `GhVersion` | export → build args (`PI_VERSION`, `NODE_IMAGE`, …) | the agent and control-plane Dockerfiles | the runtime/tool pins — no Dockerfile defaults |
| `Build:PostgresImage`, `RegistryImage`, `LokiImage`, `AlloyImage`, `GrafanaImage` | export → compose interpolation | compose `image:` refs | the pinned service images |
| `Build:DockerCeVersion`, `LazydockerVersion` | script | the base-image build script (renders them into the install script's pins and the published image description) | the azh-run-base package pins — a bump = an image rebuild |

Not settings (the env that remains, and why):

| Variable | Delivery | Consumer | Purpose |
|---|---|---|---|
| `PI_AGENT_CONFIG_DIR` | compose-env (`environment:`) | `Program.cs` → `AddSettingsFile` | the config plane's location — the one thing the settings file cannot carry itself |
| `ConnectionStrings__DefaultDb` | compose-env (interpolates the `Deploy` db name + the `.env` credentials) | the EventLog, persistence and registry stores | the secret-bearing database connection |
| `POSTGRES_USER`, `POSTGRES_PASSWORD` | `.env` → compose interpolation | the postgres image env, the healthcheck, the connection strings' `Username=`/`Password=` | the database credential pair |
| `GRAFANA_ADMIN_USER`, `GRAFANA_ADMIN_PASSWORD` | `.env` → compose interpolation | the grafana image env | the dashboard credential pair |
| `dev/env/shared.env` overrides | env (host-run only) | the .NET config (env sits above the file) | a host-run app host's repo-relative paths, PAT paths and the off worker gate |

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
