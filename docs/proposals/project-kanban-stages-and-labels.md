# Proposal: project Kanban, Workflow stages, and tracker labels

> **Status: proposal for discussion. No implementation is included in this change.**
>
> The purpose of this document is to agree on the vocabulary and responsibilities before changing Orchestrator workflows, persistence, agent tools, provider adapters, or project-board configuration.

## Goals

- Establish a Kanban process that describes what is happening to a piece of work, rather than exposing internal execution states as board columns.
- Keep Workflow lifecycle status, semantic stage, Task status, Run status, tracker labels, and board columns as distinct concepts.
- Reuse the triage vocabulary and work decomposition model from [Matt Pocock's engineering skills](https://github.com/mattpocock/skills/tree/main/skills/engineering).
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

**Working assumption for discussion:** there should be one current next-action label at a time, so the tracker does not give conflicting instructions. Whether that rule should be strict, and when `ready-for-agent` is removed after an agent claims work, remain open decisions.

### 2.4 Wayfinder — when and how it is used

Wayfinder is an optional planning workflow for a request whose destination or route is too large or uncertain to settle in one planning session. It is not the default path for every issue, and it is not an implementation workflow.

Use the normal flow for a small, sufficiently clear request: triage/clarify it, prepare a spec if needed, split delivery work into tickets, and implement them. Use Wayfinder when there are several unresolved decisions or investigations, when answering one question may reveal new questions, and when the team cannot yet write a reliable implementation spec or task breakdown.

#### How it fits into the project flow

1. **Start with the request.** The original user request remains the entry point and is triaged normally.
2. **Choose Wayfinder only when the uncertainty is broad.** The maintainer/user deliberately invokes `/wayfinder`; it should not silently replace the normal flow for a routine issue.
3. **Agree on the destination.** The initial session establishes what "finished planning" means: for example, an agreed specification, a locked architectural decision, or a clearly defined change.
4. **Create the map and the first decision tickets.** Explore the problem breadth-first. Create tickets only for questions that can already be stated precisely; keep less-defined areas in the map's "Not yet specified" section.
5. **Resolve the decision tickets.** Work through the unblocked tickets using the workflow required by each `wayfinder:<type>` label. Record the answer on the ticket, close it, and add a short linked summary to the map. As answers reveal more precise questions, add new tickets.
6. **Hand off to delivery.** When no unresolved decisions remain between the current state and the destination, the map has served its purpose. Use the resulting decisions to create/update the spec and then create normal implementation tickets (for example, through `/to-spec` and `/to-tickets`). Implementation belongs to the delivery workflow, not to the Wayfinder decision tickets.

#### What is a map and what are its child tickets?

The map is one ordinary issue on the issue tracker, labelled `wayfinder:map`. It is the parent/index for that planning effort.

Each child ticket is also an ordinary issue with its own issue number, title, description, labels, assignee, comments, and open/closed state. The tracker stores a native parent-child relationship between the map issue and the child issue. The child is not a checklist item embedded in the map description, not an Orchestrator Task, and not a separate repository/project.

For the initial GitHub implementation proposed here, both the map and its child issues would normally be created in the `ai-worker-01` repository and connected using GitHub Issues **Sub-issues**. GitHub also permits adding an existing issue from another repository as a sub-issue, but cross-repository maps are not required for this proposal. Each child may additionally have native blocking relationships with other child issues.

For example, one planning effort might look like this:

```text
Issue: "Introduce a provider-neutral work tracker"
Label: wayfinder:map
|
+-- Issue: "Which tracker capabilities must the abstraction cover?"
|   Label: wayfinder:grilling
|
+-- Issue: "Compare GitHub and GitLab issue/dependency APIs"
|   Label: wayfinder:research
|
+-- Issue: "Validate the proposed provider contract against both APIs"
|   Label: wayfinder:prototype
|   Blocked by: the research and capability decisions
|
+-- Issue: "Create test projects and grant API access"
    Label: wayfinder:task
    Blocks: the API validation ticket
```

These child issues resolve decisions or prerequisites. They do **not** mean "implement provider support", "add an endpoint", or "write the adapter". Those are delivery tickets created after the Wayfinder route is clear.

#### Wayfinder ticket types

A Wayfinder child ticket must have exactly one `wayfinder:<type>` label. These labels are workflow gates: they determine how the ticket must be handled.

| Label | Mode | Required way of working |
|---|---|---|
| `wayfinder:research` | AFK | Delegate to a fresh-context research subagent to investigate documentation, external APIs, or local knowledge sources. Record conclusions and sources so the decision can be made from evidence. |
| `wayfinder:prototype` | HITL | Build a cheap, concrete, throwaway artifact (for example, a rough UI, outline, or logic stub) for the human to react to. Link the artifact; a prose description alone is not a prototype. |
| `wayfinder:grilling` | HITL | Resolve the question through conversation with the human, asking focused questions and waiting for their answers. The agent must not provide the human's decision on their behalf. |
| `wayfinder:task` | HITL or AFK | Complete prerequisite work that blocks a decision but does not itself decide, research, or prototype anything (for example, provision access or move data so its shape can be inspected). The agent does it where possible; otherwise it gives the human a precise checklist. |

HITL means human in the loop: the ticket is only resolved after the human has participated in the decision or reacted to the artifact. AFK means the agent can complete the work independently. Research tickets are the exception to the usual one-ticket-per-session rule and may be delegated to fresh-context subagents in parallel.

The map itself records the destination, context/notes, decisions already made with links to their tickets, work in scope that is not yet specific enough to ticket, and work explicitly ruled out of scope. It is an index, not a second place where the decision details are duplicated.

A Wayfinder map and its child tickets use only their `wayfinder:*` labels, not ordinary triage/handoff labels such as `needs-info` or `ready-for-agent`. They are planning/decision artifacts with their own claim, blocking, and resolution rules.

#### How Wayfinder appears in the Project Board

**Proposal:** keep Wayfinder items in the same GitHub Project, but display them in a separate planning view filtered by `wayfinder:*` labels. Exclude them from the normal delivery Kanban view. This keeps the decision map visible without mixing temporary decision tickets with implementation cards. The delivery tickets created after Wayfinder remain in the normal six-column Kanban.

### 2.5 Labels we should not add by default

The proposal does not add:

- `in-progress`, `in-review`, `testing`, or `done` labels — the board already represents progress.
- `waiting-for-human` — use a specific wait reason, such as `needs-info` or the proposed `needs-approval`.
- `blocked` — use native parent/child and blocking relationships where supported. The relationship explains what blocks the work.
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

Keep the six Task statuses:

| Status | Meaning |
|---|---|
| `queued` | Task is waiting for a Run |
| `processing` | A Run is executing |
| `waiting_for_human` | Task is waiting for a human response/decision |
| `succeeded` | Task completed successfully |
| `failed` | Task failed |
| `cancelled` | Task was cancelled |

`waiting_for_human` is an execution/control-plane status. It does not automatically move the Workflow to a separate stage or column. The tracker label should explain the reason when that reason is relevant to the user.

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

The Matt Pocock skills use several related but distinct tracker artifacts and workflows:

- The original request captures the user's problem and discussion and enters normal triage.
- `/wayfinder` is an optional planning workflow for a large or uncertain effort. It creates a parent map issue and child decision issues; these clarify the route to a destination but do not implement it.
- `/to-spec` can publish a durable specification once the intended outcome is understood.
- `/to-tickets` can split that specification into child issues representing complete, independently verifiable vertical slices.
- Blocking relationships form a delivery task graph. A ticket is available when all of its blockers are complete.
- `/implement-spec` works the ready frontier of that delivery graph; these implementation tickets are not Wayfinder decision tickets.

| Artifact | What it represents | Typical label / relationship |
|---|---|---|
| Original request | The user's initial problem or desired outcome | Ordinary category and current next-action labels |
| Wayfinder map | Shared index of the destination, decisions, and remaining uncertainty | Parent GitHub Issue labelled `wayfinder:map` |
| Wayfinder decision ticket | One research, prototype, human decision, or prerequisite needed to clarify the route | Child GitHub Issue with exactly one `wayfinder:<type>` label |
| Specification | Agreed description of the intended result | Published by `/to-spec`, when useful |
| Delivery ticket | A vertical slice of implementation with explicit acceptance criteria and blockers | Ordinary tracker issue with normal category/next-action labels |
| Orchestrator Task | A unit of work scheduled and tracked by the control plane | Internal Task status |
| Run | One execution attempt for an Orchestrator Task | Internal Run status |

A Wayfinder child issue and a `/to-tickets` delivery issue are both GitHub Issues, but they serve different purposes. A Wayfinder issue asks or investigates **what must be decided before the destination is clear**. A delivery issue describes **a slice of work to build after the destination is clear**. They should not be mixed into one execution queue.

**Board proposal:** delivery issues appear in the normal six-column Kanban. Wayfinder map/decision issues appear in a separate planning view in the same GitHub Project, filtered by `wayfinder:*` labels. They remain linked to one another through parent/sub-issue and blocking relationships.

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

## 7. Decisions required before implementation

This PR intentionally asks for agreement instead of implementing the model. The following decisions should be settled first:

1. **Kanban columns:** Are `Backlog → Clarifying → Todo → Active → Verifying → Done` and the meanings in Section 1 correct?
2. **Stage vs terminal status:** Should WorkflowStage contain only `backlog`, `clarifying`, `todo`, `active`, `verifying`, with Workflow `closed` projecting to Done? Or should `done` also be stored as an explicit stage?
3. **Next-action labels:** Are the boundaries between `needs-info`, `needs-approval`, `ready-for-human`, and `ready-for-agent` correct? Should there be exactly one current next-action label at a time?
4. **Triage labels:** Keep Matt Pocock's exact five state labels and the two category labels `bug` / `enhancement`?
5. **Claimed work:** Should `ready-for-agent` remain on an issue after it moves from Todo to Active, or should it be removed when claimed?
6. **Delivery board granularity:** For ordinary delivery work, show the original request/spec together with child implementation tickets, or show only the implementation tickets?
7. **Done policy:** Does Done require acceptance criteria satisfied and the PR/MR merged (where applicable), or is successful verification sufficient even before merge?
8. **Cancelled and wontfix:** Keep both out of the active six-column board, with `wontfix` remaining a tracker disposition and `cancelled` remaining a Workflow lifecycle status?

9. **Wayfinder adoption:** Use Wayfinder only for efforts whose destination or decision path is too large/uncertain for one planning session, rather than forcing every request through a map?
10. **Wayfinder board visibility:** Is a separate Wayfinder planning view inside the same GitHub Project the right approach, with Wayfinder items excluded from the delivery Kanban view?

## References

- [Matt Pocock — Triage skill](https://github.com/mattpocock/skills/blob/main/skills/engineering/triage/SKILL.md)
- [Matt Pocock — Agent Brief conventions](https://github.com/mattpocock/skills/blob/main/skills/engineering/triage/AGENT-BRIEF.md)
- [Matt Pocock — To Tickets](https://github.com/mattpocock/skills/blob/main/skills/engineering/to-tickets/SKILL.md)
- [Matt Pocock — To Spec](https://github.com/mattpocock/skills/blob/main/skills/engineering/to-spec/SKILL.md)
- [Matt Pocock — Implement Spec](https://github.com/mattpocock/skills/blob/main/skills/engineering/implement-spec/SKILL.md)
- [Matt Pocock — Wayfinder](https://github.com/mattpocock/skills/blob/main/skills/engineering/wayfinder/SKILL.md)
- [Matt Pocock — GitHub tracker mapping](https://github.com/mattpocock/skills/blob/main/skills/engineering/setup-matt-pocock-skills/issue-tracker-github.md)
- [Matt Pocock — Triage label mapping](https://github.com/mattpocock/skills/blob/main/skills/engineering/setup-matt-pocock-skills/triage-labels.md)
