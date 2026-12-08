# Events

> Events are delivered through the Postgres Event Log ([../eventlog.md](../eventlog.md),
> [ADR-0002](../adr/0002-event-log.md)) — this document is their vocabulary, not their
> transport. The C# records live in `src/Events/Events/`; `EventRegistry.cs` maps type
> names to payload types.
>
> An **event** is anything the Orchestrator must react to: a user Command, a GitHub
> state change, or the worker's tool call. Only three things wake the worker
> (GLOSSARY "Command"): an admitted `user_command` and the Review wake — a
> `review_added` on an idle Workflow. Everything else is state bookkeeping
> (status pins, label/notification routing) or is ignored outright.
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
root item (`item:owner/repo#n`); the Bridge's raw `agent_callback` rows ride the
`global` stream.

| Event | Carries | Effect on the loop |
|---|---|---|
| `item_changed` | issue/PR: title, body, state, labels — the item's whole visible state; the eventId fingerprints all of it | nothing — no wake, no queue |
| `item_closed` | explicit terminal beat when the root item closes | closes the Workflow; in-flight Runs stop, as on `/stop`; nothing woken |
| `comment_changed` | added / edited (deletion is not detected — a removed comment simply disappears from the re-detection) | nothing by itself; the source of `user_command` |
| `review_added` | submitted review on the PR: verdict + body | the **Review wake** (GLOSSARY): schedules a resume-like Run only when the Workflow is idle (`delivered` or `waiting_for_human`, no active Run); ignored while a Run is active; dedup is inherent (fingerprint) plus the wake gate |
| `pr_updated` | new commits on the PR (head sha) | never wakes the worker — pins the revision (the Workflow's review head) a review-feedback Run reviews |

## Agent tool events

Every communication tool call inside a Run produces exactly one event — the tool call
is the mechanism, the event is what the Orchestrator consumes (mapping in
[tools.md](tools.md), transport in [../run-worker.md](../run-worker.md) route `tool`).
The events carry **no content payloads** (ADR-0008: the agent's own `gh` comment is the
user-visible content): the escalation events carry only the optional comment URL, the
progress event the status, the PR event the PR URL. `report_completion` is deliberately
absent from the table — its observed call is the terminal completion callback (the
settle mandate), rendered as `run_completed`/`run_failed`, not a payload event.

| Event | Produced by tool | Effect |
|---|---|---|
| `clarification_requested` | `request_clarification` | `waiting_for_human` (the run is stopped); carries only the optional `commentUrl` — the agent's own posted comment, recorded with no consumer yet |
| `blocker_reported` | `report_blocker` | `waiting_for_human`; optional `commentUrl` only |
| `review_decision_requested` | `request_decision` | `waiting_for_human`; optional `commentUrl` only |
| `env_issue_reported` | `report_env_issue` | `waiting_for_human`; optional `commentUrl` only |
| `progress_reported` | `report_progress` | sets the Status label from the fixed vocabulary (a switch removes the other vocabulary labels — the self-heal backstop); unknown statuses are logged, never published |
| `pr_reported` | `report_pr_creation` | records the PR number as the Workflow's head PR (the URL is validated structurally against the Workflow's repository); no status change — delivery happens when the Run that reported the PR completes |

## Publication events (Orchestrator → Publisher)

The Orchestrator's output channel to the Publisher consumer
([../publisher.md](../publisher.md)): one event per write, a deterministic idempotency
key derived from Workflow and Run ids (no task ids anywhere — the Task entity is
deleted), riding the root item's stream. Two kinds only (ADR-0008): Status labels and
system notifications.

| Event | Covers |
|---|---|
| `publish_comment` | system notifications — Orchestrator-authored comments (rejections, run failures with exhausted retries, incomplete-delivery parks) |
| `publish_label` | one Status label mutation (fixed vocabulary + the `awaiting-user` overlay): add or remove |

The PR is no longer published (it is agent-direct, ADR-0008): `publish_pr`,
`pr_published`, and `publish_failed` are gone — delivery keys on the Run's
`pr_reported` report, consumed at run completion.

The only label writes are Status labels from the fixed vocabulary plus the
`awaiting-user` overlay (added on every park, removed on release); AI-scope trigger
labels are read-only — adding one is a human act.

## Run lifecycle events

Only admitted commands and the review wake schedule Runs; retries and resumes schedule
because the previous Run settled or is parked. The run worker owns the rest of the
lifecycle: it claims a scheduled Run when capacity allows. **No free VM capacity defers**
(ADR-0010 amendment #106): a claim beyond the Active-VM ceiling is released unprocessed —
re-claimed every poll until a slot frees, never failed. If the Run cannot start for
another reason (missing image, unavailable environment), the worker refuses and emits
`run_failed` — the Orchestrator then applies its retry policy.

| Event | Produced by | Effect |
|---|---|---|
| `run_scheduled` | Orchestrator, after admitting | the Run is queued; the payload carries the pointer-only `RunInput` (item, PR, command text, profile, branch/review pins, session id) and the profile's secret NAMES |
| `run_processing` | run worker, on claiming | the agent Run starts |
| `run_stop_requested` | Orchestrator, on the cancel path | the run worker stops the container (see [../run-worker.md](../run-worker.md)) |
| `run_completed` | run worker, on a Run settled **with** `report_completion` | carries the Run's git facts (branch, commit) — the Orchestrator records them as Workflow pointers and delivers on the Run's `pr_reported` report (present → head PR + `delivered`; absent with git facts → park + notification); a late completion after a park delivers nothing |
| `run_failed` | run worker — never started, settled **without** `report_completion`, crashed, or watchdog timeout | auto-retry as a new Run (fresh session) while the retry budget lasts, else `waiting_for_human` + user notification |
| `run_cancelled` | run worker, on stopping for `run_stop_requested` | the Run is terminal |
| `agent_callback` | the Bridge's `POST /events` egress (terminal + `tool` routes) | the raw ingest rows the Run Worker translates into the events above; heartbeats and progress pings are recorded but carry no state |

## Not events

- **The agent's content writes** (comments, the PR it creates) are the worker's own
  `gh` acts (ADR-0008) — no event announces them; the Orchestrator consumes only the
  six tool events above. See the publication rule in [tools.md](tools.md).
- **User-facing notifications** (failures, rejections, cancellations) are Orchestrator
  output, never input events.
- **Issue edits, ordinary comments, label changes** — not in the vocabulary at all;
  they never reach a Run.
