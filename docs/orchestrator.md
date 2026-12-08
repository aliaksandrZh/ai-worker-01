# Orchestrator

> The deterministic execution supervisor around the worker loop
> ([flows/README.md](flows/README.md)): it consumes events, admits commands, keeps
> exactly one active Run per Workflow, owns retries, timeouts and cancellation, and
> writes the control plane's two GitHub artifacts (Status labels, system notifications)
> through the Publisher. It never decides the next development step — that
> is the worker's job ([ADR-0007](adr/0007-one-worker-agent-per-issue-no-project-tracking.md));
> since ADR-0008 the agent authors and publishes its own content via `gh`.
> The current codebase (`src/Orchestration/Orchestrator.cs`) is the reference; reference
> symbols are cited inline as `(ref: …)`.

## 1. Responsibility and invariants

The Orchestrator is the only writer of orchestration state and the only writer of the
control plane's GitHub artifacts (Status labels, system notifications). It owns:

- command admission and authorization (minimum permission tier);
- the Workflow → Run hierarchy and all its transitions — **one active Run per Workflow**;
- the retry, timeout and cancellation policy;
- delivery: recording the agent-reported head PR and flipping `delivered` on run
  completion, plus label/notification routing to the Publisher
  ([publisher.md](publisher.md));
- wake rules: what schedules a Run and what never does.

Invariants:

1. **One active Run per Workflow** — a Run occupies the Workflow's single active slot
   while it is `scheduled` or `processing` (ref: `ActiveRunStatuses`, the admission
   gate in `HandleUserCommandAsync`); duplicates are refused with a notification, not
   dropped silently.
2. **The control plane writes only Status labels and system notifications** — the
   agent authors its own content via `gh` (ADR-0008, superseding ADR-0001's
   orchestrated-only rule); the Publisher is the sole writer of the two remaining
   kinds ([publisher.md](publisher.md)).
3. **No Task entity** — Runs belong to the Workflow directly; the run's workflow
   foreign key replaces the task foreign key. "What happened on this Issue" is one
   query over the Workflow's Runs.
4. **Permissions travel in the event** — GithubSync resolves the command author's
   permission at detection ([ADR-0006](adr/0006-github-sync-and-no-snapshot.md)); the Orchestrator
   gates on the payload and never reads GitHub.
5. **Events are the only input** — the Orchestrator reacts to nothing else
   ([flows/events.md](flows/events.md)); it holds zero GitHub knowledge.

## 2. Event pipeline

Every event from [flows/events.md](flows/events.md) goes through the same pipeline:

```
event → admission → one of: schedule (run_scheduled) · change Workflow state · ignore
      → run worker dispatch → run settles (report_completion or not)
      → terminal transition (deliver on the reported PR · retry · park)
```

- **Admission** decides *is this for us, now*: for commands — the author's permission
  (payload), the Workflow status gate (`start` on `waiting_for_human` is rejected:
  "reply with /resume"), the one-active-run rule, and `/resume`'s requirement that the
  parked Run already settled (ref: `HandleUserCommandAsync`). Rejections are recorded
  and notified, never dropped silently.
- **The Review wake** (`review_added`) is the second admission point: it schedules a
  resume-like Run only when the Workflow is idle — `delivered` or
  `waiting_for_human`, no active Run; every other status ignores it (ref:
  `HandleReviewAddedAsync`).
- **State bookkeeping without a Run**: `pr_updated` pins the review head; item
  closure stops everything.

## 3. State machines

### Workflow — the work on one Issue

Exactly one Workflow per Issue; it carries the status and owns at most one active Run.

```
working ──► waiting_for_human   (escalation, incomplete delivery, retry budget spent; overlay label applied)
        ──► delivered           (run completion with a reported PR: the agent's PR is up)
        ──► cancelled           (/stop; in-flight Run stopped, no retry)
        ──► closed              (item_closed; in-flight Run stopped)
waiting_for_human ──► working   (/resume, or the review wake)
delivered ──► working           (/start round 2, or the review wake)
```

`waiting_for_human` is a Workflow status (not a separate parked entity): the parked
thing is the loop itself, released by exactly one `/resume` reply — or by the review
wake arriving while the Workflow waits.

### Run — one worker execution

```
scheduled ──► processing ──► succeeded   (settled with report_completion)
                    │────► failed        (settled without it, never started, watchdog timeout)
                    └────► cancelled     (stopped on /stop or item closure)
```

Runs execute sequentially within a Workflow (ref: `ActiveRunStatuses` and
`PostgresOrchestrationState.GetActiveRunAsync`).
The run worker owns dispatch and settlement; the Orchestrator consumes the terminal
events (`run_completed`, `run_failed`) and applies the transition (ref:
`HandleRunCompletedAsync`, `HandleRunFailedAsync`). A late terminal event after a park
changes nothing — a parked Workflow is not resurrected by a Run it already gave up on.

## 4. Wake rules and policies

| Trigger | Decision |
|---|---|
| `/start` | admit unless a Run is active or the Workflow is `waiting_for_human`; schedule the first Run (command text = wake fact) |
| `/resume <text>` | admit only when `waiting_for_human` and no Run is active; schedule the next Run with the text delivered verbatim and the previous pi session continued (ref: `StartRunAsync`) |
| `/stop` | always admitted: workflow → `cancelled`, active Run stopped, no retry |
| `review_added` | wake the idle Workflow (`delivered`/`waiting_for_human`) as a resume-like Run pinned to the PR and its revision; ignored while a Run is active |
| `pr_updated` | never wakes; pins the head sha |
| `item_closed` | never wakes; closes the Workflow, stops in-flight Runs |
| Run failed | auto-retry while failed+cancelled attempts since the last success ≤ `MaxRunRetries` (ref: `TerminalAttemptsSinceLastSuccess`); the retry is a **new Run with a fresh session**; past the budget → `waiting_for_human` + user notification (a missing agent image parks silently — the notification would be noise) |

The stage routing registry, the plan-approval admission gate, the approve/changes
decision grammar, and the review/fixing round caps are deleted: the worker decides the
process; the Orchestrator only guards execution (ADR-0007).

## 5. Delivery, labels and notifications

The agent authors and publishes its own content via `gh` (ADR-0008); the Orchestrator
writes only the two kinds below through the Publisher ([publisher.md](publisher.md)).

- **Progress** (`progress_reported`) → remove the other status-vocabulary labels, add
  the reported one (the self-heal backstop: the issue always shows one current
  status); an unknown status is logged and dropped, never published (ref:
  `HandleProgressReportedAsync`). There is no note publication — notes are ordinary
  comments the agent posts itself.
- **PR report** (`pr_reported`) → validate the URL structurally against the
  Workflow's owner/repo and record the PR number as the Workflow's head PR — the
  pointer the Review wake and review-revision pinning consume; no status change
  (ref: `HandlePrCreationReportedAsync`). A URL that does not match the Workflow's
  repository is logged and dropped, never recorded.
- **Delivery** (`run_completed`) → the Run's git facts are recorded as Workflow
  pointers; the Run's `pr_reported` event decides the flip: a reported PR (parsed to
  the same owner/repo) records the head PR and flips `delivered`; pushed commits with
  no reported PR park `waiting_for_human` + system notification (incomplete delivery
  must be visible); no git facts parks + notifies the same way. A late completion
  after a park delivers nothing (ref: `HandleRunCompletedAsync`). The Orchestrator
  never creates a PR.
- **Escalations** (`clarification_requested`, `blocker_reported`,
  `review_decision_requested`, `env_issue_reported`) → park `waiting_for_human`
  (the `awaiting-user` overlay label goes on, keyed on the causation id so a
  redelivery cannot re-publish it) and request the Run's stop. They publish
  NOTHING: the agent's own `gh` comment is the user-visible question — the marker is
  a pure park signal, its `commentUrl` is recorded on the event only (no consumer
  yet) (ref: `HandleEscalationAsync`, `ParkForHumanAsync`).
- **Overlay release**: `/resume` (and a review wake on a `waiting_for_human`
  Workflow) removes the overlay — the status label underneath shows again.
- **Notifications** (rejections, run failures with exhausted retries,
  incomplete-delivery parks) are `publish_comment` outputs; a notification is output,
  never an input event — the Orchestrator's own comments can never wake a parked
  Workflow.

## 6. Cancellation and closure

- **`/stop`** → workflow → `cancelled`, `run_stop_requested` for the active Run, all
  scheduled work dropped; no retry; `workflow_vm_release_requested` for the workflow's
  Incus VM (ADR-0010).
- **`item_closed`** → workflow → `closed`, in-flight Runs stopped, nothing is woken;
  reopening the Issue does not resurrect it, a fresh `/start` does;
  `workflow_vm_release_requested` for the workflow's Incus VM (ADR-0010).

## 7. Session continuity

The worker's `/resume` reply continues the previous Run's pi session (GLOSSARY
"Handoff"): the globally unique session id is generated per Run, persisted on the run
row and the `run_scheduled` event, and a resumed Run inherits the *session home's* id
— the anchor run whose tree holds the session file — via `ResumeRunId` plus the anchor's
provisioning name (`ResumeRunGuid`; ref: `StartRunAsync`). Retries deliberately do the
opposite: a fresh session, so a failed Run's context is never resumed. Continuation is
a profile setting (settings.json `Orchestrator:ProfileResumeSession`), on by default for `azh-worker` (ADR-0011).

The Run's own identity follows the same rule ([ADR-0009](adr/0009-run-guid-provisioning.md)):
every fresh run row — retry and resume alike — carries a globally unique `RunGuid`, and
all provisioning (run tree, container, spool eventIds) keys on it; the numeric run id
stays the Event Log's ordering key only.

The Workflow above the Runs has the same-shaped identity ([ADR-0010](adr/0010-incus-vm-isolated-provisioning.md)):
its id IS the **Workflow GUID** — the uuid the Orchestrator generates at workflow
creation (`GetOrCreateWorkflowAsync`; on a conflict the existing row is returned, so
retries and resumes share it). Every event the Orchestrator appends carries the GUID in
its `WorkflowId` correlation column, so the worker and the publishers see the Workflow's
identity through the events they already consume. A database reset's new numeric-id era
therefore cannot remap Workflow-keyed provisioning onto a previous era's leftovers.

## 8. Boundaries

All consumers (GithubSync, Orchestration, Run Worker, Publisher) are in-process
workers of one app host ([ADR-0004](adr/0004-one-app-host.md)); the table below is
about module seams, not processes.

| Neighbor | Direction | Contract |
|---|---|---|
| **GithubSync** | in | `user_command` with author permission + sync events; it owns the command grammar and every GitHub read |
| **Run Worker** | in/out | consumes `run_scheduled` / `run_stop_requested` / `workflow_vm_release_requested` / `agent_callback` (the Bridge ingest rows the worker translates), emits terminal events; it owns container execution, sessions, the workflow's Incus VM, and the run watchdog ([run-worker.md](run-worker.md)) |
| **Publisher** | out | consumes `publish_comment` / `publish_label` — Status labels and system notifications; no publication beats come back (ADR-0008) ([publisher.md](publisher.md)) |
| **Config plane** | in | the settings file (`settings.json`, ADR-0011) — the Orchestrator group: permission tier, worker profile, status-label vocabulary, retry budget, default-branch fallback, awaiting-user label, profile secrets/session maps; desired configuration lives in files, never in the DB — the repository registry is the one exception (ADR-0011, default branches read from Postgres rows) |
