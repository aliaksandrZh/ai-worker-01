# Proposal: project Kanban, Workflow stages, and tracker labels

> **Status: proposal for discussion. No implementation is included in this change.**
>
> The purpose of this document is to agree on the vocabulary and responsibilities before changing Orchestrator workflows, persistence, agent tools, provider adapters, or project-board configuration.

## Goals

- Establish a Kanban process that describes what is happening to a piece of work, rather than exposing internal execution states as board columns.
- Keep Workflow lifecycle status, semantic stage, Task status, Run status, tracker labels, and board columns as distinct concepts.
- Reuse the relevant triage vocabulary from [Matt Pocock's engineering skills](https://github.com/mattpocock/skills/tree/main/skills/engineering).
- Keep the process independent of GitHub. GitHub Issues/Projects V2 is the first provider; GitLab Issues/Issue Boards should be able to represent the same concepts later.
- Agree on names and meanings before adapting existing workflows to this model.

## 1. Proposed Kanban board

The proposed board has six columns:

`Backlog → Clarifying → Todo → Active → Verifying → Done`

| Column | Meaning | What normally happens here |
|---|---|---|
| **Backlog** | A new request has arrived but has not been evaluated yet | Intake, initial sorting, deciding whether the request belongs in this project |
| **Clarifying** | The request is being understood and shaped | Triage, grilling, asking questions, validating assumptions, preparing an Agent Brief or implementation spec |
| **Todo** | The work is sufficiently defined and can be picked up | Approved/accepted scope, spec available where needed, tickets decomposed where needed, dependencies visible |
| **Active** | Someone or an agent is currently doing the work | Implementation, research/prototyping needed for execution, fixing review findings |
| **Verifying** | The proposed result is being checked before it is accepted | Code review, testing, checking acceptance criteria, user acceptance where required |
| **Done** | The agreed work has been accepted and completed | Required review and verification passed; change is integrated where applicable; work item can be closed |

### Expected movement

The normal path is:

```text
Backlog
   ↓
Clarifying
   ↓
Todo
   ↓
Active
   ↓
Verifying
   ↓
Done
```

This is not intended to be a rigid one-way state machine. Examples of valid backward movement:

- `Clarifying → Backlog`: the request is deferred or returned to the general intake queue.
- `Todo → Clarifying`: a material gap or unresolved requirement is discovered before work starts.
- `Active → Clarifying`: implementation exposes a product/requirements decision that changes the agreed scope.
- `Verifying → Active`: review or testing finds changes that need implementation.
- `Verifying → Clarifying`: acceptance criteria or expected behavior are found to be ambiguous.

A Run retry does not by itself move a card. Board movement represents a meaningful change in the work, not every execution attempt.

## 2. Labels: purpose and proposed vocabulary

A label should answer a question that the board column does not answer. In particular, labels should not duplicate `active`, `verifying`, or other progress columns.

The proposed labels are split into independent namespaces/dimensions.

### 2.1 Category — what kind of request is this?

Inspired by Matt Pocock's triage skill:

| Label | Meaning |
|---|---|
| `bug` | Existing behavior is broken |
| `enhancement` | New functionality or an improvement |

For a normal triaged request, use exactly one category label. This is classification, not progress.

### 2.2 Intake and terminal triage — should this request be handled at all?

These two labels describe intake/final triage, not the current Kanban stage:

| Label | Meaning |
|---|---|
| `needs-triage` | A new request (or a request returned for re-evaluation) needs a maintainer's triage decision |
| `wontfix` | The request has been rejected and will not be actioned |

`needs-triage` is normally relevant at intake. It can appear again if a request is explicitly sent back for re-evaluation, but it is not the label to use every time an agent encounters a question while working.

`wontfix` is a terminal rejection decision. It means the request is not going to be delivered; it must not be confused with successful completion or the board's Done column.

### 2.3 Next-action / handoff labels — what response or actor is required now?

These labels describe the current blocker or who should take the next action. They are **independent of Kanban stage** and can become relevant at any point in the work: Clarifying, Active, or Verifying. The same issue can move between these labels as the agent discovers information gaps, gets answers, prepares a proposal, or hands work to a person.

| Label | Meaning | Use it when |
|---|---|---|
| `needs-info` | Required facts or requirements are missing | The agent cannot make a sound next step because it needs an answer or information from the requester/domain owner |
| `needs-approval` | A concrete proposal or result is ready, but an authorized person must explicitly approve it | The information is already available; what is missing is consent/sign-off |
| `ready-for-human` | The next substantive work step must be performed or owned by a person | The work is sufficiently understood, but it requires human implementation, manual testing, external access, or judgment that is not merely approval |
| `ready-for-agent` | The next substantive work step can be performed autonomously by an agent | Required context is available and no human action is currently blocking the agent |

The critical boundaries are:

- **`needs-info` vs `needs-approval`:** information is missing versus a decision/permission is missing. Do not ask for approval when the agent has not yet gathered enough facts to present a meaningful proposal.
- **`needs-approval` vs `ready-for-human`:** approval is a bounded authorization step on a prepared proposal/result; `ready-for-human` is a handoff of the actual work or responsibility to a person.
- **`ready-for-human` vs `needs-info`:** use `ready-for-human` when the work is understood and a person must do the next step; use `needs-info` when the person is being asked to supply missing facts so the work can be understood or continued.
- **`ready-for-agent` is not a board stage:** it identifies the next executor, not whether the issue is in Todo or Active.

Examples of the same Kanban stage with different labels:

| Kanban stage | Label | Example |
|---|---|---|
| Clarifying | `needs-info` | The initial requirements discussion needs an answer from the requester |
| Active | `needs-info` | During implementation, the agent discovers an undocumented business rule |
| Active | `needs-approval` | The agent has prepared an architectural change and needs approval before applying it |
| Active | `ready-for-human` | A manual action or a privileged operation must be performed by a person |
| Verifying | `needs-info` | The acceptance criteria do not specify the expected behavior of an edge case |
| Verifying | `needs-approval` | Tests passed and the responsible person must accept the result |
| Verifying | `ready-for-human` | A human must perform a physical/manual acceptance test |
| Clarifying or Active | `ready-for-agent` | The required answer/decision has been received and the agent can continue |

There is therefore no fixed mapping such as `needs-info → Clarifying` or `ready-for-agent → Todo`. The board says where the work is; the label says what response or handoff is needed now. A waiting label does not automatically move the card to another column.

The original Matt Pocock triage skill defines `needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, and `wontfix` as triage state roles. This proposal reuses those names but broadens `needs-info`, `ready-for-agent`, and `ready-for-human` into workflow-wide handoff signals so an agent can raise them after implementation or during verification, not only during initial triage. `needs-approval` is an additional project-specific label, not a canonical Matt Pocock label.

**Rule:** an issue may have at most one current next-action label at a time. These four labels are mutually exclusive. When the required action or responsible actor changes, replace the current next-action label with the new one; do not keep multiple next-action labels simultaneously. This constraint applies only to next-action labels and does not restrict category or triage labels.

`ready-for-agent` is proposed as a one-shot handoff signal, not a persistent progress label. Once the Orchestrator accepts the request and commits the corresponding Task/Run scheduling, the label is removed through the Publisher. It is not kept while the agent is actively working. Other next-action labels remain while their corresponding human response, approval, or action is pending; no next-action label is needed merely to indicate that an agent is currently processing a Task.

### 2.4 Labels we should not add by default

The proposal does not add:

- `in-progress`, `in-review`, `testing`, or `done` labels — the board already represents progress.
- `waiting-for-human` — use a specific wait reason, such as `needs-info` or the proposed `needs-approval`.
- `blocked` — use native dependency relationships where supported. The relationship explains what blocks the work.
- Separate labels for each agent/Run profile — those are execution details, not work classification.

Additional labels such as priority, component, or team should be agreed separately and only when there is a concrete use for them.

## 3. Keep the six state concepts separate

The board column is a human-facing projection. It is not a replacement for the control-plane state model.

### 3.1 Workflow lifecycle status

Keep the three lifecycle statuses as defined in the current domain:

| Status | Meaning |
|---|---|
| `active` | Workflow is open and work is ongoing |
| `cancelled` | Workflow was cancelled |
| `closed` | Workflow completed successfully |

`closed` means successful completion; it does not mean merely that one Task or Run finished.

### 3.2 Workflow stage

Introduce a semantic stage to explain where the overall work is in the Kanban process. The proposed values are:

| WorkflowStage | Board column | Meaning |
|---|---|---|
| `backlog` | Backlog | Not yet evaluated |
| `clarifying` | Clarifying | Understanding, triage, or specification is being worked on |
| `todo` | Todo | Ready to be picked up |
| `active` | Active | Work is being performed |
| `verifying` | Verifying | Result is being checked and accepted |

The proposal does **not** add `done` as a WorkflowStage initially. Successful completion is already represented by Workflow status `closed`, which projects to the board's Done column. This avoids representing the same terminal fact twice.

Likewise, Workflow status `cancelled` is not a Kanban stage. Cancelled work should leave the active board or appear in a separate closed/cancelled view; it should not be shown as Done.

The Orchestrator would own semantic stage changes. Agent flows and current Task types would later be adapted to this lifecycle; they must not define the lifecycle.

### 3.3 Task status

Keep the six Task statuses, with `paused` representing a suspended Task independently of why it is paused:

| Status | Meaning |
|---|---|
| `queued` | Task is waiting for a Run |
| `processing` | A Run is executing |
| `paused` | Task execution is suspended and cannot currently proceed |
| `succeeded` | Task completed successfully |
| `failed` | Task failed |
| `cancelled` | Task was cancelled |

The pause reason is stored separately from Task status in a nullable `PauseReason` field on the Task. For now, the only supported value is `waiting_for_human`, meaning that a human response or action is required. The field is `NULL` whenever the Task is not paused.

Task status answers **what is happening to the Task?**; `PauseReason` answers **why is it paused?**. A pause reason does not automatically move the Workflow to a different Kanban stage or column. Tracker labels may expose the required response or handoff to users, but they remain separate from the internal `PauseReason`. No other pause reasons are introduced in this proposal.

### 3.4 Run status

Keep the five Run statuses:

| Status | Meaning |
|---|---|
| `scheduled` | Orchestrator scheduled the Run |
| `processing` | Run Worker claimed it; the agent is working |
| `succeeded` | Run completed with `report_completion` |
| `failed` | Run ended without `report_completion`, crashed, or hit watchdog timeout |
| `cancelled` | Run was stopped after `run_stop_requested` |

A Run is one attempt for a Task. A failed Run may be retried while the Task and Workflow remain active. Run status must never be copied directly to a board column.

## 4. How board columns and labels work together

The board answers **where is this work in the process?** Labels answer **what kind of request is it, whether it has been triaged, or what response/handoff is required now?**

The following combinations are examples, not fixed mappings:

| Board column | Labels | Interpretation |
|---|---|---|
| Backlog | `bug`, `needs-triage` | New bug report waiting for initial evaluation |
| Clarifying | `enhancement`, `needs-info` | Requester needs to clarify a requirement |
| Active | `enhancement`, `needs-info` | Agent discovered a missing business rule while implementing |
| Active | `enhancement`, `needs-approval` | Agent prepared a proposal and is waiting for explicit approval |
| Active | `enhancement`, `ready-for-human` | Next work step requires a human action or manual operation |
| Verifying | `enhancement`, `needs-info` | Acceptance criteria are incomplete for an edge case |
| Verifying | `enhancement`, `needs-approval` | Verification passed and a person must accept the result |
| Verifying | `enhancement`, `ready-for-human` | Human acceptance testing is required |
| Clarifying or Active | `enhancement`, `ready-for-agent` | Required input/decision is available and the agent can take the next step |
| Done | `enhancement` | Workflow is successfully closed; normally the tracker item is also closed |
| Closed/archived | `enhancement`, `wontfix` | Request was rejected, not delivered |

There is no rule that maps a handoff label to one specific board column. A human wait or handoff does not automatically imply a new Kanban column. The card stays at the stage that describes the work, while the next-action label gives the reason the agent is paused or who must act next.

## 5. Work-item decomposition and the board

The initial workflow should stay deliberately simple:

- The original request captures the user's problem and enters normal triage.
- Clarification and planning produce an agreed scope/specification.
- When the work needs to be split, create delivery issues representing complete, independently verifiable vertical slices.
- Blocking relationships form a delivery task graph. A ticket is available when all of its blockers are complete.
- The implementation workflow works on ready tickets; each ticket has explicit acceptance criteria.

| Artifact | What it represents | Typical relationship |
|---|---|---|
| Original request | The user's initial problem or desired outcome | Ordinary tracker issue with category and next-action labels |
| Specification | Agreed description of the intended result | Linked to the original request and delivery issues |
| Delivery ticket | A vertical slice of implementation with explicit acceptance criteria and blockers | Ordinary tracker issue with normal category/next-action labels |
| Orchestrator Task | A unit of work scheduled and tracked by the control plane | Internal Task status |
| Run | One execution attempt for an Orchestrator Task | Internal Run status |

The original request/specification and delivery issues are all ordinary work items, but they serve different purposes. The original request captures the overall outcome; delivery issues describe independently verifiable pieces of work. They should not be confused with Orchestrator Tasks or Runs, which are internal execution records.

**Board proposal:** the delivery issues appear in the normal six-column Kanban. Whether the original request/specification should also appear as a card remains an open question.

## 6. Provider independence

The workflow vocabulary above is provider-neutral.

| Concern | GitHub mapping | Future GitLab mapping |
|---|---|---|
| Work Tracker | Issues / Pull Requests | Issues / Merge Requests |
| Project Board | Projects V2 | Issue Boards |
| Triage/category labels | Issue labels | Issue labels |
| Blocking/decomposition | Sub-issues and issue dependencies where available | Parent/child and blocking links where available; capability differences must be surfaced |
| Board columns | Single-select field options | Label/list-based board semantics |

Provider-specific fields, option IDs, labels used to emulate columns, and native relationship IDs belong inside provider adapters. They must not become WorkflowStage or Orchestrator concepts.

## 7. Declarative workflow configuration

The trigger-to-Flow mapping and the transitions between Flows should be configuration, not a collection of hard-coded command switches and event-specific routing branches.

The proposal is to use a provider-neutral JSON file such as `deploy/config/workflows.json`. It describes:

- **Flows:** stable Flow names mapped to existing Task Types.
- **Triggers:** external input conditions such as a tracker label being added or a slash command being issued.
- **Transitions:** internal Orchestrator events that lead to the next Flow or another action.
- **Guards:** checks against Workflow, Task, and Run state that determine whether a matched rule is currently actionable.
- **Actions:** a fixed set of operations that the Orchestrator knows how to execute.

For example, the configuration could look like this:

```json
{
  "flows": {
    "triage": { "task_type": "triage" },
    "to-spec": { "task_type": "to_spec" },
    "plan": { "task_type": "plan" },
    "development": { "task_type": "implement" },
    "review": { "task_type": "review" },
    "testing": { "task_type": "test_design" }
  },
  "triggers": [
    {
      "on": { "type": "label_added", "label": "needs-triage" },
      "when": { "workflow": "missing_or_not_active" },
      "actions": [
        {
          "type": "start_flow",
          "flow": "triage",
          "set_workflow_stage": "clarifying"
        }
      ]
    },
    {
      "on": { "type": "command", "name": "triage" },
      "actions": [
        {
          "type": "start_flow",
          "flow": "triage",
          "set_workflow_stage": "clarifying"
        }
      ]
    },
    {
      "on": { "type": "command", "name": "plan" },
      "actions": [
        {
          "type": "start_flow",
          "flow": "plan"
        }
      ]
    },
    {
      "on": { "type": "command", "name": "code" },
      "when": {
        "workflow": "active",
        "task_slot": "free",
        "plan": "approved"
      },
      "actions": [
        {
          "type": "start_flow",
          "flow": "development",
          "set_workflow_stage": "active"
        }
      ]
    },
    {
      "on": { "type": "label_added", "label": "ready-for-agent" },
      "when": { "task": "waiting_for_human" },
      "actions": [
        { "type": "resume_waiting_task" },
        {
          "type": "remove_label",
          "label": "ready-for-agent",
          "after": "admission"
        }
      ]
    },
    {
      "on": { "type": "command", "name": "resume" },
      "actions": [
        { "type": "resume_waiting_task" }
      ]
    }
  ],
  "transitions": [
    {
      "on": { "event": "pr_published", "task_type": "implement" },
      "actions": [
        { "type": "set_workflow_stage", "stage": "verifying" },
        { "type": "start_flow", "flow": "review" }
      ]
    },
    {
      "on": { "event": "run_completed", "task_type": "review" },
      "branches": [
        {
          "when": {
            "same_run_has_event": "review_comments_submitted"
          },
          "actions": [
            {
              "type": "start_fixing_task",
              "set_workflow_stage": "active"
            }
          ]
        },
        {
          "otherwise": [
            {
              "type": "start_flow",
              "flow": "testing",
              "set_workflow_stage": "verifying"
            }
          ]
        }
      ]
    }
  ]
}
```

This is an illustrative configuration contract, not a final schema. It demonstrates that:

- `needs-triage → triage` and `/triage → triage` are two triggers that can start the same Flow.
- Commands such as `/plan` and `/code` map to named Flows in configuration rather than being mapped to Task Types in a hard-coded command registry.
- `ready-for-agent` does not select a Flow. It asks the Orchestrator to resume the Task already waiting for a human response. The label is removed only after the Orchestrator has accepted and committed that handoff.
- Internal events such as `pr_published` and `run_completed` define the transitions between Flows. Conditions can inspect the related Task/Run and correlated events, such as whether the completed Review Run submitted review comments.

### Configuration boundaries

| Configuration | Responsibility |
|---|---|
| `workflows.json` | Flow definitions, command/label triggers, transition rules, guards, and Orchestrator actions |
| `routing.json` | Existing `task_type → agent profile` routing; remains separate from the workflow graph |
| `projects.json` or the Project Board provider configuration | Mapping canonical Workflow stages to provider-specific board fields/options |
| Provider adapter configuration | Provider-specific project IDs, field IDs, option IDs, and label representation |

The Orchestrator evaluates the provider-neutral rules. It does not interpret GitHub-specific label IDs or Projects V2 field IDs. The Work Tracker adapter turns tracker activity into normalized trigger events; the Project Board adapter applies stage changes to the configured board.

### Fixed action vocabulary

The JSON must not call arbitrary C# methods or contain executable code. The Orchestrator exposes a finite, validated action vocabulary, for example:

| Action | Responsibility |
|---|---|
| `start_flow` | Create the Task for the configured Flow and schedule its Run, subject to Workflow/Task admission rules |
| `resume_waiting_task` | Resume the Workflow's existing Task in `waiting_for_human` and schedule its next Run |
| `start_fixing_task` | Start an implementation Task for review findings or reported bugs, preserving the existing delivery/PR relationship |
| `set_workflow_stage` | Update the semantic Workflow stage and publish the corresponding board move |
| `set_next_action_label` / `remove_label` | Request the corresponding tracker-label change through the Publisher |
| `close_workflow` / `cancel_workflow` | Apply the corresponding Workflow lifecycle transition and stop related work when required |

Guards and actions are implemented once and then composed through configuration. Configuration validation should reject unknown Flow names, Task Types, event types, conditions, actions, and invalid combinations at startup. Rule evaluation and action ordering must be deterministic.

### What changes without code, and what does not

After the generic rule evaluator and its supported event/condition/action vocabulary exist, changing a command-to-Flow mapping, changing which existing event starts a Flow, or changing the order of supported transitions should require only a configuration change.

A genuinely new capability still requires code once: for example, a new kind of external event, a new condition operator, a new Orchestrator action, or a new provider operation. The goal is to avoid code changes for workflow composition, not to make arbitrary new behavior executable from JSON.

Two provider capabilities are prerequisites for the label-based examples above:

- The Work Tracker integration must emit a distinct label-added/label-removed signal. The current whole-item snapshot alone does not identify which label was added, who added it, or whether the change came from a person or the Publisher. The event source and actor/permission resolution therefore need to be implemented and agreed; this proposal does not assume a webhook or a polling mechanism.
- The Publisher must support adding/removing tracker labels. The current publication vocabulary does not include label changes.

The Project Board mapping remains separate: the workflow graph selects a canonical Workflow stage, and the configured Project Board adapter maps that stage to the provider's actual column/field option.

## 8. Decisions required before implementation

This PR intentionally asks for agreement instead of implementing the model. The following decisions should be settled first:

1. **Kanban columns:** Are `Backlog → Clarifying → Todo → Active → Verifying → Done` and the meanings in Section 1 correct?
2. **Stage vs terminal status:** Should WorkflowStage contain only `backlog`, `clarifying`, `todo`, `active`, `verifying`, with Workflow `closed` projecting to Done? Or should `done` also be stored as an explicit stage?
3. **Next-action labels:** Are the boundaries between `needs-info`, `needs-approval`, `ready-for-human`, and `ready-for-agent` correct? Should there be at most one current next-action label, with no next-action label required while an agent Task is processing?
4. **Ready-for-agent lifecycle:** Is `ready-for-agent` a one-shot handoff signal that the Publisher removes after the Orchestrator successfully admits and schedules the corresponding Task/Run?
5. **Declarative workflow configuration:** Is the proposed split between `workflows.json` (Flows, triggers, transitions, guards, and supported actions), `routing.json` (Task Type to agent profile), and Project Board provider configuration correct?
6. **Label trigger source:** Which Work Tracker mechanism should provide label-added/removed events together with the actor identity and permission? The proposal deliberately does not choose between polling an activity feed and webhooks.
7. **Delivery board granularity:** For ordinary delivery work, show the original request/spec together with child implementation tickets, or show only the implementation tickets?
8. **Done policy:** Does Done require acceptance criteria satisfied and the PR/MR merged (where applicable), or is successful verification sufficient even before merge?
9. **Cancelled and wontfix:** Keep both out of the active six-column board, with `wontfix` remaining a tracker disposition and `cancelled` remaining a Workflow lifecycle status?


## References

- [Matt Pocock — Triage skill](https://github.com/mattpocock/skills/blob/main/skills/engineering/triage/SKILL.md)
- [Matt Pocock — Agent Brief conventions](https://github.com/mattpocock/skills/blob/main/skills/engineering/triage/AGENT-BRIEF.md)
- [Matt Pocock — To Tickets](https://github.com/mattpocock/skills/blob/main/skills/engineering/to-tickets/SKILL.md)
- [Matt Pocock — To Spec](https://github.com/mattpocock/skills/blob/main/skills/engineering/to-spec/SKILL.md)
- [Matt Pocock — GitHub tracker mapping](https://github.com/mattpocock/skills/blob/main/skills/engineering/setup-matt-pocock-skills/issue-tracker-github.md)
- [Matt Pocock — Triage label mapping](https://github.com/mattpocock/skills/blob/main/skills/engineering/setup-matt-pocock-skills/triage-labels.md)
