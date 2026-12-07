# Incus VM isolation of Run provisioning

The azh-worker container has no Docker daemon, so every Testcontainers suite
(`Events.Tests`, `Workflow.Tests`, `RunWorker.Tests`, `AppHost.Tests`) cannot run locally
and the agent pushes code it never executed (#77; the cost was #76's twelve CI failures on
code the agent's own review claimed to fix). The deeper goal is larger than this repo's
tests: the agent must be able to serve **any** project without dependency setup — creating
the project's containers (databases, brokers) itself; Testcontainers/Postgres is this
repository's instance of that need. We decided to provision one **Incus VM** per Workflow
(owner term; see GLOSSARY.md): a VM, not a system container, giving a full kernel boundary.
Inside it lives that workflow's own Docker daemon, and the agent container is provisioned
*by that daemon* — the agent therefore sees only its own workflow's Docker world, never
the host daemon and never another agent's containers, regardless of how many workflows run
concurrently. RunWorker keeps its Docker API contract unchanged
(`ContainerProvisioner`, bind semantics, `pi-session-<run guid>` naming, the
docker-inspect watchdog of ADR-0003): only the daemon endpoint differs — a per-VM
`incus proxy device` on `127.0.0.1:<port>`, with the VM name and port stored in the run
registry. The agent container receives `DOCKER_HOST` pointing at its VM's daemon;
unsecured TCP is acceptable there because the VM's single tenant is that agent itself.
**Amendment (ticket #86, live-verified 2026-12-07): the agent's workspace is VM-internal.**
The run tree and secrets enter the VM through Incus disk devices at the *same absolute paths*
(below — unchanged for session/logs/spool/input.json/secrets), but the agent's workspace
clone no longer rides that share: the share is virtiofs, whose transport does not support
mmap (`MAP_SHARED` → `ENODEV`), and MSBuild's assembly resolution memory-maps DLLs — every
`dotnet build/test` on a bind sourced from the share failed in the acceptance run. The
workspace now lives on the VM's own ext4 (`Incus:WorkspaceRoot/run-<run guid>`, created by
the files API owned by the container user from birth — one call, no exec/chown), and only
the workspace bind diverges from the direct-mode plan. Verified live: the full solution
test suite runs green directly on `/workspace` with Testcontainers Postgres on the VM's
daemon. Original text (the share still serves everything but the workspace):

Run tree and secrets enter the VM through Incus disk devices at the *same absolute paths*
as today (`STORAGE_HOST_ROOT`, `SECRETS_HOST_DIR`), so `HostConfig.Binds` and
`ContainerPlan` stay byte-identical. The app host's single HTTP surface (ADR-0003,
`POST /events` and health endpoints) is published on the Incus bridge interface only —
a deliberate partial reopening of the no-published-ports posture of ADR-0004. A
`RunWorker__ProvisionMode: direct|incus` switch (default `direct`) keeps CI and stub runs
Incus-free; an Incus readiness check (daemon reachable, base image present) gates incus
startup. The base VM image — Ubuntu with Docker preinstalled — is built manually per repo
for now; automation is a follow-up.

Considered options:

- **Mounting the host `docker.sock` into the agent container** (the issue's first
  candidate) — rejected on isolation: root-equivalent access to the shared host daemon;
  concurrent agents see and can interfere with each other's containers.
- **DinD sidecar on the host** — rejected: privileged Docker-in-Docker containers on the
  host daemon, a weaker boundary than a VM for the same plumbing cost.
- **The agent directly inside the VM, without its container** — rejected: rewrites the
  start/stop/liveness provisioning contract (ADR-0003 amendment), re-expresses the
  profile-as-Docker-image system (`build-agents`) as VM images, and loses per-Run
  freshness — the VM is reused across the Workflow's Runs, and the per-Run container is
  what gives each attempt a clean environment.
- **Incus system container with `security.nesting=true` instead of a VM** — rejected by
  owner decision: cheaper and faster, but it shares the host kernel, so a kernel exploit
  through nested Docker reaches the host; the VM's kernel boundary is the isolation level
  the owner asked for.
- **Per-Run VMs or a reusable VM pool** — rejected: the VM's lifecycle follows the
  Workflow (created on first Run, stopped when a Run settles, started on `/resume`,
  destroyed on close/cancel; orphans reaped at worker startup against the registry), and
  pooled reuse would leak state between Runs and agents.

Consequences: a **Workflow GUID** joins the model and keys the VM's name — extending
ADR-0009's GUID-keyed provisioning to two levels (VM by Workflow GUID, containers by Run
GUID). _Amended (owner decision, at implementation of ticket #81):_ there is no separate
GUID column — the Workflow's id IS the GUID: `orch_workflow.id` is an Orchestrator-
generated uuid (no identity sequence), and every event carries it in its `WorkflowId`
correlation column, so consumers read the Workflow's identity through the events they
already consume. The earlier wording (a GUID column beside a numeric id that remains an
ordering key) is superseded; the initial baseline was amended accordingly (dev database
recreated — ADR-0004's persistence amendment, no data migration). Registry fields for
the VM name and daemon port are still to come with the VM provisioning itself. Incus
becomes a dev-machine dependency, and VM startup cost is amortized over the Workflow's
lifetime. The VM holds no authoritative state — run tree, session and secrets are host
mounts — so any drift is repaired by re-provisioning.

_Amended (owner decision, at implementation of ticket #85, the provisioning tracer):_ how
the `azh-worker` profile image reaches the VM's own image store (it is built by
`build-agents` on the host daemon, which the guest cannot see) is a **local registry +
daemon mirror**: the compose stack runs `registry:2` on `127.0.0.1:5000`; `build-agents`
pushes the profile images there (repo path `library/agent-<profile>` — the shape a mirror
pull of a Docker Hub reference requests); and the provisioner pushes each VM's `daemon.json`
mirror (through the bridge gateway, marked insecure) plus the `tcp://0.0.0.0:2375` listener
drop-in into the fresh VM before creating the agent container — no base-VM-image rebuild
required, the VM still holds no authoritative state, and `ContainerPlan.Image` with the
whole provisioning code path stay untouched. Baking the config into the image at its next
rebuild is an acceptable later simplification. In the same decision the agent profile image
gains `docker-cli` and `docker-compose-plugin` (same version family as the VM image's
daemon, docker-ce 26.0.0): projects the agent serves may drive `docker compose` against
their VM's daemon via `DOCKER_HOST`; compose-created containers and networks live on the
same VM daemon, other agents' VMs stay unreachable — the boundary above holds.

_Amended (owner decision, at implementation of ticket #92, the hardened transport):_ the
Run Worker's Incus transport stops being a host-admin unix-socket client and becomes a
**restricted TLS client confined to a dedicated Incus project**. The `azh` project is
created as a pure instance sandbox (every `features.*` off: it shares the base VM image,
the profiles and the bridge network from the default project, and can hold nothing but
instances); the client certificate is generated once into the host-managed secrets
directory (a PEM bundle, the same delivery pattern as the GitHub PAT files — never baked,
never an environment value) and added to the trust store restricted to the project
(`incus config trust add-certificate --restricted --projects azh`). The app host speaks
HTTPS to the daemon's listener (`Incus:Endpoint`, `https://127.0.0.1:8443`) with that
certificate; its compose service mounts **no** Incus socket and adds **no** host group,
so the blast radius of a compromised app host shrinks to the `azh` project's instances —
it can neither touch other projects' instances nor host storage/network configuration
(the daemon enforces the confinement: a restricted certificate is refused 403 outside
its project — the negative check runs at setup and gates the mode's readiness posture).
The transport scopes every request to the project with the `?project=azh` query param
(observed on Incus 6.0.7: the `X-Incus-project` header is not honored on instance
create). Two mechanics follow from the restriction: the bridge's host-side IPv4 becomes
configuration (`Incus:BridgeIp`, wired from `INCUS_BRIDGE_IP`) because a restricted
certificate sees a redacted network config (an empty config map — observed), and the
network-read call is retired from the provisioning client; and the daemon's self-signed
server certificate is accepted as-is (host-loopback endpoint, the trust anchor is the
client certificate itself) with an optional SHA-256 pin (`Incus:ServerFingerprint`).
The readiness check (#83) answers over the same transport and still fails closed without
the base image — now also without a configured or loadable client certificate.
_Review note (code review of the ticket #92 implementation):_ the loopback default of
`Incus:Endpoint` presumes a host-run app host (`task dev-app`); the containerized app
host's `127.0.0.1` is not the host, so `deploy/compose.incus.yaml` wires `Incus:Endpoint`
from its config key (`Incus__Endpoint`, one variable per knob — ticket #108) and the
daemon's all-interfaces listener (`:8443`) plus the
restricted client certificate carry the exposure. The readiness gate (#83) also refuses
incus mode without `Incus:BridgeIp` — configuration the restricted certificate cannot
read back from the daemon. The server-certificate pin is SHA-256 (the digest the setup
script prints); the readiness-check not-ready paths and the client loaders fail closed on
misconfiguration.

_Amended (owner decision, at implementation of ticket #106, the VM capacity limit):_
incus mode gains a ceiling on how many provisioned VMs may be active at once
(`Incus:MaxActiveVms`, default 3, 0 = unlimited) — three
6-CPU/6GiB VMs is the budget a dev machine tolerates after #100 showed one unbounded VM
can freeze it. The Orchestrator always schedules; admission happens at the Run Worker's
claim of `run_scheduled`: the active count is read **live from Incus** (Running or
still-starting `pi-vm-*` instances in the project — never from the run registry, whose
cached status drifts across a crashed worker and which never knows orphaned VMs; "the VM
holds no authoritative state" now covers its *state*, not just its data). A claim beyond
the ceiling is **deferred, never failed**: a new delivery primitive — a
`DeferredDeliveryException` mapped to a store write that sets `not_before` (the claim
query already filtered on it; nothing wrote it), releases the claim and restores the
attempt the claim had incremented — so the event re-claims every poll interval until a
slot frees. A deferred Run burns no watchdog budget (the registry entry, and with it the
watchdog, begin only at container start) and publishes nothing user-visible.
Considered and rejected: failing the claim as `run_failed` (the retry budget burns and
each retry is a fresh session — a queue that presents itself as failures), and a cached
`orch_vm` status column as the count source (cached truth drifts and misses orphans).
Two consequences follow from per-stream head-of-line delivery: a deferred
`run_scheduled` freezes its workflow's later events (stop, release) until it delivers —
so **cancelling a queued Run happens on the Orchestrator's side**: on `/stop` and the
close path the Orchestrator marks the workflow's unprocessed `run_scheduled` processed
(`CancelPendingAsync` — the one sanctioned cross-consumer delivery mutation, justified
because the stop event itself cannot be claimed while blocked) and marks the run row
cancelled itself; the RunWorker's later stop request no-ops on the absent registry
entry. And a slot freeing between two strictly sequential claims is race-free: the
count check runs inside one consumer loop, so two claims cannot both pass it.
