# Events

> Events are delivered through the Postgres Event Log ([../eventlog.md](../eventlog.md),
> [ADR-0002](../adr/0002-event-log.md)) — this document is their vocabulary, not their
> transport. The C# records live in `src/Events/Events/` (`IEvent.cs` indexes them).
>
> An **event** is anything the Orchestrator must react to: a user Command, a GitHub
> state change, or the worker's tool call. Only three things wake the worker
> (GLOSSARY "Command"): an admitted `user_command` and the Review wake — a
> `review_added` on an idle Workflow. Everything else is state bookkeeping
> (status pins, publication routing) or is ignored outright.
>
> Every accepted event goes through the Orchestrator, and exactly one of: it schedules
> a Run (`run_scheduled` — the only way a Run ever starts), it changes Workflow state
> without one (`waiting_for_human`, cancel, close), or it is ignored. A restarted loop
> is always a **new Run**; a resumed Run continues the persisted pi session.

## User events

| Event | Produced by | Effect |
|---|---|---|
| `user_command` | GithubSync parses a bot-mention directive on an issue or PR (`comment_changed` carries it); grammar, author permission and the trailing text travel in the payload. Exactly three commands: `start`, `stop`, `resume` — anything else is dropped at derivation | `start` schedules the first Run of the loop (refused while a Run is active or the Workflow is `waiting_for_human`; `delivered`/`cancelled`/`closed` start a fresh round); `stop` cancels the Workflow; `resume` releases `waiting_for_human`, its trailing text reaches the new Run verbatim |

There is no separate decision, cancel or clarification event family: every user reply
is a `/resume` with text, and `/stop` is the cancellation path (ADR-0007 — the
approve/changes decision grammar is deleted).

## Sync events (GithubSync → EventLog)

Raw normalized GitHub state changes — the only GitHub facts any other module consumes
([../github-sync.md](../github-sync.md)); GithubSync derives `user_command` from parsed
comments. Each carries a content-fingerprinted `eventId`; the EventLog's unique
`(type, eventId)` index silently drops a re-detected identical change. Stream key: the
root item, else the repo.

| Event | Carries | Effect on the loop |
|---|---|---|
| `item_changed` | issue/PR: title, body, state, labels — the item's whole visible state; the eventId fingerprints all of it | nothing — no wake, no queue |
| `item_closed` | explicit terminal beat when the root item closes | closes the Workflow; in-flight Runs stop, as on `/stop`; nothing woken |
| `comment_changed` | added / edited / **deleted** (tombstone flag) | nothing by itself; the source of `user_command` |
| `review_added` | submitted review on the PR: verdict + body + inline comments | the **Review wake** (GLOSSARY): schedules a resume-like Run only when the Workflow is idle (`delivered` or `waiting_for_human`, no active Run); ignored while a Run is active; dedup is inherent (fingerprint) plus the wake gate |
| `pr_updated` | new commits on the PR (head sha) | never wakes the worker — pins the revision (the Workflow's review head) a review-feedback Run reviews |

## Agent tool events

Every communication tool call inside a Run produces exactly one event — the tool call
is the mechanism, the event is what the Orchestrator consumes (mapping in
[tools.md](tools.md), transport in [../run-worker.md](../run-worker.md) route `tool`).
Escalation events park the Workflow in `waiting_for_human`, stop the waiting Run, and
notify the User; the `/resume` reply releases it.

| Event | Produced by tool | Effect |
|---|---|---|
| `specs_submitted` | `submit_specs` | publishes the Spec as an issue comment; with `require_spec_approval` on, the worker requests a decision before implementing (a profile setting — the Orchestrator does not enforce it) |
| `clarification_requested` | `request_clarification` | `waiting_for_human` |
| `blocker_reported` | `report_blocker` | `waiting_for_human` |
| `review_decision_requested` | `request_decision` | `waiting_for_human` |
| `env_issue_reported` | `report_env_issue` | `waiting_for_human` |
| `progress_reported` | `report_progress` | sets the Status label from the fixed vocabulary (a switch removes the other vocabulary labels) and publishes the note (when present) as a short comment; unknown statuses are logged, never published |
| `pr_description_submitted` | `submit_pr_description` | carries the PR title/body the Orchestrator publishes after the Run completes |

## Publication events (Orchestrator → Publisher)

The Orchestrator's output channel to the Publisher consumer
([../publisher.md](../publisher.md)): one event per artifact, a deterministic idempotency
key derived from Workflow and Run ids (no task ids anywhere — the Task entity is
deleted), riding the root item's stream.

| Event | Covers |
|---|---|
| `publish_comment` | the Spec, progress notes, notifications — an issue/PR comment |
| `publish_pr` | PR create (and later update against the published PR) |
| `publish_label` | one Status label mutation (fixed vocabulary): add or remove |

Two Publisher-emitted beats close the loop:

| Event | Produced by | Effect |
|---|---|---|
| `pr_published` | Publisher, after a successful PR create | the Orchestrator records the real PR number and sets the Workflow `delivered` |
| `publish_failed` | Publisher, when a PR publication dies permanently | the Workflow parks `waiting_for_human` — processing must never be terminal |

The only label writes are Status labels from the fixed vocabulary plus the
`awaiting-user` overlay (added on every park, removed on release); AI-scope trigger
labels are read-only — adding one is a human act.

## Run lifecycle events

Only admitted commands and the review wake schedule Runs; retries and resumes schedule
because the previous Run settled or is parked. The run worker owns the rest of the
lifecycle: it claims a scheduled Run when capacity allows; if the Run cannot start (no
free capacity, missing image, unavailable environment), the worker refuses and emits
`run_failed` — the Orchestrator then applies its retry policy.

| Event | Produced by | Effect |
|---|---|---|
| `run_scheduled` | Orchestrator, after admitting | the Run is queued; the payload carries the pointer-only `RunInput` (item, PR, command text, profile, branch/review pins, session id) and the profile's secret NAMES |
| `run_processing` | run worker, on claiming | the agent Run starts |
| `run_stop_requested` | Orchestrator, on the cancel path | the run worker stops the container (see [../run-worker.md](../run-worker.md)) |
| `run_completed` | run worker, on a Run settled **with** `report_completion` | carries the Run's git facts (branch, commit) — the Orchestrator records them as Workflow pointers and publishes the PR; a late completion after a park delivers nothing |
| `run_failed` | run worker — never started, settled **without** `report_completion`, crashed, or watchdog timeout | auto-retry as a new Run (fresh session) while the retry budget lasts, else `waiting_for_human` + user notification |
| `run_cancelled` | run worker, on stopping for `run_stop_requested` | the Run is terminal |
| `agent_callback` | the Bridge's `POST /events` egress (terminal + `tool` routes) | the raw ingest rows the Run Worker translates into the events above; heartbeats and progress pings are recorded but carry no state |

## Not events

- **Publication** (Spec comment, PR creation) is an Orchestrator action, not an event
  the Orchestrator consumes — see the publication rule in [tools.md](tools.md).
- **User-facing notifications** (failures, rejections, cancellations) are Orchestrator
  output, never input events.
- **Issue edits, ordinary comments, label changes** — not in the vocabulary at all;
  they never reach a Run.
