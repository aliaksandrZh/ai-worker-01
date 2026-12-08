# Glossary

Language of the agent orchestration system: one autonomous worker agent per GitHub
Issue, a deterministic control plane around it.

## Language

### Work units

**Workflow**:
The work on one GitHub Issue. There is exactly one Workflow per Issue; it carries the
lifecycle status and owns at most one active **Run**.
_Avoid_: job, process, work item

**Run**:
One bounded execution of the **azh-worker** against a Workflow. A Run continues the
whole delivery loop until it reaches a handoff to the User or its execution budget.
Retries and resumes are new Runs.
_Avoid_: task, session, execution

**Run GUID**:
The Orchestrator-generated globally unique identity of a **Run** (ADR-0009). It keys all
filesystem and container provisioning — run tree, container name, spool eventIds — so a
database reset (a new numeric-id era) can never remap provisioning onto a previous era's
leftovers. The numeric run id remains the Event Log's ordering key only.
_Avoid_: run id (for provisioning), era id

**Workflow GUID**:
The Orchestrator-generated globally unique identity of a **Workflow** (ADR-0010,
extending ADR-0009's GUID-keyed provisioning) — it IS the workflow row's id (a uuid),
not a column beside a numeric id. It keys the **Incus VM**'s identity; Run-level
provisioning stays keyed by the **Run GUID**.
_Avoid_: workflow id (for provisioning), issue number (for provisioning),
workflow GUID column

**Run lifecycle**:
The state machine every Run passes through — scheduled, processing, succeeded, failed,
cancelled — where each transition is an event the Orchestrator reacts to.

**Workflow status**:
The Issue-level lifecycle state: `working` (a Run is active), `waiting_for_human`
(paused for exactly one user reply), `delivered` (result published), `cancelled`,
`closed` (Issue closed).
_Avoid_: task state, stage

**Waiting for Human**:
A Workflow status: work is paused for exactly one user reply; released by `/resume` —
or by a review wake on the linked PR.
_Avoid_: blocked, on hold

**Handoff**:
A worker's act of transferring control to the User (clarification, decision, blocker):
the Run settles, the Workflow enters `waiting_for_human`, the reply (or a review wake)
starts a new Run with the same persisted session.
_Avoid_: pause, parking

### Provisioning

**Incus VM**:
The Incus virtual machine the **Run Worker** provisions per **Workflow**: it hosts that
workflow's Docker world — the agent container and the project containers the agent
creates — behind its own Docker daemon, isolated from the host daemon and from other
Workflows. Its lifecycle follows the **Workflow status** (stopped when a Run settles,
started on resume, destroyed when the Workflow closes).
_Avoid_: guest, Incus Container, DinD

**Active VM**:
An **Incus VM** that is Running (or still booting into Running) on the dev machine — the
resource footprint the **VM capacity limit** counts. A stopped workflow VM is not active;
its registry row survives for the next Run.
_Avoid_: live VM, busy VM

**VM capacity limit**:
The maximum number of **Active VMs** the Run Worker admits: a Run beyond the limit is
deferred — not failed, not dropped — until a slot frees. Counted live from Incus, never
from the run registry. Direct mode has no limit.
_Avoid_: concurrency cap, queue size, VM quota

**Local registry**:
The compose stack's `registry:2` on `127.0.0.1:5000` — the delivery path for profile
images into an **Incus VM**'s Docker daemon. `build-agents` pushes to it (repo path
`library/agent-<profile>`); the VM daemon mirrors it through the bridge gateway, so a
container create pulls the plain image name transparently.
_Avoid_: mirror daemon, push cache

### Bootstrap

**Bootstrap**:
The pipeline that brings the dev machine to a ready-to-run state — checks prerequisites,
validates `deploy/.env` and `secrets/`, repairs **Drift**, builds the agent and
control-plane images — and starts nothing: launching the stack stays `task run` /
`task run-incus`. Idempotent and re-runnable; never interactive (missing values are
reported, not prompted).
_Avoid_: local CI, setup wizard, bringup, deploy pipeline, `task up`

**Base image**:
The shared VM image (`azh-run-base`: Ubuntu 24.04 with a pinned docker-ce and the
registry mirror baked in) every **Incus VM** boots from. Rebuilt deliberately and rarely
(`--rebuild-base`), not per run.
_Avoid_: VM template, golden image (informal), snapshot

**Base image fingerprint**:
The content fingerprint of the **Base image** — what `Incus__BaseImageFingerprint` in
deploy/.env pins (readiness checks the fingerprint, never the alias). The **Bootstrap**
re-syncs the pin from Incus automatically after every rebuild.
_Avoid_: image alias (as the pin), image hash, image id

**Drift**:
The divergence between deploy/.env's machine-dependent values and the live environment
(base image fingerprint, bridge IP). The **Bootstrap** repairs the fingerprint and the
bridge IP from Incus (the source of truth) and reports everything else as missing or
wrong without changing it.
_Avoid_: stale config, desync, env rot

### Settings

**Setting**:
One typed configuration value read by the control plane or the worker — a knob with a
name, a type, and an explicit value in the **Settings file** (system settings) or on a
repository's registry record (repository settings). Machine-dependent values stay in
`deploy/.env`; secret values never enter configuration.
_Avoid_: config value, option, env var (that is a different plane), hardcode

**Settings file**:
The single home of system (global) **Settings**: `deploy/config/settings.json`,
committed to the repo, every value explicit, reloaded on change. A missing or invalid
value is an error — there are no defaults in code.
_Avoid_: appsettings.json, env, config store

**Repository settings**:
The **Settings** specific to one repository, stored on its registry record in Postgres
(today the PR base branch; VM image and agent settings are a future direction). Not the
**Grilled label**, not user settings — there is no user scope.
_Avoid_: project settings, per-repo overrides (informal)

### Commands

**Command**:
An authorized `@bot` comment directive from a User. Commands — together with the
**Review wake** — are the only things that wake the worker. Exactly three: `/start`,
`/stop`, `/resume`.
_Avoid_: slash command (grammar detail), hook, trigger word

**/start**:
Begins the delivery loop on an Issue; the Issue body is the request. Refused while a
Run is active.
_Avoid_: kickoff

**/stop**:
Cancels the Workflow: the active Run is stopped, no retry.
_Avoid_: cancel command, kill

**/resume**:
Releases a `waiting_for_human` Workflow; its trailing text is the User's reply and
reaches the worker as part of the new Run.
_Avoid_: continue, answer

**Review wake**:
A review left on the linked PR waking an idle Workflow (`delivered` or
`waiting_for_human`, no active Run) as a resume-like Run pinned to the PR and its
revision. While a Run is active, reviews are ignored — feedback arrives through
`/resume`.
_Avoid_: review trigger, feedback loop

### Worker

**azh-worker**:
The single agent profile that owns the whole delivery loop — requirements discovery,
specification, implementation, verification. It reads the Issue and its artifacts and
decides the next step itself; the control plane never assigns it a stage.
_Avoid_: lifecycle agent, coder, planner, reviewer (PoC profiles)

**Skill**:
A set of text instructions (`SKILL.md`) the worker reads and applies when its current
work calls for it. A Skill is not an agent, process, or running activity.
_Avoid_: stage, plugin

**Agent package**:
A Pi package the **azh-worker** profile declares, loaded into every session of it —
extension code, **Skills**, and prompt templates. A version change is always an explicit,
deliberate edit, never an automatic update.
_Avoid_: plugin, extension list

**Status label**:
A label from a fixed vocabulary (`grilling`, `writing-spec`, `implementing`,
`verifying`, `delivered`) that the Orchestrator puts on the Issue from
`report_progress` calls — the User's signal that work is moving. The `awaiting-user`
label overlays the current
status label whenever the Workflow is `waiting_for_human` (added on the park, removed
on the release).
_Avoid_: triage labels, board column

**Grilled label**:
A User-applied marker label (`grilled`) stating the Issue's requirements are already
settled (typically after a local grilling session); its presence lets the worker skip
the grilling interview. It is not a Status label; the control plane does not read it.
_Avoid_: ready-for-agent (a triage label)

**Spec-approval flag**:
A profile setting interpreted by the worker itself: after posting the Spec, request
a User decision before implementing. The Orchestrator does not enforce it.
_Avoid_: plan approval gate

### Signals

**Event**:
A signal the Orchestrator reacts to: a user Command, a GitHub state change, or the
worker's tool call.
_Avoid_: notification, trigger

**Event log**:
The append-only Postgres log every module writes to and reads from — the single channel
between modules and the single source of truth for what happened.
_Avoid_: bus, queue, outbox

**Stream**:
The ordering unit of the event log: all events of one root item (`item:owner/repo#n`).
Events that cannot be tied to one item ride the `global` stream. Strict order inside,
parallel across.
_Avoid_: partition, topic

**Consumer**:
A config-gated worker loop that processes its event types from the log; several
instances may run the same consumer where the design allows (the sync runs one instance
only).
_Avoid_: worker (run worker is a specific consumer), handler

**Dead-letter**:
Where the log parks an event after repeated failed deliveries, for inspection and replay.
_Avoid_: poison queue

**Completion**:
The explicit parameterless signal with which the worker ends a Run that did its work
(`report_completion`). A Run that ends without it has failed.
_Avoid_: done marker, finish signal

### Agent channel

**Task prompt**:
The single message that opens a Run. Rendered from run-input pointers only — Issue,
Command, agent/default branch, PR, review head; everything else the agent reads itself.
_Avoid_: run input (that is the data, not the rendered prompt), task description

**System prompt**:
The profile's behavioral contract, stable across the session: the direct-publication
model, the content rule, the delivery loop, and the completion rule live here.
_Avoid_: append system, boot prompt

**Communication tool**:
One of the seven signals (`report_progress`, `report_pr_creation`, the four escalation
markers, `report_completion`) the worker calls to move the loop; each call produces
exactly one Event. A Communication tool call carries no content payload — it parks,
labels, or settles; the user-visible content travels through the agent's own GitHub
writes (Agent-authored content).
_Avoid_: callback, marker tool, submit tool

**Progress report**:
The `report_progress(status)` tool call: sets the next Status label — a status-only
signal, the label is the whole visible contract. Called before state transitions.
_Avoid_: status update, heartbeat

**Tool manifest**:
The machine catalog of the worker's communication tools (`agents/_runtime/tools.json`),
baked into its image; reads and context are the agent's own built-ins (`gh`, file ops).
_Avoid_: tool list, allow-list

**Escalation**:
Handing an issue to the User because the worker cannot proceed on its own:
clarification, decision, blocker, or environment issue.
_Avoid_: raising, escalation ticket

**Blocker**:
A problem the worker cannot resolve independently, handed to the User with causes and
options.
_Avoid_: impediment

### Artifacts

**Spec**:
The agreed specification, posted by the worker itself as an issue comment (the input
for implementation); with `require_spec_approval` on, the worker requests the User's
decision before implementing.
_Avoid_: plan, requirements document

**Acceptance criteria**:
The verifiable conditions in the Spec against which the result is judged.
_Avoid_: requirements, definition of done

### Responsibilities

**Publication**:
Writing to GitHub. Split by author: content is the worker's own act (Agent-authored
content); the Orchestrator writes only Status labels and system notifications, through
the Publisher. Code delivery stays the worker's branch push via git protocol.
_Avoid_: posting, pushing (as Orchestrator acts), relayed publication

**Agent-authored content**:
The GitHub content the worker writes itself — its issue comments (questions, decision
requests, blockers, environment reports, the Spec, progress notes) and the Pull
Request with its description — under the token-scope guardrail, the boundary of what
the worker may write.
_Avoid_: direct publication (of labels), relayed content
