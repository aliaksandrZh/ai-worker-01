# Project control: workflow, boards, labels

This document describes the intended human-facing control surface for a project. The board is an optional projection of the Orchestrator's Workflow state; it is not the system of record for execution state.

## What a card represents

One board card represents one root work item and its Workflow. A Workflow may contain multiple sequential Tasks and multiple Runs (retries or resumed executions). Do not create a new board card for every Task or Run.

- **Work item** — the user request tracked in GitHub Issues today; GitLab Issues is a planned adapter.
- **Workflow** — the control-plane aggregate for that root work item.
- **Task** — a stage of work, such as triage, plan, implementation, review, or testing.
- **Run** — one agent execution attempt for a Task.
- **Change request** — the resulting GitHub Pull Request today; GitLab Merge Request is the planned equivalent.
- **Project board** — an optional view and human control surface over work items.

PostgreSQL owns Workflow/Task/Run state and event history. The configured tracker owns work-item content, comments, labels, and change-request discussion. The configured board stores only its own card/column representation.

## Recommended board

Use one Status column with the following values. The first six match the current `deploy/config/projects.json` setup; `Waiting` and `Done` are the proposed additions needed to make human waiting and successful completion visible.

| Column | Meaning | Entry / transition |
|---|---|---|
| `Backlog` | Accepted request, no active agent stage | Initial state |
| `Clarifying` | Requirements/planning work is in progress | Human moves `Backlog → Clarifying`; current `auto_plan` trigger |
| `Ready` | Plan is available and approved; implementation may start | Human moves `Clarifying → Ready`; current `auto_code` trigger also requires `AI:Code` and a successful plan |
| `In progress` | Coder is implementing or applying review fixes | Set by the processing projection; current `auto_fix` trigger is `In review → In progress` and requires `AI:Code` |
| `In review` | A pull/merge request is ready for review | Current `auto_review` trigger is `In progress → In review` and requires `AI:Review` |
| `Testing` | Review passed and the Testing Agent is verifying acceptance criteria | Set by the Orchestrator's testing-stage projection |
| `Waiting` | Workflow is parked for a human answer, approval, decision, or environment repair | Proposed projection of `waiting_for_human` |
| `Done` | Workflow completed successfully | Proposed projection of terminal successful completion |

Column labels are exact-case configuration values. The board adapter resolves logical keys such as `in_progress` and `waiting_for_human` to the provider's native representation. For GitHub Projects V2 that is a single-select field option; for a GitLab issue board it may be a label/list convention. Do not put field IDs, option IDs, or board-specific labels in Orchestrator code.

A failed Run is not automatically a failed Workflow. Retries and recovery remain Orchestrator decisions. A permanent failure or exhausted review loop should remain visible through the existing failure notification/marker and require a human decision; do not move a card to `Done`. A separate `Failed` column is not part of the initial board contract.

## Current GitHub triggers

The current project configuration (Projects V2 board `aliaksandrZh/7`) defines:

| Trigger | From | To | Admission condition |
|---|---|---|---|
| `auto_plan` | `Backlog` | `Clarifying` | A valid board transition on an open root item |
| `auto_code` | `Clarifying` | `Ready` | Requires `AI:Code` and a successful plan artifact |
| `auto_fix` | `In review` | `In progress` | Requires `AI:Code`; continues the existing PR branch |
| `auto_review` | `In progress` | `In review` | Requires `AI:Review`; targets the linked open PR |

The trigger is an input to admission, not a direct state mutation. The Orchestrator validates Workflow/Task state, capacity, required artifacts, labels, author permission where applicable, and profile availability before scheduling a Run. A board move must never bypass those checks.

The current Orchestrator-controlled status projections are:

| Workflow/Task condition | Current column |
|---|---|
| A Run is handed off / processing | `In progress` |
| An implementation Task succeeds and its PR is published | `In review` |
| A review Task succeeds and testing is next | `Testing` |

The `Waiting` and `Done` transitions are not yet configured or implemented. The local PAT-enabled setup step must verify the actual board fields/options before adding them.

## Labels

### Triage labels

These describe the request's triage disposition, not execution progress:

| Label | Meaning |
|---|---|
| `needs-triage` | Maintainer evaluation is required |
| `needs-info` | Reporter input is required |
| `ready-for-agent` | Requirements are clear enough for unattended work |
| `ready-for-human` | Human implementation or decision is required |
| `wontfix` | Request will not be actioned |

The current Triage Agent does not apply labels. The labels are a vocabulary contract for maintainers and future triage automation. A label alone does not schedule an agent Run.

### AI-scope labels

These are separate, exact-case, read-only automation gates:

| Label | Use |
|---|---|
| `AI:Plan` | Planning scope |
| `AI:Code` | Implementation and automatic fix rounds |
| `AI:Review` | Review scope |
| `AI:Test` | Testing scope |

The Publisher must not add, remove, or rewrite labels. Current AI-scope labels are human-managed triggers. Provider-specific label storage remains inside the tracker adapter.

Do not introduce a second type/priority label taxonomy as part of this setup. Add one only with a separately agreed use case and a consumer that acts on it.

## Event-driven board projection

The Run Worker reports execution facts. The Orchestrator consumes those facts, applies its state machines and policies, and emits provider-neutral Workflow-stage events. The Project Board Projector listens to those normalized events and emits a board publication request. The Publisher performs the provider mutation.

```text
Run Worker
  └─ run_processing / run_completed / run_failed
       └─ Event Log
            └─ Orchestrator
                 ├─ update Workflow / Task / Run state
                 └─ workflow_stage_changed
                      └─ Event Log
                           └─ Project Board Projector
                                └─ publish_board_move
                                     └─ Publisher
                                          └─ Work Tracking provider
                                               └─ Project Board provider
```

The board projector must not subscribe directly to raw Run Worker events. A Run can fail and retry, finish without a required completion signal, or park the Workflow for a user decision. Only the Orchestrator knows the accepted Workflow transition.

### Projection rules

- Project the root Workflow state, not an individual Run status.
- Treat board configuration as optional. Without a configured board, do not emit board move requests and do not block the Workflow.
- Map normalized Workflow stages to logical column keys in configuration. Provider adapters resolve logical keys to native columns/options/labels.
- Preserve per-work-item order. A newer stage must not be overwritten by a delayed retry of an older board move.
- Use a deterministic idempotency key derived from the root WorkItem reference and source transition/event ID.
- Record the source event ID, board reference, target logical column, publication result, and provider error in audit/Publisher markers.
- If the work item is not on the configured board, follow an explicit configured policy (ignore with audit record or fail for operator attention); do not silently create a card.
- If a configured column is missing, dead-letter the publication and notify the operator. Do not guess a similarly named column.
- A board API outage must not roll back an already accepted Workflow state transition. The publication retries independently through the Event Log.

## Local setup still required

The GitHub Projects V2 board must be inspected with a real, appropriately scoped PAT before the following can be done:

1. Verify the configured board, its Status field and exact options.
2. Add `Waiting` and `Done` options only after confirming the proposed vocabulary.
3. Verify current trigger values and required AI-scope labels.
4. Confirm the GitHub App/PAT has the read/write access required by the configured board.
5. Exercise a real card move and a human-triggered column transition.

These are deliberately not claimed as completed by the planning/interface PR.
