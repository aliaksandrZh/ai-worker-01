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
