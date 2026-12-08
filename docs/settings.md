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
`RunWorker__IdleVmStopMinutes` (→ file).

## deploy/config/settings.json (new)

| Setting | Today's source | Note |
|---|---|---|
| `RunWorker:IdleSweepSeconds` (60) | migrated from `.env` | |
| `RunWorker:IdleVmStopMinutes` (10) | env | |
| `RunWorker:RunTimeoutSeconds` (4·3600) | hardcoded | |
| `RunWorker:StopGraceSeconds` (60) | hardcoded | |
| `RunWorker:ContainerUserId` (1000) | hardcoded | |
| `RunWorker:AgentNetwork` (`pi-agent-net`) | hardcoded | compose side is a constant |
| `RunWorker:CallbackBaseUrl` (`http://app-host:8080`) | hardcoded | direct mode only |
| `RunWorker:ImageTag` (`latest`) | hardcoded | build artifact tag |
| `Incus:VmCpu` (6), `Incus:VmMemory` (`6GiB`) | hardcoded | future per-repo candidate |
| `Incus:MaxActiveVms` (3) | hardcoded | the VM capacity limit |
| `Incus:DaemonPortBase` (23000), `DaemonPortRange` (200) | hardcoded | |
| `Incus:VmStartTimeoutSeconds` (120), `DaemonRestartTimeoutSeconds` (30), `VmAgentBootTimeoutSeconds` (60) | hardcoded | |
| `Incus:WorkspaceRoot` (`/var/lib/pi-agent/workspaces`) | hardcoded | VM-internal path (no compose pairing) |
| `Incus:DaemonDropInName` (`40-tcp-listener.conf`) | hardcoded | the base image bakes the same name — the build script reads the same key |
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
`Incus:BaseImageFingerprint`, `Incus:Endpoint`, `Incus:Project` (machine/machine-derived),
`DockerOptions:SocketPath`.

Dead: `Publisher:PatFile` — bound but never read; the Publisher's credential comes from
`PI_AGENT_GITHUB_PAT_FILE` (see the `.env` table).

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
| `poll_overlap`, `per_page`, `max_concurrent_runs`, `startup_timeout`, `idle_timeout`, `max_run_duration`, `heartbeat_interval`, `max_log_size`, `max_artifact_size` | **—** dead — declared, never read (`per_page` exists as a hardcoded 100 in `RestGithubReadApi`); drop, or re-create deliberately if a consumer wants it |

## Not settings (stays as is)

- Secret **values** in `secrets/` (never enter the file or DB), Grafana admin creds.
- Agent settings: profiles, Agent packages, Skills, baked image content — out of scope.
- `Taskfile.yml`, compose service topology, logging pipeline config in `deploy/logging/`.
