# Run Worker — interface contract

> The EventLog consumer that executes agent Runs ([ADR-0003](adr/0003-run-worker.md)),
> absorbing Runtime API. **Interfaces only — no implementation.** Delivery is the Event
> Log contract ([eventlog.md](eventlog.md)); this document fixes what the Run Worker
> consumes, what it emits, and its one HTTP surface.

## Events

Consumed:

| Event | Meaning |
|---|---|
| `run_scheduled` | ensure the workflow's VM (incus mode), provision the workspace/session/container and start the agent |
| `run_stop_requested` | stop the running container and idle-stop the workflow's VM (the Orchestrator's stop paths: issue closure, `/stop`, and escalation parking — only the first two are workflow-terminal) |
| `agent_callback` | progress, tool and terminal callbacks from the Bridge |
| `workflow_vm_release_requested` | destroy the released workflow's VM when no run is in flight (the Orchestrator's terminal VM beat — the idle close/cancel case; a release with an in-flight run defers to the stop request right ahead of it on the stream) |

Emitted:

| Event | Meaning |
|---|---|
| `run_processing` | the container is up, the agent started |
| `run_completed` | settled **with** `report_completion`; carries `Branch` and `CommitSha` from the terminal body's git facts — the pointer producers for the session continuation and the review head pin |
| `run_failed` | settled without it, never started, or watchdog timeout |
| `run_cancelled` | stopped on `run_stop_requested` |

Everything the Bridge says beyond terminal state stays out of the log: heartbeats are
replaced by docker-inspect liveness, progress callbacks return when something consumes
them. The one exception is the `tool` route below — the worker's communication tools
produce the loop-driving events, and they are consumed.

## Communication tool callbacks (route `tool`)

The vocabulary: the seven communication signals of the tool catalog
[`agents/_runtime/tools.json`](../agents/_runtime/tools.json) (ADR-0007's one profile,
ADR-0008's direct-publication set; [flows/tools.md](flows/tools.md) is the human
contract) — `request_clarification`, `request_decision`, `report_blocker`,
`report_env_issue`, `report_progress`, `report_pr_creation`, `report_completion`. The
agent's agent.json `tools` array gates availability; the route carries only the listed
names whose catalog carrier is `communication` — an unknown name never routes.

The Bridge observes each **completed, error-free** communication tool call in the
agent's stream and turns it into exactly one callback:

```
route: "tool"
body: { eventId: "<runId>-tool-<callId>", occurredAt, toolName, args }
```

`<runId>` here is the exported `PI_RUN_ID` — the Run GUID on current rows, the numeric
id on legacy rows ([ADR-0009](adr/0009-run-guid-provisioning.md)).

- `eventId` is deterministic (run + toolCallId): spool redelivery repeats it verbatim, and
  deduplication happens at ingestion — the run-scoped unique index on
  `(type, run_id, payload->>'eventId')` (run-less events: `(type, payload->>'eventId')`)
  with `ON CONFLICT DO NOTHING` for the callback row; no consumer sees a duplicate.
- A failed or permission-denied call produces no `tool` callback.
- `report_completion` rides the route (its Bridge vocabulary includes it) but carries no
  payload event: its observation is the terminal completion mandate — the consumer skips
  it instead of failing the Run as unknown.
- The worker translates each `tool` callback into the typed event of
  [flows/events.md](flows/events.md) (tool → event mapping) and appends it to the root
  item's stream. Non-communication tool calls stay opaque progress callbacks.
- An unknown communication name or a payload that does not match the contract shape
  fails the Run (the seatbelt): the Orchestrator's auto-retry schedules a fresh Run.

## Run input (pointers v2)

The run input is a file in the run tree, written before the container starts — pointers
only ([ADR-0006](adr/0006-github-sync-and-no-snapshot.md): agents read GitHub themselves):

```
RunInput {
  Owner, Repo, ItemNumber,        // identity
  Command,                        // the wake fact: the command, or the user's trailing
                                  // text (a /resume reply reaches the worker verbatim)
  Profile,                        // azh-worker (the one profile; stub for pipeline tests)
  PrNumber?,                      // linked PR, if any
  AgentBranch?,                   // resumed Run: continue this branch/PR
  DefaultBranch,                  // PR base (the repository registry, ADR-0011)
  ReviewHeadSha?,                 // the pinned revision a review-feedback Run reviews
  SessionId,                      // the globally unique pi session id
  RunGuid?,                       // the globally unique Run identity (ADR-0009)
  ResumeRunId?,                   // the anchor run whose session this Run continues
  ResumeRunGuid?                  // the anchor's provisioning name (ADR-0009)
}
```

The Orchestrator fills every pointer from Workflow state at `run_scheduled`:
`AgentBranch`/`ReviewHeadSha` are the Workflow's recorded pointers (the agent branch a
resumed Run continues; the head sha pinned from `review_added`/`pr_updated`),
`DefaultBranch` comes from the repository registry (ADR-0011) injected via Orchestrator options,
`SessionId`/`ResumeRunId` implement the session-continuation rule
([orchestrator.md](orchestrator.md) §7). `RunGuid`/`ResumeRunGuid` implement the
Run identity rule ([ADR-0009](adr/0009-run-guid-provisioning.md)): the Orchestrator
generates the GUID on every fresh run row (auto-retry included) and the worker keys all
provisioning by it — the run tree directory `run-<guid>`, the container
`pi-session-<guid>`, the `pi.run.id` label, and `PI_RUN_ID` (and through it the Bridge's
terminal, tool and heartbeat eventIds). Numeric run ids remain the Event Log's
ordering/settling keys and the registry's key; they name nothing on disk. Pre-guid rows
fall back to the legacy `run-<numeric>` naming, and pre-guid run trees left on disk after
deploying this change are unreachable garbage — the operator cleans them manually.

The Workflow above the Run carries its identity in the same event: the `run_scheduled`
`WorkflowId` correlation column IS the **Workflow GUID** — the Orchestrator-generated
uuid id of the workflow row (ADR-0010), shared by every run of the Workflow. The worker
reads it through the event it already consumes; no new read path. (The run input has no
separate Workflow field — the owning Workflow's identity is the event's correlation
metadata.)

The review base is deliberately absent: the pinned-review entry derives it locally
(`merge-base(head, origin/<DefaultBranch>)`) — the Orchestrator keeps zero GitHub
knowledge. The worker exports the entry-facing subset as container env
(`GIT_CLONE_REPO`, `GIT_CLONE_BRANCH`, `GIT_DEFAULT_BRANCH`, `REVIEW_HEAD_SHA`,
`REVIEW_PR_NUMBER`, `PI_SESSION_ID`) and the Bridge renders the task prompt from the
same file — one input contract, not env + json.

## Profile credentials and `gh`

The profile image carries the `gh` CLI — the worker's one GitHub interface for reads
and writes alike (ADR-0008); there is no GitHub MCP server. One mounted repo-scoped
write PAT serves both GitHub consumers: the git credential helper for the branch push
and the file-backed `gh` wrapper for comments and the PR. The `run_scheduled` payload
carries the profile's secret NAMES (`Secrets`); the worker binds the host-managed files
read-only at `/run/secrets/<name>` — the token value never enters a remote URL,
persisted git config, or a long-lived environment, and the wrappers fail closed when
the file is absent or empty.

## The one HTTP surface

```
POST /events        (Bridge → app host)
```

- The container's only credential is a **per-run token** (today's `RunCredentialService`);
  it authorizes appending events for that run and nothing else.
- The Bridge spools and retransmits (already built): terminal events are never lost —
  the EventLog's at-least-once contract makes the worker side free of deduplication
  except idempotency.
- Run-input delivery (the bind-mounted `input.json`: pointers to the item, PR and
  command) is provisioning, not egress — an implementation detail behind the seam
  ([ADR-0006](adr/0006-github-sync-and-no-snapshot.md): agents read GitHub themselves).

## The workflow's VM (incus mode)

One Incus VM per Workflow ([ADR-0010](adr/0010-incus-vm-isolated-provisioning.md)), named
by the Workflow GUID (`pi-vm-<guid>`), holding that workflow's Docker daemon behind a
NAT proxy device:

- **Created** on the workflow's first `run_scheduled`; **started** again on every later Run
  of the same workflow (`/resume` included); **stopped** when a Run settles; **destroyed**
  when the Workflow closes or is cancelled. The destroy beat is the Orchestrator's
  `workflow_vm_release_requested` (emitted after the in-flight run's stop request) — a
  `run_stop_requested` alone is *not* terminal: escalation parking stops the Run and the
  workflow continues on `/resume` — the park stops the VM too (a park is a settle of the
  Run, ticket #98), the same VM starts back on `/resume` with its Docker cache intact.
- Disk devices mount the host run-tree root and secrets directory at their existing
  absolute paths, so the Worker's provisioning-plane binds (session, logs, spool,
  input.json, secrets) stay byte-identical. The **workspace alone** lives on the VM's own
  ext4: `Incus:WorkspaceRoot/run-<dir name>`, created through the files API owned by the
  container user from birth (mkdir + chown in one call — exec surfaces no exit code),
  keyed by the Run's provisioning name like the host tree. The host tree's own
  `workspace/` directory stays empty in incus mode (RunTree keeps one shape). Why not the
  share: virtiofs does not support mmap, and MSBuild's assembly resolution memory-maps
  DLLs — every `dotnet build/test` on a share-sourced bind failed in the acceptance run
  (ticket #86, OBS-11).
- Incus's VM proxy semantics shape the endpoint: VM proxies are NAT-mode only, a NAT
  proxy's connect target must be one of the instance's static IPv4 addresses, and
  host-loopback traffic is never forwarded — so the VM carries a nic pinning its static
  address (derived from its daemon port) on the Incus bridge, the proxy listens on the
  bridge's host-side IPv4 (`tcp:<bridge>:<port>`, never `127.0.0.1`), and the daemon
  endpoint the registry's port keys is `tcp://<bridge-ip>:<port>`. The base image's
  Docker daemon must listen on `tcp://0.0.0.0:<Incus:DockerDaemonPort>` (the settings
  file's key — the same value the systemd drop-in and the worker's drift-repair baseline
  use, ticket #132; part of the manually built image for now).
- The agent container is provisioned **by the VM's daemon** (ticket #85): the same
  `ContainerPlan` and Docker API contract as direct mode — only the endpoint differs. The
  provisioning client resolves the endpoint from the run registry (per-workflow, cached);
  the consumer, the stop paths and the watchdog all resolve per-workflow too, so create,
  inspect and stop always speak to the daemon the container lives on.
- The agent container receives `DOCKER_HOST=tcp://<vm-ip>:<Incus:DockerDaemonPort>` — its own VM's daemon
  (unsecured TCP is acceptable there: the VM's single tenant is that agent itself), and
  the per-Run callback base points at the bridge gateway + the app host's published port
  (`RunWorker:IncusCallbackPort`) — the app host's HTTP surface is published on the Incus
  bridge interface only, never `0.0.0.0` (`deploy/compose.incus.yaml`). The agent network
  (`pi-agent-net`) is ensured on the VM daemon at provisioning — compose only shapes the
  host daemon.
- Image delivery into the VM daemon is the **local registry + daemon mirror** (owner
  decision on #85): the compose stack runs `registry:2` on `127.0.0.1:<port>`;
  `build-agents` pushes every profile image there (repo path `library/agent-<profile>` —
  the shape a mirror pull of a Docker Hub reference requests); and the provisioning flow
  pushes each VM's daemon config before creating the agent container — `daemon.json` with
  `registry-mirrors`/`insecure-registries` at `http://<bridge-ip>:<registry port>`, plus
  the tcp-listener systemd drop-in (`Incus:RegistryPort` keys the mirror; the
  `azh-run-base` image bakes both — `deploy/incus/images/install-azh-run-base.sh` — so the
  push is drift repair: an older image, or a changed bridge IP/mirror target). The files
  are read back and compared — the config restart (which would stop the VM's cached
  containers) happens only on drift, and the daemon's return is verified by polling
  `/_ping` through the proxy (exec surfaces no exit code without a websocket).
- The VM name and daemon port live in the run registry (`orch_vm`, keyed by the Workflow
  GUID) — stop, inspect and reconnect survive worker restarts.
- The transport to the Incus daemon is a **restricted TLS client** (ticket #92): HTTPS to
  `Incus:Endpoint` with the client certificate from the host-managed secrets mount, every
  request scoped to `Incus:Project` (`azh`). The app host's compose service mounts **no**
  Incus socket and adds **no** host group — the blast radius of a compromised app host is
  the `azh` project's instances: it can neither touch other projects' instances nor host
  storage/network configuration ([ADR-0010](adr/0010-incus-vm-isolated-provisioning.md),
  the ticket #92 amendment).
- Provisioning is idempotent-guarded like container provisioning: a crashed attempt
  converges on retry (create 409 = the existing VM is reused; a registry-less VM is
  device-repaired and re-recorded), and the worker's startup reaps registry-unknown VMs.
- The settle-stops are event-driven; the leak paths they cannot cover — a stale worker
  binary that never learned them, a parked workflow with a dead worker, a settle that
  never landed — are covered by the **idle VM sweep** (ticket #111): a periodic safety
  net that stops a RUNNING registry-known VM with no in-flight run. Stop-only (the
  registry row survives, `/resume` starts the same VM back), anchored at the workflow's
  last settle; the RunWatchdog.SweepAsync per-entry failure isolation keeps one VM's
  Incus outage from blinding the sweep.
- The provisioned VM carries its **resource limits from birth** (ticket #100): the create
  payload pins `limits.cpu` / `limits.memory` from `Incus:VmCpu` / `Incus:VmMemory` (an
  unbounded default-profile VM froze under a full `dotnet test` build inside it). The
  limits ride the create only — an existing VM is never re-configured, so a manual
  `incus config set` on a live VM wins (survives stops and resumes) and re-applies from
  configuration only when the VM is destroyed and re-created from the plan.
- The VM holds no authoritative state — everything valuable is a host mount.

### Incus bring-up (one-time per dev machine)

The stub-Run demo — a stub-profile Run in incus mode completes end-to-end (VM up → agent
container up → callbacks through the bridge publication → terminal event):

1. Build the base VM image (`azh-run-base`: Ubuntu with Docker preinstalled, version-pinned
   docker-ce; the daemon's TCP listener and the registry mirror are baked —
   `deploy/incus/images/install-azh-run-base.sh` — and provisioning still repairs drift,
   e.g. an older image or a changed bridge IP; the interactive inspection tools htop and
   pinned lazydocker are installed for the Incus UI terminal — ticket #103) —
   `task incus-base-image` — then pin its fingerprint: `Incus:BaseImageFingerprint`.
2. The hardened transport (ticket #92): `task incus-setup-azh (deploy/incus/projects/setup-azh-project.sh)` — creates
   the `azh` project (a pure instance sandbox: every `features.*` off, so the project
   shares the base image, the profiles and the bridge network from the default project),
   generates the client certificate into the host-managed secrets dir (the PEM bundle
   `secrets/incus-client.pem` — the same delivery as the GitHub PAT files), and adds it to
   the trust store **restricted** to `azh` (`incus config trust add-certificate
   --restricted --projects azh`). The script verifies the negative check live: an instance
   create in the `default` project is refused (403) — the daemon enforces the confinement,
   and the transport never even addresses another project (every request carries
   `?project=azh`; the `X-Incus-project` header is not honored on Incus 6.0.7).
3. The machine values are settings-file keys (the ADR-0011 amendment — no separate
   machine plane): `RunWorker:ProvisionMode=incus` and `Incus:BaseImageFingerprint` live
   in `deploy/config/settings.json` — Bootstrap re-syncs the fingerprint into the file
   after every base-image rebuild — and `INCUS_BRIDGE_IP` stays in `deploy/.env` (it
   shapes the port publishes) while compose still forwards it as the
   `Incus:BridgeIp` override.
   The bridge IP is configuration because a restricted certificate sees a **redacted**
   network config (an empty config map — observed on Incus 6.0.7), so the manager cannot
   read it from the daemon anymore. For the containerized app host, also set
   `Incus:Endpoint` in the file (its loopback is not the host; the daemon listens on
   `:8443` on all interfaces and the restricted client certificate is what guards it;
   compose.incus.yaml keeps the env override). A host-run app host (`task dev-app`)
   keeps the `https://127.0.0.1:8443` default.

   _One variable per knob (ticket #108): app configuration knobs use the .NET config key
   as the variable name (`Section__Name` — compose interpolates it verbatim into the
   containerized app host's environment); SCREAMING_CASE stays only for compose
   infrastructure values that are not app configuration (`INCUS_BRIDGE_IP`, `POSTGRES_*`,
   `*_HOST_PORT`)._
4. `task build-agents` — builds the profile images and pushes them to the local registry.
5. `task run-incus` (the layered stack: the bridge-only publications and
   the transport's knobs), then drive a stub Run through the loop (`@bot /start` or the
   stub levers).

### Acceptance: the Testcontainers gate inside the incus mode (ticket #86)

The #77 acceptance, verified live on the dev machine (2026-12-07) and repeatable: an
`agent-azh-worker` container provisioned by a VM's daemon — the plan the Run Worker
generates (same image, `DOCKER_HOST=tcp://<vm-ip>:2375`, workspace bound from the VM's
own ext4 via `Incus:WorkspaceRoot`, the rest of the run tree on the host share) — runs
the full solution test suite (`dotnet test src/PiAgent.slnx`) **directly on
`/workspace`**, and every Postgres-backed suite starts its `postgres:17` container **on
the VM's daemon** (Testcontainers speaks `DOCKER_HOST`). All five test projects pass;
a deliberately broken SQL statement in `EventQueueStore` fails 67 tests locally before
push — the #76 class of regression can no longer be handed off unseen.

The workspace posture is load-bearing: the first acceptance attempt bound `/workspace`
from the host run-tree share and `dotnet build` died with `MSB3248 ... "No such device"`
— the VM's virtiofs disk devices do not support `mmap` (`MAP_SHARED` → `ENODEV`; no
Incus 6.0.7 knob), and MSBuild memory-maps DLLs. The fix is the VM-internal workspace
above, verified live: ownership-by-creation through the files API's `X-Incus-uid/gid/mode`
headers (one call, no exec), mmap green on the ext4 bind, suite green on `/workspace`.
The share remains correct for everything that does not mmap (clone plumbing, edits,
`gh`, `docker compose`); see OBS-11 for what still rides it.

## Invariants

1. **No dispatch interface.** The Orchestrator appends `run_scheduled`; redelivery and
   retry of the *scheduling itself* are EventLog semantics, not a dispatcher.
2. **Terminal events are never lost.** Bridge spool + at-least-once; a terminal event
   always settles its Run, even across worker restarts (cursor + visibility timeout —
   recovery, not reconcilers).
3. **The watchdog is the worker's.** Liveness = docker inspect; a Run exceeding the
   configured timeout emits `run_failed` (timed-out cause) and kills the container.
4. **Stop is an event.** `run_stop_requested` → graceful stop within the grace period →
   `run_cancelled`; no sweeper confirms it — the terminal event is the confirmation.
5. **Provisioning is internal.** Workspace, session file, run input delivery, container
   credentials (the profile's mounted secret files etc.) — implementation details; no
   other module knows Docker exists.
6. **One endpoint, one token scope.** The container cannot reach anything but
   `POST /events` for its own Run.

## Configuration knobs

| Knob | Meaning |
|---|---|
| `Workers:RunWorker:Enabled` | run the worker on this instance (standard consumer gating) |
| `RunWorker:RunTimeoutSeconds` | watchdog ceiling per Run |
| `RunWorker:StopGraceSeconds` | how long a stop waits before the container is killed |
| `RunWorker:ProvisionMode` | provisioning posture ([ADR-0010](adr/0010-incus-vm-isolated-provisioning.md)): `direct` (the host Docker daemon) or `incus` (one VM per Workflow, opt-in per dev machine) — a settings-file key, read once at registration and pinned; incus mode adds the Incus readiness gate to `/readyz` |
| `Incus:Endpoint` | the Incus daemon's HTTPS listener (ticket #92: the transport is a restricted TLS client; the unix socket is retired from the incus mode's contract). A settings-file key; the committed file carries the containerized host's address (`https://10.154.34.1:8443` — its loopback is not the host), and a host-run app host (`task dev-app`) keeps the env override at `https://127.0.0.1:8443` (compose.incus.yaml) |
| `Incus:CertificateFile` | the client certificate's PEM bundle (CERTIFICATE + PRIVATE KEY), a host-managed secret file delivered through the secrets mount (`deploy/incus/projects/setup-azh-project.sh` generates it and adds it to the trust store restricted to the project); unset → never ready |
| `Incus:Project` | the Incus project every Run Worker provisioned VM lives in (the trust-store certificate is restricted to it; the transport scopes every request to it). A settings-file key (`azh`); compose.incus.yaml keeps the env override |
| `Incus:BridgeIp` | the managed bridge's host-side IPv4 (compose wires `INCUS_BRIDGE_IP`); read from configuration, not the daemon — a restricted certificate sees a redacted network config. Unset → incus mode fails closed at provisioning |
| `Incus:ServerFingerprint` | optional SHA-256 pin of the daemon's self-signed server certificate; empty = accept as-is (host-loopback endpoint; the trust anchor is the client certificate) |
| `Incus:BaseImageFingerprint` | the version-pinned base VM image (Ubuntu with Docker preinstalled, built manually for now) the readiness check requires in incus mode; unset → never ready |
| `Incus:VmCpu` | the provisioned VM's CPU limit (`limits.cpu`, ticket #100): an unbounded VM — the default profile carries no `limits.*` — froze under a heavy build inside it, reproducibly. Settings file (ADR-0011); the committed file carries `6` — edit it per dev machine |
| `Incus:VmMemory` | the provisioned VM's memory limit (`limits.memory`, ticket #100). Settings file (ADR-0011); the committed file carries `6GiB` |
| `Incus:MaxActiveVms` | the **VM capacity limit** (ticket #106, ADR-0010 amendment): how many **Active VMs** — Running or still starting, counted live from the daemon — may exist at once. A `run_scheduled` claimed beyond the ceiling is **deferred** (never failed): the delivery re-claims every poll until a slot frees; no retry budget, no watchdog time, nothing user-visible. Cancelling a queued Run happens on the Orchestrator's side (`CancelPendingAsync` + the run row cancelled — the stop event cannot be claimed while blocked behind the deferred event on the stream). Settings file (ADR-0011); the committed file carries `3`; `0` = unlimited; direct mode is never limited |
| `Incus:DaemonPortBase` | first candidate host port for a VM's Docker-daemon proxy device (allocation scans upward, registry-backed; requires the range to fit within 1..245) |
| `Incus:DaemonPortRange` | the scan range's width (the settings file carries `200`) |
| `Incus:DaemonRestartTimeoutSeconds` | how long the VM's Docker-daemon restart may take (the drift-repair path) |
| `Incus:VmStartTimeoutSeconds` | how long one VM's start may take |
| `Incus:VmAgentBootTimeoutSeconds` | how long the VM's Incus agent may take to boot after the start beat reports Running (the files/exec plane polls the same call until it answers — observed on Incus 6.0.7) |
| `Incus:RegistryPort` | the local registry port the VM daemons mirror (`Incus` section; the compose default is 5000) |
| `Incus:WorkspaceRoot` | the VM-internal root of the per-Run workspace directories (incus mode; the settings file carries `/var/lib/pi-agent/workspaces`, ADR-0011): the agent's workspace lives on the VM's own ext4 — the host run-tree share is virtiofs and breaks MSBuild's mmap (ticket #86, OBS-11) |
| `Incus:DaemonDropInName` | the docker systemd drop-in's FILE NAME (under `/etc/systemd/system/docker.service.d`) — the path half of the drift-repair baseline (the content half is `WorkflowVmManager.DaemonDropIn`). The base image bakes the same name: `deploy/incus/images/build-azh-run-base.sh` reads this key, so image and worker can never disagree on the path — a name mismatch would fire the drift repair on every fresh VM. Single path segment ending in `.conf` (systemd ignores non-`.conf` drop-ins) |
| `RunWorker:IdleSweepSeconds` | the idle VM sweep's period (ticket #111, incus mode): how often the sweeper looks for RUNNING registry-known VMs with no in-flight run. The sweep is a safety net behind the settle-stops (ticket #98), never replacing them. Settings file (ADR-0011); the committed file carries `60` |
| `RunWorker:IdleVmStopMinutes` | how long a RUNNING VM may sit with no in-flight run before the idle sweep stops it (ticket #111; minutes anchored at the workflow's last settle, or its `orch_vm` creation). The minutes scale is the fresh-claim guard (a Run's registry row lands seconds after its VM starts). A deferred `run_scheduled` is intentionally stoppable — its claim starts the VM back. Settings file (ADR-0011); the committed file carries `10` |
| `RunWorker:IncusCallbackPort` | the app host port published on the Incus bridge (incus mode; the per-VM callback base derives from it) — one variable for the publish and the per-VM callback base (`RunWorker__IncusCallbackPort` in `deploy/.env`; the .NET listener stays `:8080`) |
