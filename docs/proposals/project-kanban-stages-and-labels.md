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

### 2.2 Triage disposition — what is the current decision about this request?

These are Matt Pocock's five canonical state roles:

| Label | Meaning | Expected board relationship |
|---|---|---|
| `needs-triage` | A maintainer still needs to evaluate the request | Usually Backlog |
| `needs-info` | The reporter/user must provide missing information before triage can continue | Usually Clarifying |
| `ready-for-agent` | The request is sufficiently specified for an unattended agent | Usually Todo |
| `ready-for-human` | The request needs human implementation or human judgment | Usually Todo |
| `wontfix` | The request has been rejected and will not be actioned | Closed/archived; not Done |

For a triaged request, the proposal is to have exactly one triage disposition at a time. A not-yet-triaged item may have no disposition label; when triage starts, it normally receives `needs-triage`.

Expected transitions follow the Matt Pocock model:

```text
Unlabelled
   ↓
needs-triage
   ├── needs-info ── reporter answers ──> needs-triage
   ├── ready-for-agent
   ├── ready-for-human
   └── wontfix ── explanation ──> closed
```

A maintainer may override the path. Conflicting disposition labels should be treated as inconsistent data, not silently interpreted.

Important distinctions:

- `needs-info` means information is missing. It is not a generic "someone is waiting" label.
- `ready-for-agent` and `ready-for-human` describe who should take the next piece of work. They do not mean the work is already in progress.
- `wontfix` is a rejection decision. It must not be confused with successful completion or the board's Done column.
- `ready-for-agent` does not bypass Orchestrator admission rules or dependency checks.

### 2.3 Human-wait labels — what are we waiting for?

Matt Pocock's canonical triage labels do not distinguish every kind of human wait. The following extension is proposed for discussion:

| Label | Meaning | Why it is separate |
|---|---|---|
| `needs-approval` | A person must approve a plan, scope, decision, risk, or test result before work can continue | The required information may already be available; an explicit decision is missing |

The proposal deliberately does **not** add a generic `waiting-for-human` label. It would duplicate the internal Task status and would not explain what response is needed.

Examples:

- Reporter has not described the expected behavior → `needs-info`.
- Plan is complete and waiting for approval → `needs-approval`.
- Review raises a decision that only the maintainer can make → `needs-approval`.
- The request is ready for human implementation → `ready-for-human`, not `needs-approval`.

`needs-approval` is not part of Matt Pocock's canonical vocabulary. It should be added only if we agree that an explicit approval marker is useful on the tracker/board.

### 2.4 Wayfinder — planning a large, uncertain effort

Wayfinder is a planning workflow for work that is too large or uncertain to fit into one agent session. Its purpose is to find the route to a clearly named destination (for example, a specification, a locked architectural decision, or a particular change) before execution begins. It is not a second implementation queue and should not be required for every issue.

Wayfinder creates a shared map on the issue tracker:

- One parent issue labelled wayfinder:map is the canonical map for the effort.
- Its child issues are decision tickets. Each asks one question or describes one investigation whose resolution removes uncertainty on the route to the destination.
- The map is an index, not a second place where decisions are duplicated. It records the destination, context/notes, decisions already made with links to their tickets, areas that are in scope but not yet specific enough to ticket, and work explicitly ruled out of scope.
- Native blocking relationships connect dependent decision tickets. The available frontier consists of open, unblocked, unclaimed tickets. A session claims a ticket by assigning it to the agent/person driving the map before starting work.
- A resolved ticket receives a resolution comment and is closed. The map is updated with a short decision summary and a link to the ticket. Newly clear questions become new tickets; unresolved future questions remain in the map's "Not yet specified" section.

A Wayfinder ticket must have exactly one wayfinder:<type> label. These labels are workflow gates, not decorative categories: the label determines how the ticket must be handled, even if its body is ambiguous.

| Label | Mode | Required way of working |
|---|---|---|
| wayfinder:research | AFK | Delegate to a fresh-context research subagent to investigate documentation, external APIs, or local knowledge sources. Record conclusions and sources so the decision can be made from evidence. |
| wayfinder:prototype | HITL | Use the prototype workflow to build a cheap, concrete, throwaway artifact (for example, a rough UI, outline, or logic stub) for the human to react to. Link the artifact; a prose description alone is not a prototype. |
| wayfinder:grilling | HITL | Use the grilling and domain-modeling workflows. Ask one question at a time and wait for the human's answer; the agent must not provide the human's decision on their behalf. |
| wayfinder:task | HITL or AFK | Complete prerequisite work that blocks a decision but does not itself decide, research, or prototype anything (for example, provision access or move data so its shape can be inspected). The agent does it where possible; otherwise it gives the human a precise checklist. |

HITL means human in the loop: the ticket is only resolved after the human has participated in the decision or reacted to the artifact. AFK means the agent can complete the work independently. Research tickets are the exception to the usual one-ticket-per-session rule and may be delegated to fresh-context subagents in parallel.

Wayfinder has two distinct modes:

1. **Chart the map.** Establish the destination first, then explore the decision space breadth-first. Create the map and only the tickets that can be stated precisely now; connect their blockers; leave later questions in "Not yet specified". Research tickets may be dispatched to independent subagents. Charting stops after the map and initial tickets are created; it does not silently continue into implementation or resolve human decisions.
2. **Work through the map.** Select an unblocked, unclaimed ticket, claim it, and follow its labelled workflow. Resolve one decision ticket per session (except parallel research), record the resolution, close it, update the map, and create newly actionable tickets as the fog clears.

A Wayfinder map and its decision tickets use only their wayfinder:* labels. They do not receive triage labels such as needs-triage, needs-info, or ready-for-agent: they are planning/decision artifacts, not implementation requests waiting in the ordinary triage queue. After the route is clear, the resulting specification or delivery work can move into the normal to-spec / to-tickets / implementation flow.

Wayfinder artifacts are separate from ordinary implementation tickets. In particular, wayfinder:task is a prerequisite to making a decision, not an implementation slice that delivers part of the destination.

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

The board answers **where is this work in the process?** Labels answer **what kind of work is it, what is its triage disposition, or what human response is required?**

Examples:

| Board column | Labels | Interpretation |
|---|---|---|
| Backlog | `bug`, `needs-triage` | New bug report waiting for maintainer evaluation |
| Clarifying | `enhancement`, `needs-info` | Requirements discussion is paused until the reporter answers |
| Todo | `enhancement`, `ready-for-agent` | Specified work can be claimed by an agent |
| Todo | `bug`, `ready-for-human` | Work is understood but requires a person to implement/judge |
| Active | `enhancement`, `ready-for-agent` | Agent has claimed the work; readiness label can remain until a deliberate disposition change |
| Active | `enhancement`, `needs-approval` | Work is at a point where an explicit decision is required; confirm whether this should remain Active or return to a prior stage |
| Verifying | `enhancement` | Implementation is complete and the result is under review/testing |
| Done | `enhancement` | Workflow is successfully closed; normally the tracker item is also closed |
| Closed/archived | `enhancement`, `wontfix` | Request was rejected, not delivered |

The examples are illustrative, not a complete set of automatic transition rules. In particular, the exact policy for changing `ready-for-agent` after a ticket is claimed still needs agreement.

A human wait does not automatically imply a new Kanban column. The card normally stays at the stage where the decision is required, while the wait label gives the reason. This lets a person see both progress and the specific action needed.

## 5. Work-item decomposition and the board

The Matt Pocock skills use several related but distinct tracker artifacts and workflows:

- The original request captures the user's problem and discussion.
- /wayfinder is an optional planning workflow for a large or uncertain effort. Its map and child decision tickets resolve the unknowns that prevent the destination from being specified.
- /to-spec can publish a durable specification once the intended outcome is understood.
- /to-tickets can split that specification into child issues representing complete, independently verifiable vertical slices.
- Blocking relationships form a delivery task graph. A ticket is available when all of its blockers are complete.
- /implement-spec works the ready frontier of that delivery graph; these implementation tickets are not Wayfinder decision tickets.

The distinction is important:

| Artifact | What it represents | Typical label / relationship |
|---|---|---|
| Original request | The user's initial problem or desired outcome | Ordinary triage/category labels |
| Wayfinder map | Shared index of the destination, decisions, and remaining uncertainty | wayfinder:map |
| Wayfinder decision ticket | One research, prototype, human decision, or prerequisite needed to clarify the route | Exactly one wayfinder:research, wayfinder:prototype, wayfinder:grilling, or wayfinder:task |
| Specification | Agreed description of the intended result | Published by /to-spec, when useful |
| Delivery ticket | A vertical slice of implementation with explicit acceptance criteria and blockers | Ordinary tracker labels/disposition; linked into the delivery task graph |
| Orchestrator Task | A unit of work scheduled and tracked by the control plane | Internal Task status |
| Run | One execution attempt for an Orchestrator Task | Internal Run status |

**Recommendation for discussion:** a board card represents a tracker Work Item, never an individual Run. However, Wayfinder maps and decision tickets should not automatically be treated as delivery cards: they are temporary planning artifacts with their own gated workflow. We need to decide whether to show them on the same board, a separate planning view, or only through their parent/child links. Delivery tickets created after the destination is clear belong to the normal Kanban process.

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
3. **Human waits:** Should we add the non-canonical `needs-approval` label, alongside Matt Pocock's `needs-info`, or is the Task status `waiting_for_human` plus a comment/decision request sufficient?
4. **Triage labels:** Keep Matt Pocock's exact five state labels and the two category labels `bug` / `enhancement`?
5. **Claimed work:** Should `ready-for-agent` remain on an issue after it moves from Todo to Active, or should it be removed when claimed?
6. **Delivery board granularity:** For ordinary delivery work, show the original request/spec together with child implementation tickets, or show only the implementation tickets?
7. **Done policy:** Does Done require acceptance criteria satisfied and the PR/MR merged (where applicable), or is successful verification sufficient even before merge?
8. **Cancelled and wontfix:** Keep both out of the active six-column board, with `wontfix` remaining a tracker disposition and `cancelled` remaining a Workflow lifecycle status?

9. **Wayfinder adoption:** Use Wayfinder only for efforts whose destination or decision path is too large/uncertain for one planning session, rather than forcing every request through a map?
10. **Wayfinder board visibility:** Should Wayfinder maps and decision tickets appear on the same Kanban board, a separate planning view, or only through their parent/child relationships?

## References

- [Matt Pocock — Triage skill](https://github.com/mattpocock/skills/blob/main/skills/engineering/triage/SKILL.md)
- [Matt Pocock — Agent Brief conventions](https://github.com/mattpocock/skills/blob/main/skills/engineering/triage/AGENT-BRIEF.md)
- [Matt Pocock — To Tickets](https://github.com/mattpocock/skills/blob/main/skills/engineering/to-tickets/SKILL.md)
- [Matt Pocock — To Spec](https://github.com/mattpocock/skills/blob/main/skills/engineering/to-spec/SKILL.md)
- [Matt Pocock — Implement Spec](https://github.com/mattpocock/skills/blob/main/skills/engineering/implement-spec/SKILL.md)
- [Matt Pocock — Wayfinder](https://github.com/mattpocock/skills/blob/main/skills/engineering/wayfinder/SKILL.md)
- [Matt Pocock — GitHub tracker mapping](https://github.com/mattpocock/skills/blob/main/skills/engineering/setup-matt-pocock-skills/issue-tracker-github.md)
- [Matt Pocock — Triage label mapping](https://github.com/mattpocock/skills/blob/main/skills/engineering/setup-matt-pocock-skills/triage-labels.md)
