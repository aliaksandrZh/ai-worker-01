# One worker agent per Issue; project-tracking machinery dropped from V1

The original proposal (`docs/proposals/`, git history) layered GitHub Projects V2
board automation, parent/child Issue decomposition (`to-tickets`, `start_child_issue`,
`waiting_for_child`), the Task entity, and five per-stage agent profiles on top of a
fixed Plan→Develop→Review→Test pipeline. We dropped all of it for V1 and replaced the
pipeline with a single autonomous **azh-worker** profile per GitHub Issue: one
Workflow per Issue, at most one active Run, the worker decides every next step from
its skills, and the Orchestrator remains a deterministic execution supervisor
(admission, permissions, one active Run, retries, timeouts, cancellation). Wake-ups
are only the three user commands (`/start`, `/stop`, `/resume`); issue edits, closure,
and PR pushes never wake the worker, and `review_added` wakes it only when no Run is
active. Progress is visible through fixed status labels published from the worker's
`report_progress` calls.

Considered options:

- **Keep the fixed pipeline with per-stage agents** — rejected: it encodes the
  development lifecycle twice (agent instructions and Orchestrator transition logic)
  and is exactly what the worker model removes. The pipeline works today, but every
  new step requires C# transition changes.
- **Keep the Task entity** — rejected: Task existed to carry "one flow stage"
  (clarification = task 1, implementation = task 2, …). With stages gone the unit of
  work is the Workflow itself; `waiting_for_human` moves to the Workflow status,
  retries become new Runs, and `task_id` leaves the event correlation.
- **Deterministic spec-approval gate in the Orchestrator** — rejected: a hard gate
  re-encodes stage boundaries in the control plane. It is a profile setting the
  worker interprets itself.
- **Keep board/child-issue machinery dormant** — rejected: board automation is
  unwired scaffold and child-issue dispatch is zero code; keeping them as dead
  surface invites accidental growth instead of a clean extension later.

Consequences: no human-facing board in V1 (status labels on the Issue replace it);
no ticket decomposition, so a Workflow spans one Issue end to end; the five PoC
profiles and the stage-routing code (`CommandRegistry`, stage chaining in
`Orchestrator.cs`) are deleted; the worker never writes to GitHub directly (ADR-0001
still holds) — the extension path is to add Projects V2, parent/child Issues, and
agent-direct `gh` as later increments.
