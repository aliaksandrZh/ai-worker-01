# Orchestrator

> The deterministic execution supervisor around the worker loop
> ([flows/README.md](flows/README.md)): it consumes events, admits commands, keeps
> exactly one active Run per Workflow, owns retries, timeouts and cancellation, and
> publishes agent output to GitHub. It never decides the next development step — that
> is the worker's job ([ADR-0007](adr/0007-one-worker-agent-per-issue-no-project-tracking.md)).
> The current codebase (`src/Orchestration/Orchestrator.cs`) is the reference; reference
> symbols are cited inline as `(ref: …)`.

## 1. Responsibility and invariants

The Orchestrator is the only writer of orchestration state and the only publisher to
GitHub. It owns:

- command admission and authorization (minimum permission tier);
- the Workflow → Run hierarchy and all its transitions — **one active Run per Workflow**;
- the retry, timeout and cancellation policy;
- publication routing: turning agent tool events into `publish_*` events for the
  Publisher ([publisher.md](publisher.md));
- wake rules: what schedules a Run and what never does.

Invariants:

1. **One active Run per Workflow** — a Run occupies the Workflow's single active slot
   while it is `scheduled` or `processing` (ref: `ActiveRunStatuses`, the admission
   gate in `HandleUserCommandAsync`); duplicates are refused with a notification, not
   dropped silently.
2. **Agents never write to GitHub** — publication goes through the Orchestrator
   (ADR-0001); the sole exception is the worker's branch push.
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
      → terminal transition (publish PR · retry · park)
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
working ──► waiting_for_human   (escalation, decision, retry budget spent; overlay label applied)
        ──► delivered           (pr_published: the PR is up)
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

Runs execute sequentially within a Workflow (ref: `Run.cs`, the active-slot check).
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
| PR publication failed permanently (`publish_failed`) | park `waiting_for_human` + notify: processing must never be terminal |

The stage routing registry, the plan-approval admission gate, the approve/changes
decision grammar, and the review/fixing round caps are deleted: the worker decides the
process; the Orchestrator only guards execution (ADR-0007).

## 5. Publication and notifications

- **Spec** (`specs_submitted`) → `publish_comment` on the issue (ref:
  `HandleSpecsSubmittedAsync`).
- **Progress** (`progress_reported`) → remove the other status-vocabulary labels, add
  the reported one, and publish the note (when present) as a short comment; an unknown
  status is logged and dropped, never published (ref: `HandleProgressReportedAsync`).
- **PR** (`run_completed` with git facts + `pr_description_submitted`) →
  `publish_pr` (create; the head is the branch the Run pushed, the base comes from the
  repositories config). `pr_published` flips the Workflow to `delivered` and records
  the real PR number; a Run that completes without git facts parks for a human
  (ref: `HandleRunCompletedAsync`).
- **Escalations** (`clarification_requested`, `blocker_reported`,
  `review_decision_requested`, `env_issue_reported`) → park `waiting_for_human`
  (the `awaiting-user` overlay label goes on, keyed on the causation id so a
  redelivery cannot re-publish it), request the Run's stop, notify the User with the
  instruction to reply `@bot /resume` (ref: `HandleEscalationAsync`,
  `ParkForHumanAsync`).
- **Overlay release**: `/resume` (and a review wake on a `waiting_for_human`
  Workflow) removes the overlay — the status label underneath shows again.
- **Notifications** (rejections, failures, cancellations) are `publish_comment`
  outputs; a notification is output, never an input event — the Orchestrator's own
  comments can never wake a parked Workflow.

## 6. Cancellation and closure

- **`/stop`** → workflow → `cancelled`, `run_stop_requested` for the active Run, all
  scheduled work dropped; no retry.
- **`item_closed`** → workflow → `closed`, in-flight Runs stopped — nothing is woken;
  reopening the Issue does not resurrect it, a fresh `/start` does.

## 7. Session continuity

The worker's `/resume` reply continues the previous Run's pi session (GLOSSARY
"Handoff"): the globally unique session id is generated per Run, persisted on the run
row and the `run_scheduled` event, and a resumed Run inherits the *session home's* id
— the anchor run whose tree holds the session file — via `ResumeRunId` (ref:
`StartRunAsync`; [run-session-id.md](run-session-id.md)). Retries deliberately do the
opposite: a fresh session, so a failed Run's context is never resumed. Continuation is
a profile setting (`profile_resume_session`), on by default for `azh-worker`.

## 8. Boundaries

All consumers (GithubSync, Orchestration, Run Worker, Publisher) are in-process
workers of one app host ([ADR-0004](adr/0004-one-app-host.md)); the table below is
about module seams, not processes.

| Neighbor | Direction | Contract |
|---|---|---|
| **GithubSync** | in | `user_command` with author permission + sync events; it owns the command grammar and every GitHub read |
| **Run Worker** | in/out | consumes `run_scheduled` / `run_stop_requested`, emits terminal events; it owns container execution, sessions, and the run watchdog ([run-worker.md](run-worker.md)) |
| **Publisher** | out | consumes `publish_*`, reports back `pr_published` / `publish_failed` ([publisher.md](publisher.md)) |
| **Config plane** | in | JSON (`system.json`, `repositories.json`) loaded at startup: permission tier, worker profile, status-label vocabulary, retry budget, default branches, profile secrets/session maps; desired configuration lives in files, never in the DB |
