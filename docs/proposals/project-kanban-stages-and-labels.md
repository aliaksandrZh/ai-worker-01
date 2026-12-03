# Proposal: azh-worker — agent-directed delivery loop (V1)

> **Status: agreed design, ready for implementation.** Supersedes the earlier
> full-vision version of this file (project tracking, parent/child issues, board
> automation); see [ADR-0007](../adr/0007-one-worker-agent-per-issue-no-project-tracking.md).
> Scope: one autonomous worker agent per GitHub Issue; the project-tracking layer is
> deliberately dropped from V1 and returns as a later extension.

## 1. Goals

- Get a working agent-directed loop: Issue → requirements clarified → implemented →
  result delivered. Nothing between the user and the result but the worker.
- Make the worker, guided by Skills, decide every next step itself.
- Keep the control plane a **deterministic execution supervisor**: authorization,
  event admission, one active Run per Workflow, retries, timeouts, cancellation,
  durable event delivery.
- Minimal surface: three user commands, one agent profile, typed tools, status
  labels. Extend later (board, tickets, agent orchestrator, direct `gh`).

## 2. What stays and what goes

Control plane components keep their existing responsibilities; the change is who
decides the development steps and how much machinery exists around it.

| Component | Responsibility kept |
|---|---|
| GithubSync / Poller | Reads GitHub, parses commands, resolves author permissions, emits normalized events |
| EventLog | Durable transport with ordering, redelivery, deduplication |
| Orchestrator | Admission, Workflow/Run records, scheduling, one-active-Run rule, retries, timeouts |
| Run Worker | Starts and supervises agent containers and sessions; reports Run lifecycle events |
| Publisher | Publishes agent-produced artifacts: Spec comments, progress notes, labels, PR |
| PostgreSQL | EventLog and execution state |

Removed from V1:

- **GitHub Projects V2 board** — columns, `project_item_changed` handling, board
  transitions as triggers. (Board automation was scaffold-only in code; nothing is lost.)
- **Parent/child Issues and ticket decomposition** — `to-tickets`, `start_child_issue`,
  `waiting_for_child`, `AwaitingChildWorkflowId`, blocker relationships. (Zero code existed.)
- **The Task entity** — Workflow = Issue; statuses and handoffs live on the Workflow;
  `task_id` leaves event correlation; retries are new Runs.
- **Per-stage agent profiles and stage routing** — `CommandRegistry`, fixed
  Plan→Develop→Review→Test chaining in `Orchestrator.cs`, the
  coder/planner/reviewer/tech-lead/triage/stub profiles. One `azh-worker` profile instead.
- **`user_decision` events and the approve/changes grammar** — `/resume <text>` is the
  only reply mechanism.

## 3. The control loop

~~~text
GitHub comment "@bot /start"          GitHub "@bot /resume <text>" / "@bot /stop"
              |                                        |
              v                                        v
          GithubSync (parse command, resolve permissions)
              |
              v
           EventLog
              |
              v
     Orchestrator admission
     - authorize (permission tier)
     - check Workflow status / idempotency
     - one active Run per Workflow
              |
              v
       Run Worker starts azh-worker container
       (input.json pointers; session restored on resume)
              |
              v
        Worker reads Issue and decides the next step
        (grill / spec / implement, via Skills)
              |
              v
     Communication tools -> typed events
     (clarification, decision, blocker, progress, spec, PR description, completion)
              |
              v
           EventLog -> Orchestrator -> Publisher
     (labels, comments, PR are published by the Orchestrator)
~~~

The worker answers **what should happen next?** The control plane answers **is this
allowed, and how is it executed reliably?** No component translates a trigger into a
development stage — that mapping is the worker's job.

## 4. Commands and wake-ups

Exactly three commands; nothing else wakes the worker.

| Command | Semantics |
|---|---|
| `/start` | Begins the loop on an Issue (Issue body = request). Refused while a Run is active; allowed again on `delivered`, `closed`, or `cancelled` Workflows (round 2) |
| `/stop` | Cancels the Workflow: active Run stopped, no retry, status `cancelled` |
| `/resume <text>` | The only release from `waiting_for_human`; the trailing text is the user's reply and reaches the new Run (this fixes the known trailing-context gap) |

| Incoming change | Handling |
|---|---|
| New Issue created | Nothing. The worker starts only on `/start` |
| Issue edited, ordinary comments, label changes | Nothing; never queued or deferred |
| Issue closed | Workflow status → `closed`; no wake-up; in-flight Run is stopped |
| `pr_updated` (new commits on the PR) | Never wakes the worker — pushes are the worker's own doing |
| `review_added` on the linked PR | Wakes the worker **only when no Run is active** (feedback arrived while idle); otherwise ignored, feedback goes via `/resume` |

Wake admission is idempotent: redelivery of a command must not create duplicate Runs.

## 5. Workflow and Run model

- **One Workflow per GitHub Issue** (repo + issue number, created idempotently by
  GithubSync). No Task entity.
- **Workflow statuses**: `working` | `waiting_for_human` | `delivered` | `cancelled` | `closed`.
- **At most one active Run per Workflow** — the only concurrency rule.
- **Run boundaries**: a Run does grill → spec → implement continuously until it hits
  a handoff (`request_clarification` / `request_decision` / `report_blocker`) or its
  execution budget. There is no per-stage Run and no Skill-per-Run rule.
- **Handoff/resume**: the Run settles, Workflow → `waiting_for_human`; `/resume`
  starts a new Run in a new container that restores the same persisted Pi session
  (existing `ResumeRunId` + `profile_resume_session` mechanism).
- **Retry**: a failed Run is retried (or escalated to the user) per existing
  Orchestrator policy, as a new Run on the same Workflow.
- **Run input** (`RunInput` v2, pointers-only): `ItemNumber`, `Command`, `Profile`,
  `AgentBranch?`, `DefaultBranch`, `PrNumber?`, `SessionId`, `ResumeRunId?`.
  **`PlanCommentId` is removed.** No Trigger object in V1: `Command` and `CommandDraft`
  text are the only wake facts.

## 6. The worker

**One profile: `azh-worker`** — autonomous, owns the whole loop, decides the next step
from the Issue state. All other profiles are deleted as PoC.

### Skills

| Skill | Source / work |
|---|---|
| `grill-with-docs` | New; composes `grilling` + `domain-modeling` into a requirements interview that writes glossary/ADR updates into the repo |
| `to-spec` | Adapted from the existing tech-lead skill: explore the repo, publish the Spec as an Issue comment; no second interview |
| `implement` | New: TDD where practical, typecheck, focused tests, full suite, commit; code review runs **inside** via `tdd`/`code-review`/`codebase-design` text and Pi sub-agents, fixes committed before completion |
| `grilling`, `domain-modeling`, `tdd`, `code-review`, `codebase-design` | Bundled reference instructions, loaded on demand |

Skills are packaged in a Pi-discoverable location in the worker image and are
model-invocable (the worker loads them when the state calls for it; `/skill:name`
remains a manual override).

### Profile settings

- `require_spec_approval` — interpreted **by the worker**: after `submit_specs`,
  call `request_decision` and settle the Run before implementing. The Orchestrator
  does not enforce this.
- Session continuation (`resume_session: continue`) — required for handoff resume.

### Progress visibility

The worker calls **`report_progress(status, note?)`** before state transitions. The
Orchestrator sets the Status label from a fixed vocabulary —
`grilling` / `writing-spec` / `implementing` / `delivered` / `awaiting-user` — and
publishes the note as a short comment. The vocabulary is configuration; the worker
never invents labels. This is the V1 replacement for the board: a user looking at the
Issue always sees whether work is moving.

## 7. Tool trim

The tool manifest is trimmed from 16 tools to the loop's needs:

| Kept | Removed (artifacts of deleted stages) |
|---|---|
| `request_clarification` | `save_plan` |
| `request_decision` | `submit_requirements` |
| `report_blocker` | `submit_review_comments` |
| `report_env_issue` | `report_bug` |
| `report_progress` (new) | `report_tests_passed` |
| `submit_specs` | `request_criteria_clarification` |
| `submit_pr_description` | |
| `report_completion` | |
| read tools (`issue_read`, `pull_request_read`) | `web_search` (unimplemented; external research is out of V1 scope) |

`report_completion` remains the settle marker handled by the bridge, not a mapped event.

## 8. GitHub write path

ADR-0001 holds: **the worker never writes to GitHub directly.** All artifacts travel
as typed tool events; the Orchestrator publishes them through the Publisher (Spec
comment, progress labels and notes, PR from `submit_pr_description`). The single
exception remains code delivery: the worker pushes its working branch via `git`.

The worker needs no `gh` credentials in V1. Agent-direct `gh` (issue/PR reads and
writes with repo-scoped credentials) is the first planned extension.

## 9. Acceptance scenario (definition of "works")

> 1. An authorized user comments `@bot /start` on a new Issue describing a change.
> 2. The worker runs, sets the `grilling` label, and asks clarifying questions
>    (`request_clarification`) — the Run settles, status `waiting_for_human`.
> 3. The user replies `@bot /resume <answer>`; the reply text reaches the resumed
>    Run (same session). Rounds repeat until requirements are settled.
> 4. The worker sets `writing-spec`, publishes the Spec as an Issue comment.
>    (With `require_spec_approval`, it requests a decision first.)
> 5. The worker sets `implementing`, implements with TDD, runs tests, self-reviews
>    via sub-agents, commits fixes, pushes the branch.
> 6. The Orchestrator publishes the PR from `submit_pr_description`; the worker ends
>    with `report_completion`; label `delivered`.
> 7. A user review on the PR while the worker is idle wakes it; fixes go into the
>    PR via a new Run.
> 8. `@bot /stop` at any point stops the Run and cancels the Workflow.
> 9. Closing the Issue closes the Workflow without waking anything.
> 10. At every step the Issue shows a current Status label — the user is never
>     left wondering whether the system is stuck.

## 10. Out of V1 (extension path, in rough order)

1. Agent-direct `gh` for Issue/PR reads and writes (removes the Publisher
   intermediary for agent-originated artifacts).
2. GitHub Projects V2 board as a projection; board column transitions as wake-ups.
3. Parent/child Issues and ticket decomposition (`to-tickets`, `start_child_issue`,
   `waiting_for_child`) for work that spans contexts.
4. An agent orchestrator that reacts to events and decides dispatches — only after
   the deterministic supervisor has proven itself in production.
5. External research tooling (project-owned read-only web search).

## 11. Implementation checklist

1. Delete stage routing: `CommandRegistry` stage mapping, stage chaining in
   `Orchestrator.cs` (`HandleRunCompletedAsync` switch, `CreateNextTaskAsync`
   chains, `StartFixingRoundAsync`), `TaskTypes`, `user_decision` handling,
   approve/changes grammar.
2. Collapse Task: Workflow statuses, handoff state on Workflow, drop `task_id`
   from events and persistence, migrate retry logic to Workflow-level Runs.
3. Rework command grammar to `/start` / `/stop` / `/resume`; fix the trailing-
   context gap so `/resume` text reaches the Run input.
4. Trim `RunInput`: remove `PlanCommentId`; remove `ReviewHeadSha` usage.
5. Trim `tools.json` and `ToolEventAdapter` to the kept set; add `report_progress`
   → label/comment publication.
6. Create the `azh-worker` profile; write/adapt Skills (`grill-with-docs`,
   `to-spec`, `implement` + bundled references); delete PoC profiles.
7. Wire `review_added` wake rule (idle Workflows only).
8. Tests: update Orchestrator/Workflow/RunWorker tests to the new model; add the
   acceptance-scenario flow test.
9. Rewrite `docs/flows/*` and related docs to the worker model (they currently
   describe the fixed pipeline).
