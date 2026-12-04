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

**Run lifecycle**:
The state machine every Run passes through — scheduled, processing, succeeded, failed,
cancelled — where each transition is an event the Orchestrator reacts to.

**Workflow status**:
The Issue-level lifecycle state: `working` (a Run is active), `waiting_for_human`
(paused for exactly one user reply), `delivered` (result published), `cancelled`,
`closed` (Issue closed).
_Avoid_: task state, stage

**Waiting for Human**:
A Workflow status: work is paused until exactly one user reply arrives; released by
`/resume`.
_Avoid_: blocked, on hold

**Handoff**:
A worker's act of transferring control to the User (clarification, decision, blocker):
the Run settles, the Workflow enters `waiting_for_human`, the reply starts a new Run
with the same persisted session.
_Avoid_: pause, parking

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

**Status label**:
A label from a fixed vocabulary (`grilling`, `writing-spec`, `implementing`,
`delivered`) that the Orchestrator puts on the Issue from `report_progress` calls —
the User's signal that work is moving. The `awaiting-user` label overlays the current
status label whenever the Workflow is `waiting_for_human` (added on the park, removed
on the release).
_Avoid_: triage labels, board column

**Spec-approval flag**:
A profile setting interpreted by the worker itself: after publishing the Spec, request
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
The ordering unit of the event log: all events of one Issue. Strict order inside,
parallel across.
_Avoid_: partition, topic

**Consumer**:
A config-gated worker loop that processes its event types from the log; several
instances may run the same consumer.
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
The profile's behavioral contract, stable across the session: the publication rule, the
delivery loop, and the completion rule live here.
_Avoid_: append system, boot prompt

**Communication tool**:
The worker's only channel to the Orchestrator and the User; each call produces exactly
one Event that carries the payload. Publication to GitHub is never part of a
Communication tool call — it is the Orchestrator's act, triggered by the Event.
_Avoid_: callback, marker tool

**Progress report**:
The `report_progress(status, note?)` tool call: sets the next Status label and, with a
note, publishes a short comment. Called before state transitions.
_Avoid_: status update, heartbeat

**Tool manifest**:
The full catalog of tools the worker may use — communication and context — baked into
its image.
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
The agreed specification, published by the Orchestrator as a comment on the Issue
(`submit_specs`); the input for implementation.
_Avoid_: plan, requirements document

**Acceptance criteria**:
The verifiable conditions in the Spec against which the result is judged.
_Avoid_: requirements, definition of done

**PR description**:
The `submit_pr_description` payload from which the Orchestrator creates the Pull
Request after implementation.
_Avoid_: PR body template

### Responsibilities

**Publication**:
The Orchestrator's exclusive act of writing agent-produced artifacts (Spec, progress
notes, labels, PR) to GitHub; the worker never writes there directly. Code delivery is
the single exception: the worker pushes its working branch via git protocol.
_Avoid_: posting, pushing
