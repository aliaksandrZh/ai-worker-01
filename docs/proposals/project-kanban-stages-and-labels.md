# Proposal: agent-directed development lifecycle and tracker model

> **Status: proposal for discussion. No runtime or persistence changes are included.**
>
> This proposal describes an agent-directed development lifecycle for a deployable agent that carries a software change from requirements discovery through implementation and verification, while the existing control plane remains responsible for reliable execution.

## 1. Goals

- Make the agent, guided by Skills, responsible for deciding what development step is needed next.
- Use the selected engineering Skills as the lifecycle foundation, adapting their local-agent assumptions to the deployed Pi runtime and this repository.
- Use GitHub Issues and Projects V2 as the V1 tracker and human-facing board.
- Preserve deterministic execution guarantees for the control plane: authorization, event/run idempotency, concurrency limits, retries, cancellation, run timeouts, and durable event delivery. In V1, the Lifecycle Agent performs GitHub Issue and PR operations directly through `gh` using repository-scoped credentials.
- Avoid implementing the development lifecycle twice: once in Skills and again as a hard-coded Orchestrator state machine.

## 2. The existing architecture stays

The current system already has the components required to receive events, execute agent Runs, communicate agent results, and publish GitHub changes. This proposal retains those components and changes only where development-lifecycle decisions are made.

| Existing component | Responsibility retained |
|---|---|
| GithubSync / Poller | Reads GitHub, detects configured changes and commands, resolves command-author permissions, and emits normalized events |
| EventLog | Durably transports events with the existing ordering, redelivery, and deduplication guarantees |
| Orchestrator | Owns Workflow/Task/Run records, event admission, execution state, and reliable scheduling |
| Run Worker | Starts and supervises agent containers and sessions; reports Run lifecycle events |
| Agent profiles and communication tools | Execute agent work and report typed outcomes through the existing event callback mechanism |
| Publisher | Remains available for control-plane-originated GitHub publications and notifications; it is not the mandatory write path for the Lifecycle Agent's direct `gh` operations |
| PostgreSQL | Stores the EventLog and technical execution state |

The part that changes is the **division of decision-making between the Orchestrator and the agent**.

### Current behavior

The current implementation encodes the development process in the Orchestrator:

- CommandRegistry maps commands such as /triage, /to-spec, /plan, /code, /review, and /test to fixed Task Types and profiles.
- Orchestrator event handlers decide which Task Type starts after a command, Run completion, PR publication, review result, or user decision.
- The configured board transitions such as auto_plan, auto_code, auto_fix, and auto_review also select specific stages.
- The documented delivery chain is a fixed Plan → Development → Review → Testing sequence; Triage and To-spec are separate command-triggered flows.

This is reliable orchestration, but it means the development lifecycle is encoded twice: in agent instructions and in C# transition logic.

### Proposed behavior

External events wake the agent. The agent reconstructs the current work state from the tracker, repository, PRs, and durable artifacts, then decides which Skill or operation is appropriate.

| Question | Current model | Proposed model |
|---|---|---|
| What starts an agent? | A command or configured board transition mapped to a Task Type | A configured external event wakes the agent |
| Who decides the next development step? | Orchestrator event handlers and fixed Task Type transitions | The agent, using the current work state and Skills |
| What does Run completion do? | May cause the Orchestrator to start the next fixed stage | Settles the execution attempt; the agent is invoked again only when a new event or explicit agent action requires it |
| What does configuration describe? | Includes mappings from triggers and internal events to specific Flow stages | Describes which external events wake the agent; it does not prescribe the next Skill or development stage |

The Orchestrator remains. Its responsibility becomes a **deterministic execution supervisor**, not a development-process engine.

## 3. Proposed control loop

~~~text
GitHub / configured external source
              |
              v
          GithubSync
              |
              v
           EventLog
              |
              v
     Orchestrator admission
     - deduplicate / validate
     - check permission and lifecycle
     - enforce concurrency
              |
              v
       Run Worker starts agent
              |
              v
        Agent reads current state
        and chooses a Skill/action
              |
              v
     Agent communication tools
       (handoff / completion)
              |
              v
          EventLog
       state / run events

     Agent's gh CLI
       (GitHub Issues reads/writes)
              |
              v
            GitHub

     Orchestrator-originated publications
              |
              v
           Publisher
              |
              v
            GitHub
~~~

The agent answers **what should happen next?** The control plane answers **is this operation allowed, and how is it executed reliably?**

An external event is a **wake-up reason**, not a command to execute a particular Skill. The Orchestrator admits the event and starts the Lifecycle Agent; it does not translate the event type into a development stage. The agent inspects the current work state and decides what action is appropriate.

### Agent, Run, and container boundaries

These are separate concepts and must not be treated as interchangeable:

- **Agent profile** defines the reusable agent configuration: model, tools, system instructions, and the available Skill bundle. The target model uses one general **Lifecycle Agent profile** for requirements discovery, specification, ticket decomposition, implementation, review, and verification. The same profile is reused across Runs; the Orchestrator does not select a different primary profile for each Skill.
- **Sub-agents** are recommended for focused work that benefits from independent context, parallel execution, or a separate perspective (for example, standards review and specification review). The Lifecycle Agent delegates work where useful, evaluates the returned results, and retains responsibility for the overall task and its decisions. Sub-agents are not separate Workflow stages and are not required for every operation.
- **Run** is one bounded execution of the Lifecycle Agent against exactly one GitHub Issue. Its ownership must match that Issue: every Run belongs to a Task, and that Task belongs to the Workflow for the same Issue. Therefore `Run → Task → Workflow` identifies the Issue being worked on; a Run must never belong to the parent Workflow while implementing a Child Issue. A parent-Workflow Run may inspect the parent/child graph and select one Child Issue, but the selected Child Issue's implementation is executed by a separate Run in that Child Issue's own Workflow. A Run may involve several Skills; a Skill boundary does not by itself require a new Run.
- **Container** is the isolated runtime environment for a Run. The Run Worker starts and supervises it; it is not a long-lived container expected to remain active throughout the Issue's entire lifecycle. The container is terminated when the Run ends.
- **Skill** is a set of text instructions (typically a `SKILL.md` file) that tells the agent how to approach a kind of work. A Skill is not an agent, executable process, or independently running activity. The agent reads and applies the relevant instructions; the Orchestrator does not start Skills.
- **Workflow** is a persisted database record for exactly one GitHub Issue. There must be exactly one Workflow row per Issue, identified by repository and Issue number, including every parent and Child Issue. GithubSync ensures the row exists idempotently when it first observes the Issue; row creation alone does not create a Task or start a Run. Each Workflow owns the Tasks and Runs that execute against its Issue. In the parent-driven delivery cycle, the parent Workflow owns a coordination Task. Its Run inspects the parent/child graph, selects one unblocked Child Issue, and calls the dedicated `start_child_issue` communication operation. The Orchestrator records which Child Workflow the parent Task is waiting for, moves that parent Task to `waiting_for_child`, and creates the implementation Task and Run inside the selected Child Workflow. The child Run receives that Child Issue as its `ItemNumber` and does the implementation; it is not owned by the parent Workflow. When the child Run has succeeded and GitHub reports the Child Issue closed, the Orchestrator releases the parent Task and starts another Run in it so the agent can select the next Child Issue. The parent Task remains open across this sequence and completes only when the parent-level work is complete. Within each Workflow, at most one primary Run may be active. Different Workflows may share the same agent profile, but correctness must not depend on sharing a container or hidden in-memory session state.

A small change may be clarified, specified, implemented, and reviewed within one Run when those actions form a coherent execution and do not require waiting for an external response or a fresh execution boundary. A human response, a separate delivery ticket, or a need for a clean independent context may require another Run. Each delivery ticket is implemented in a fresh Run. A Run resumed after a human handoff starts in a new container and restores the same persisted Pi session. GitHub Issues, comments, repository documentation, child Issues, and PRs remain the durable source of project state; the restored session preserves the conversation and working context across the handoff.

### Run completion and execution boundaries

`report_completion` means that the agent has finished the work it undertook in the current Run. It does **not** mean that the entire Workflow or GitHub Issue is complete.

The agent should call `report_completion` only when all of the following are true:

- The work undertaken in this Run has reached a stable stopping point.
- Required outputs have been persisted or submitted through the appropriate communication operations.
- Checks that belong to this unit of work have been performed and their results have been reported.
- There are no outstanding tool operations or delegated sub-agent results that the agent still needs to evaluate.
- There is no remaining action that should reasonably be performed in the same Run before handing control back.

The agent must not call `report_completion` merely because it finished reading one Skill or reached the end of one instruction file. If another relevant action can be performed coherently with the same context and checkout, it should normally continue.

A handoff that requires a human response (for example, `request_clarification`, `request_decision`, or `report_blocker`) is a different terminal outcome: the agent transfers control and the Run is stopped/settled as waiting for human input. It must not call `report_completion` after such a handoff. Runtime failure, cancellation, and timeout are also not successful `report_completion` outcomes; they are settled by the Run Worker.

A successful `report_completion` settles only the current Run; it does not by itself start another Run. The specific `start_child_issue` operation is a constrained exception to the general no-follow-up-Run rule: it asks the Orchestrator to create an implementation Task/Run in the selected Child Issue's Workflow. It does not let the agent request an arbitrary Run. The parent coordination Task then waits for that child execution to succeed and for the Child Issue to close before another parent selector Run is scheduled.

### Proposed guidance for splitting work across Runs

Use a continuous-work model with explicit Run boundaries. The Lifecycle Agent decides when the current part of the work has reached a stable stopping point and whether the work should continue in another Run. Run boundaries are not tied to fixed Workflow stages, Skills, or Task Types.

Do not use a fixed rule such as one Skill per Run. Prefer to keep work in the same Run when the next actions are a coherent continuation, use the same checkout and relevant context, do not require an external response, and fit within the configured execution budget.

A primary Run normally starts in response to a configured external event. Two narrowly defined internal transitions are also allowed: `start_child_issue` starts a Run in the selected Child Workflow, and successful completion plus closure of that child releases the waiting parent Task and starts its next selector Run. These transitions are not arbitrary agent-controlled follow-up Runs. A handoff that requires a human response settles the current Run; a later qualifying user event resumes the same Task in a new container with the same persisted Pi session. For focused work that only needs an independent context or parallel execution, the Lifecycle Agent uses a Pi sub-agent rather than requesting another primary Run.

The agent should not split work solely because one Skill ends and another begins. Sub-agents are the preferred first option for focused independent analysis within a Run; a new primary Run is appropriate when a separate execution boundary is actually needed.

### Orchestrator responsibilities that remain deterministic

- Validate that an incoming event is eligible for the relevant Issue.
- Enforce author permissions and other authorization rules.
- Deduplicate events and agent actions.
- Enforce execution limits and allow at most one active primary Run per Workflow. A parent Task in `waiting_for_child` occupies the parent's Task slot but has no active Run; the selected Child Workflow owns the active implementation Task/Run.
- Maintain one persisted Workflow row for every observed GitHub Issue, including Child Issues. A parent-Workflow Run selects a Child Issue and emits `start_child_issue`; the Orchestrator creates the implementation Task/Run in that Child Issue's Workflow and stores the selected Child Workflow ID on the waiting parent Task. The parent Task enters `waiting_for_child` and cannot dispatch another child while that child is outstanding. When the Child Issue is closed and its implementation Task/Run has succeeded, the Orchestrator releases the parent Task and schedules its next selector Run. The Orchestrator does not inspect parent/sub-issue graphs or issue dependencies, determine whether a Child Issue is blocked or unblocked, calculate the frontier, or choose a Child Issue. Closing a Child Issue does not close its parent Issue or parent Workflow.
- Schedule, stop, retry, and time out Runs.
- Persist execution state and correlate events with Workflow, Task, and Run identifiers.
- Validate the Lifecycle Agent's runtime communication operations, including the constrained `start_child_issue` dispatch, completion, and handoff, against a fixed tool contract. GitHub Issue commands issued through `gh` are not individually mediated by the Orchestrator in V1; their authority is bounded by the credential's repository permissions and the agent's operating instructions.
- Publish control-plane-originated changes and notifications through Publisher where applicable. Agent-initiated GitHub Issue and PR operations in V1 are performed directly by the agent through `gh`, not proxied by the Orchestrator.

### Orchestrator responsibilities proposed for removal

- Choosing the next development Skill or stage after a Run completes.
- Hard-coded command → Task Type → profile routing for lifecycle stages.
- Hard-coded Plan → Implement → Review → Testing transitions.
- Hard-coded branching from review/testing outcomes into the next development stage.
- Board-column transitions that directly select a particular development stage.

In V1, the Lifecycle Agent is allowed to perform GitHub Issue and PR reads and writes directly through the `gh` CLI, using credentials scoped to the configured repositories and the minimum required GitHub permissions. These calls do not pass through the Publisher. The agent still cannot access PostgreSQL or the EventLog directly: completion, handoff, and other runtime interactions use the project's typed communication boundary. The control plane continues to own execution state, event admission, authorization of incoming triggers, concurrency, retries, and cancellation.

### Trigger events, Run input, and context retrieval

The existing Run Worker already writes a pointer-based `input.json` before starting the container. Its current contract is:

```
RunInput {
  Owner, Repo, ItemNumber, Command, PlanCommentId, Profile,
  PrNumber?, AgentBranch?, DefaultBranch, ReviewHeadSha?
}
```

V1 should evolve this contract rather than introduce a second generalized context model.

**Keep the existing fields where they still have meaning:**

| Existing field | V1 meaning |
|---|---|
| `Owner`, `Repo`, `ItemNumber` | The GitHub Issue this Workflow belongs to. There is no separate internal work entity and no root/current Issue pair in Run input |
| `Profile` | The single configured Lifecycle Agent profile; it selects the runtime image, not a Skill or development stage |
| `Command?` | The explicit user command, when the trigger is a command. It is input from the user, not an instruction to select a fixed agent stage |
| `PrNumber?` | The related Pull Request, when the trigger or current work concerns one |
| `AgentBranch?` | The existing working branch to continue for implementation/fix Runs |
| `DefaultBranch` | The repository's configured default branch |
| `ReviewHeadSha?` | The exact PR head revision associated with a review/update trigger |

**Remove `PlanCommentId`.** It is a pointer to an artifact of the old fixed Plan flow. The Lifecycle Agent reads the Issue and its comments through `gh`; it decides which current artifacts matter.

Add one compact `Trigger` object to identify why this Run was admitted:

```
Trigger {
  EventId: string,
  Type: string,
  ActorLogin?: string,
  CommentId?: number,
  CommentBody?: string,
  Decision?: string,
  RelatedIssueNumber?: number,
  ReviewId?: number
}
```

- `EventId` and `Type` identify the qualifying source event and support correlation. Run admission idempotency remains an Orchestrator responsibility.
- `ActorLogin` identifies who initiated a user action. The Poller's resolved authorization decision remains a control-plane concern; unauthorized commands never reach the agent.
- `CommentId` identifies the specific comment that caused the wake-up. Include `CommentBody` only when the exact event-time text must be preserved (for example, if it may be edited or deleted before the agent reads it).
- `RelatedIssueNumber` identifies the Child Issue when a Child Issue closure notifies the parent Issue's Workflow. The parent Issue remains `ItemNumber`.
- `Decision` carries the resolved user decision for a `user_decision` trigger.
- `ReviewId` identifies the review event. For PR update/review events, `PrNumber` and `ReviewHeadSha` pin the relevant PR revision.

`Type` uses the existing event vocabulary (`user_command`, `user_decision`, `item_changed` (for a configured new-Issue trigger), `item_closed`, `pr_updated`, or `review_added`), plus the internal `child_work_requested` trigger for a Child Workflow Run. Event names are not Skill/stage names.

Do not add `rootWorkItem`, `currentWorkItem`, `relatedResources`, a full Issue/comment snapshot, or a preassembled Workflow context. `WorkflowId` and `RunId` remain control-plane/Run Worker correlation metadata; the per-Run credential already binds callbacks to the active Run, so these IDs do not need to be part of the agent's working input. The Workflow already identifies one GitHub Issue. The agent retrieves its current title, body, labels, comments, child Issues, blocking relationships, PR details, repository documentation, and source code through `gh` and the normal repository tools.

The Run Worker must preserve the existing human-resume behavior: after a handoff, the next Run starts in a new container and restores the **same persisted Pi session**. Session restoration is a Run Worker provisioning responsibility; it is not a new agent-facing context object and must not be reduced to an optional optimization. The Run input continues to carry the Issue, trigger, and checkout pointers needed to provision that container.

The agent must not receive a preselected Skill, development stage, Task Type, or instruction such as "run implement". It receives the Issue identity, the reason it was woken, and the relevant execution/checkout references; the Lifecycle Agent chooses the next action.

### Event handling, Run admission, and concurrency

EventLog is the only durable event storage and retains its existing delivery, ordering, redelivery, and deduplication guarantees. Orchestration must also be idempotent: redelivery of the same qualifying source event must not create duplicate Runs.

A Workflow is a persisted database record for exactly one GitHub Issue. Every parent and Child Issue has its own row; creating the Child row does not start work. A parent event creates/reuses a coordination Task in the parent Workflow. Its selector Run chooses one unblocked Child Issue through `gh` and calls `start_child_issue(issue_number)`. In response, the Orchestrator creates/reuses the Child Workflow's implementation Task and creates its Run there; `Run → Task → Workflow` therefore points to the Child Issue being implemented. The parent Task records `AwaitingChildWorkflowId` and enters `waiting_for_child`, preventing another child from being dispatched concurrently. The parent Run settles after making the selection request. The child Run is provisioned with the selected Child Issue as `RunInput.ItemNumber`. The parent Task is released only after both conditions hold: the Child Issue is closed in GitHub and the child implementation Task/Run has succeeded. If either event arrives first, the Orchestrator persists it and checks the same completion condition again when the other arrives. Once released, the parent Task gets a new selector Run to choose the next unblocked Child Issue. The parent Task completes only when the Lifecycle Agent determines that the parent-level work is complete. The Orchestrator does not inspect blockers, calculate the frontier, or choose Child Issues.

Only explicitly configured external events start a new parent-level coordination Task or an independent Issue Task. The `start_child_issue` tool event is the single constrained agent-originated dispatch: it creates a Task/Run in the selected Child Workflow and puts the parent Task into `waiting_for_child`. Ordinary Issue edits (including title/body changes, comments, and routine label changes) are not wake-up triggers and require no action. While a Run is active for an Issue, ordinary changes to that Issue do not interrupt the Run, start another Run, or create deferred work. The current Run continues. There is no pending-event store, deferred-message mechanism, or later replay of ordinary changes.

Explicit control commands such as `cancel` or `stop` are handled by their command semantics. When a Child Issue closes, GithubSync emits the closure event for the Child Workflow and includes the parent Issue number. The Orchestrator updates the Child Workflow's lifecycle state, then checks whether the child implementation Task/Run has also succeeded. Only when both the GitHub closure and successful execution are recorded does it clear the parent Task's `AwaitingChildWorkflowId`, move that Task out of `waiting_for_child`, and schedule its next selector Run. This check is idempotent and runs when either the closure event or the child Run terminal event is processed, so event arrival order does not affect the result. The child Workflow remains the owner of the implementation history; the parent Workflow only coordinates which child is next. Other qualifying events for a Child Issue are routed to its own Workflow.

| Incoming change/event | Handling |
|---|---|
| Ordinary comment, Issue text/title edit, or routine label change | No agent action; do not queue or defer it, including while a Run is active |
| Explicit supported command such as `cancel` or `stop` | Execute the command's defined control behavior |
| Issue closed | Persist/update the closed Issue's Workflow state; for a Child Issue, also check whether its implementation Task/Run succeeded and, once both conditions hold, release the waiting parent Task and schedule its next selector Run |
| Explicitly configured wake-up event for an Issue | Admit it to that Issue's Workflow, subject to the one-active-Run-per-Workflow limit and event idempotency |

No `not_before`, `Defer`, pending-trigger persistence, or separate event queue is part of this design.

## 4. Proposed development lifecycle

The default path is:

~~~text
grill-with-docs
      |
      v
    to-spec
      |
      v
  to-tickets       (only when the work needs multiple tickets / sessions)
      |
      v
   implement       (once per ready ticket; direct for a small change)
~~~

The agent selects and applies these instruction sets based on the state of the request. They are not separate agents, processes, or hard-coded Orchestrator stages.

### 4.1 Requirements discovery — grill-with-docs

Use this when the request is not sufficiently understood.

- Interview the requester until there is a shared understanding.
- Explore decisions and dependent questions in rounds; wait for answers before assuming unresolved decisions.
- Record domain language and durable design decisions in the repository documentation where appropriate.
- Resume from the existing issue discussion and documents when the requester replies.

The adapted `grill-with-docs` Skill composes the bundled `grilling` and `domain-modeling` instructions. The single Lifecycle Agent profile must have repository read/write access for the documentation work.

### 4.2 Specification — to-spec

Run after requirements have been settled.

- Explore the current codebase and respect its glossary and ADRs.
- Synthesize the agreed conversation and repository understanding into a specification.
- Identify the important test seams and confirm them with the user.
- Publish the agreed specification as a comment on the same GitHub Issue using `gh`.

This Skill explicitly does not interview the user again. Missing requirements return to the clarification step rather than being silently guessed.

### 4.3 Ticket decomposition — to-tickets

Use only when the change spans multiple fresh contexts or independently deliverable pieces. If the whole change fits into one context, skip ticket decomposition and implement directly.

- Split the specification into narrow, end-to-end vertical slices.
- Give each ticket acceptance criteria and explicit blocking dependencies.
- Present the proposed breakdown to the user and obtain approval before publishing tickets.
- Publish Child Issues in dependency order, linking them to the parent Issue and creating native GitHub `Blocked by` relationships.
- Work on the frontier: tickets whose blockers are complete.

Tickets produced by this Skill are agent-ready by construction. They must not be sent through Triage again.

### 4.4 Implementation — implement

Run once per ready ticket, or directly against the specification when no decomposition is needed.

- Implement the requested behavior using TDD where practical.
- Run relevant type checks and tests during implementation, then the full test suite at the end.
- Commit the implementation.
- Apply the bundled `code-review` Skill and commit any fixes it identifies.

Therefore, code review is part of the implementation Skill's completion procedure; it is not a separate fixed Orchestrator transition. The adapted `code-review` Skill runs its Standards and Spec reviews concurrently as isolated Pi sub-agents, then reports the two axes separately.

### 4.5 Optional Skills

- **Triage** is for incoming work that arrived independently of this agent-led process. It is not a mandatory stage and is not run over tickets produced by to-tickets.
- **Retro** is an optional retrospective on an agent session, used to propose improvements to the agent environment and repository guardrails. It is not a mandatory step for every issue.
The specification and, when needed, the approved Child Issue breakdown provide the inputs for implementation.

## 5. Durable work context

The agent must not depend on an in-memory conversation being alive indefinitely.

The durable context should live in existing project artifacts:

| Information | Durable location |
|---|---|
| Initial request and user discussion | Parent GitHub Issue and its comments |
| Confirmed requirements / specification | Specification comment on the same parent Issue |
| Delivery breakdown | Child Issues |
| Ticket dependencies | Native GitHub `Blocked by` relationships |
| Design vocabulary and durable decisions | Repository glossary and ADRs |
| Implementation state | Repository branch, commits, and linked PR |
| Review feedback and decisions | PR reviews/comments and the parent/Child Issue discussions |

After a human handoff, the next Run starts in a new container and restores the same persisted Pi session. Session restoration is part of the resume contract, not an optional optimization. GitHub Issues, repository state, PRs, and recorded artifacts remain the durable source of project truth; the session preserves the conversation and working context across the handoff.

### Documentation storage

Keep engineering documentation in the same repository as the code it describes.

| Information | Canonical location | Purpose |
|---|---|---|
| Domain vocabulary | `GLOSSARY.md` | Defines terms and concepts; contains no implementation decisions |
| Architectural decisions | `docs/adr/NNNN-title.md` | One durable decision per file, including context, considered options, decision, and consequences |
| Living technical documentation | `docs/` | Current architecture, component contracts, diagrams, and operational guidance |
| Feature requirements and delivery work | GitHub Issues | Discussion, approved specifications, delivery tickets, and dependencies |
| User-facing handbook / FAQ | GitHub Wiki, if needed | Convenient documentation for users that is not required to change atomically with source code |

The repository already has a root `GLOSSARY.md` and a `docs/adr/` directory. Continue using them; do not introduce a second documentation repository or a separate knowledge platform for the first version. New ADRs can follow the [MADR](https://adr.github.io/madr/) structure: context and problem, options, decision outcome, and consequences. Accepted decisions should be superseded by a new ADR when they change rather than silently rewriting the decision history.

GitHub Wiki is supported, editable locally, and keeps its own Git history, but it is a separate repository (`<repository>.wiki.git`). Its changes do not share the code repository's PR and commit history. It is therefore suitable as a user-facing handbook, but not as the canonical source for ADRs, agent instructions, or documents that must match a particular code revision. [GitHub Wiki documentation](https://docs.github.com/en/communities/documenting-your-project-with-wikis/about-wikis)

GitHub Pages or a documentation generator such as MkDocs can be added later as a **rendering/publishing layer** over the repository's Markdown. They need not become another source of truth.

### Agent working copies and documentation synchronization

Each Run works in its own isolated checkout. Documentation is therefore not synchronized directly between agent containers; Git is the synchronization mechanism, and the remote repository is the canonical source of truth.

- **Run start:** create or update the working copy from the selected repository ref and record the exact starting commit SHA. A new independent Run starts from the latest eligible repository revision. A human-resume Run restores the previous Pi session and continues the associated working branch/ref.
- **During a Run:** the agent reads and edits documentation in its own checkout. Its documentation changes are committed and pushed to its assigned branch; the agent uses `gh` to create or update the associated PR and link the Issue as required.
- **After merge:** the merged commit becomes the canonical version. Other active checkouts do not change automatically; subsequent Runs pick up the merged revision when they are created or refreshed.
- **Long-running Runs:** before publishing, check whether the working branch is behind its target branch. Integrate the required changes from the target branch and resolve conflicts before publication; do not silently overwrite newer documentation.
- **Concurrent edits:** if multiple agents change the same document, normal Git merge/conflict handling applies. A conflict must be resolved explicitly as part of branch integration.

A Run must retain the commit SHA it started from so its decisions and changes can be traced to the exact code and documentation revision it saw. Restoring an existing agent session must not make its checkout implicitly current; the Run Worker must restore the matching branch/ref and record the checked-out SHA.

Task dependencies also apply to documentation decisions. If implementation depends on an ADR or other document change that has not yet been merged, the dependent Run must not assume that change is present in the canonical repository. It should wait for the prerequisite change to be merged, or be explicitly given the prerequisite branch/commit and integrate against that exact revision. The dependency should be represented in the Issue relationship rather than relying on agents to discover an unmerged change by chance.

The Orchestrator/Run Worker owns checkout lifecycle and revision tracking: preparing the checkout from the selected ref, recording the starting SHA, refreshing it at defined boundaries, and ensuring the branch is up to date before publication. Agents edit files and use Git directly within their assigned checkout. In V1, they may use `gh` directly for the associated GitHub Issue and PR operations; they do not synchronize files directly with other agent containers.

### Retrieval and RAG

A vector RAG system is not required initially.

The deployed agent already checks out the repository. It can start with ordinary repository navigation and search: read the root README and glossary, inspect the documentation index, use filename/text search (for example `rg`), then open the relevant ADRs and technical documents. This keeps retrieval current with the checked-out commit and avoids a second index that can become stale.

Add a retrieval service only when there is a measured discovery problem, for example when the agent must search across many repositories and external knowledge sources (Wiki, Issues, manuals), or lexical search repeatedly misses relevant documents. Start with indexed full-text search; add hybrid keyword/vector retrieval if evaluations show that semantic retrieval improves recall. Any future index should return source paths/URLs and revision metadata, enforce the source permissions, and be refreshed when source content changes. Code navigation should continue to use repository search, language servers, and symbol-aware tools rather than treating embeddings as a replacement for source-code navigation. RAG introduces indexing, chunking, latency, token, and access-control concerns, so it should solve a demonstrated retrieval problem rather than be a prerequisite. [RAG overview and trade-offs](https://learn.microsoft.com/en-us/azure/ai-studio/concepts/retrieval-augmented-generation)

The current `GLOSSARY.md` describes the existing fixed Flow/Plan pipeline. Before the new lifecycle agent relies on it, its terms must be reviewed and updated to match the accepted agent-directed model. Until then, it is existing documentation to reconcile, not an authoritative description of the proposed target.

## 6. External event configuration

Declarative configuration defines which external events wake the agent; it does not define the development lifecycle.

Configuration should declare **which external events wake the agent**, for example:

- A new top-level GitHub Issue is created in a configured repository. A newly observed Child Issue gets its Workflow row but does not automatically start work; the parent agent dispatches it after selecting it.
- An authorized user posts a supported command or replies to an outstanding question.
- A Child Issue is closed; its own Workflow is updated and the waiting parent Task may continue once the child execution has succeeded.
- A linked PR is updated or receives a review.

A matched qualifying external trigger starts an agent turn for the affected Issue's Workflow. A Child Issue selected by a parent selector Run is a separate, constrained internal dispatch to the Child Workflow, not a second run inside the parent Workflow. Ordinary changes that are not configured triggers do not start an agent turn. A Child Issue closure may release the parent Task after the child's execution succeeds. A trigger does **not** prescribe a particular Skill or Task Type; the agent decides what to do after inspecting the current state.

The configuration should therefore not contain a workflow graph with internal transitions, guards, or a fixed list of next-stage actions. A genuinely new external event source or filter may require code support; composing supported trigger conditions should be configuration.

Illustrative distinction:

| Declarative trigger | Agent decision |
|---|---|
| An authorized reply was added to the root issue | Resume the open clarification and decide whether requirements are now settled |
| A configured new issue arrived | Decide whether to triage it or start requirements discovery |
| A delivery ticket became unblocked | Read its acceptance criteria and decide whether it is ready to implement |
| A PR received new commits or review feedback | Inspect the PR and decide whether to review, fix, ask for a decision, or take another supported action |

The current auto_plan / auto_code / auto_fix / auto_review configuration is stage routing, not just event subscription. Under this proposal those direct stage mappings are removed or replaced with wake-up conditions.

Trigger authorization must remain explicit. User commands already carry the Poller's resolved author permission. Ordinary label changes are not wake-up triggers. Labels remain work-state metadata, not commands.

## 7. GitHub Issues and Project Board

GitHub is the only tracker in V1. GitHub Issues hold requests, specifications, delivery tickets, discussion, and dependency relationships. GitHub Projects V2 is the human-facing board; it is a projection of Issue state, not a separate workflow engine.

### Issue structure

| GitHub artifact | V1 purpose |
|---|---|
| Parent Issue | Captures the overall request and discussion. The agreed specification is published as a comment on this same Issue by the `to-spec` Skill |
| Child Issue | One independently verifiable implementation slice created by `to-tickets` |
| Parent / Sub-issue relationship | Connects delivery tickets to their parent Issue |
| `Blocked by` relationship | Records the native GitHub dependency between Child Issues |
| Pull Request | Contains implementation and review history |

No new tracker entity is introduced: the GitHub Issue itself is the unit of work. The database stores exactly one Workflow row for every GitHub Issue, including the parent and each Child Issue. GithubSync ensures the row exists idempotently when it first observes an Issue; this bookkeeping does not create a Task or start an agent Run. The parent Workflow coordinates delivery but does not own implementation Runs for its children. Its Task has a selector Run that reads the parent/child graph through `gh`, chooses one unblocked Child Issue, and calls `start_child_issue(issue_number)`. The Orchestrator creates the implementation Task/Run under that Child Issue's own Workflow and records `AwaitingChildWorkflowId` on the waiting parent Task. The Child Run's `ItemNumber` is the child number, so its Task/Run history and execution status are stored under the Child Workflow. The parent Task waits until the Child Issue is closed and its implementation Task/Run has succeeded; it then gets another selector Run. This repeats until the parent-level work is complete. The Lifecycle Agent checks blockers and chooses the next ticket; the Orchestrator only maintains Workflow/Task/Run records, enforces the dispatch guard, and routes events.

### Board

Keep the human-facing board:

**Backlog → Clarifying → Todo → Active → Done**

A board column describes the state of an Issue, not the Skill currently being applied. There is no separate verification stage or verification agent. The `implement` Skill already includes TDD where appropriate, regular typechecking, focused test runs, the full test suite, and a code-review pass before the implementation Run completes.

| Board column | Meaning for the Issue | Skills / activity normally associated with it |
|---|---|---|
| **Backlog** | Newly received Issue not yet assessed or accepted for delivery | `triage` when intake assessment is requested |
| **Clarifying** | Intended behavior, scope, or specification is still being established | `grill-with-docs`, `to-spec`, and optional `to-tickets` |
| **Todo** | Scope is agreed and the Issue is ready to implement | No Skill needs to be running; a Child Issue is ready when its GitHub blockers are closed |
| **Active** | Implementation is in progress, including its tests and code review | `implement`, with `tdd` and `code-review` instructions as part of that work |
| **Done** | Agreed work is complete and the resulting change is integrated | No development Skill is running; for code changes, the normal completion point is the merged PR |

Normal path:

~~~text
Backlog
   |
   | intake accepted
   v
Clarifying  -- grill-with-docs / to-spec / optional to-tickets
   |
   | scope and acceptance criteria agreed
   v
Todo        -- ready to implement
   |
   | implementation starts
   v
Active      -- implement (TDD + tests + code review)
   |
   | implementation and required checks complete; change integrated
   v
Done
~~~

If a feature is decomposed into Child Issues, the parent Issue remains the umbrella for the request, discussion, and specification. Child Issues are the executable implementation units and progress independently through Todo, Active, and Done. The parent is complete when all Child Issues and the overall acceptance requirements are complete. If decomposition is unnecessary, the parent Issue itself follows the full board path.

A board transition does not directly invoke a named Skill. An external event may wake the agent, but after reading the Issue and its artifacts the Lifecycle Agent decides what action is appropriate. A Skill invocation does not automatically imply a board move; the Issue moves when its work state changes. Backward movement is valid when clarification or implementation exposes a gap. A Run retry does not move a card by itself.

### Labels

Labels remain GitHub Issue metadata used by the repository's triage and board conventions. They are not a human-handoff protocol, do not resume a Run, and do not select a Skill. Human replies and decisions resume work through the existing handoff mechanism described in the Run Worker contract.

The exact label vocabulary is repository configuration. The Lifecycle Agent uses the configured labels and must not invent a second label scheme from generic Skill defaults.

## 8. Required adaptations for a deployable agent

The selected Skills are instruction files, not a hosted workflow service. V1 packages project-owned, adapted copies of the required instructions with the Lifecycle Agent. They must not depend on the external setup process, Skill tool, repository, or third-party runtime packages.

### Model invocation and Skill discovery

Every Skill included in the Lifecycle Agent bundle must be available for **automatic model invocation**. The model, not only the user, decides when a Skill is relevant and loads its instructions while handling the current Issue.

The source Skills `grill-with-docs`, `to-spec`, `to-tickets`, `implement`, and `triage` declare `disable-model-invocation: true`. Remove this frontmatter field from the adapted copies. Do not retain it as `true`, because Pi then hides the Skill from automatic model selection and leaves explicit `/skill:name` invocation as the only route. The setup Skill is excluded entirely.

Pi discovers the bundled Skills at startup and exposes each Skill's `name`, `description`, and path to the model. The model reads the full `SKILL.md` when the description and current task indicate that it is relevant. Therefore:

- Package every selected Skill in a Pi-discoverable skills location in the Lifecycle Agent image.
- Keep a meaningful `name` and write a precise `description` that states both what the Skill does and when the Lifecycle Agent should use it. Review descriptions as routing instructions, not just documentation summaries.
- Do not require a slash command, explicit user request, or an external Skill tool for the Lifecycle Agent to load a Skill.
- Keep `/skill:name` available as a manual user override where Pi interactive commands are enabled; it is supplementary, not the invocation mechanism the flow depends on.
- Model invocation does not force a Skill to run on every event. The Lifecycle Agent chooses a Skill only after inspecting the current Issue, its discussion/artifacts, and the current state of the work.

Pi's Skill discovery and invocation behavior is documented at [Pi Skills](https://docs.pi.dev/latest/skills).

### Skill-by-skill adaptation

| Skill | V1 adaptation |
|---|---|
| `grill-with-docs` | Remove calls to the external `Skill` tool. The Lifecycle Agent reads the bundled `grilling` and `domain-modeling` instructions directly and applies them in the same Run |
| `grilling` | Keep the decision-tree process, recommended answers, one round at a time, and the rule that facts are researched by the agent rather than delegated to the user. Use Pi sub-agents for independent fact-finding where useful |
| `domain-modeling` | Keep glossary/ADR discipline. Use this repository's actual documentation locations and conventions; no per-repository setup interview or generated setup files |
| `to-spec` | Remove `/setup-*` prerequisites and tracker-provider branching. Read the Issue and repository first, preserve the spec template and seam discussion, and publish the agreed specification as a comment on the same GitHub Issue using `gh` |
| `to-tickets` | GitHub-only. Create Child Issues, native Parent / Sub-issue links, and native `Blocked by` relationships through `gh`. Remove local-markdown and all non-GitHub provider paths. Keep vertical slices, user approval of ticket granularity/dependencies, and agent-owned frontier calculation |
| `implement` | Keep implementation on the supplied Issue/Child Issue and current branch. Replace Skill-tool calls with direct loading of the bundled `tdd` and `code-review` instructions. Keep typechecking, focused tests, full test suite, commit, review, and fixes |
| `tdd` | Keep red-green-refactor, public-interface tests, agreed seams, and the test/mocking guidance. Replace the `Skill` tool call to `codebase-design` with reading that bundled reference when interface/seam design needs it |
| `code-review` | Keep the separate Standards and Spec review axes. Run both reviews concurrently as isolated Pi sub-agents, then aggregate their findings without merging or reranking the two axes |
| `triage` | GitHub Issues only. Remove external-PR request-surface behavior, the mandatory source-specific disclaimer, setup commands, and Skill-tool calls. Use the repository's configured labels and local `.out-of-scope/` records only when that knowledge base exists |
| `retro` | Keep as an explicitly requested, optional retrospective, not a lifecycle stage. Inspect the current persisted Pi session and repository guardrails. Remove machine-wide session-log assumptions and the external `writing-for-agents` Skill dependency; use the project's own concise writing conventions |
| `codebase-design` | Keep as a reference Skill for module depth, interfaces, seams, adapters, leverage, and locality. Load it as text when needed; it is not a separately running agent |
| `setup` Skill | Do not include it. V1 configuration is prepared in the repository and agent image before execution; the Lifecycle Agent must not ask the user to configure its tracker, labels, or documentation layout |

### Runtime capabilities required by these Skills

| Capability | V1 provision |
|---|---|
| Skill discovery and invocation | Place all adapted `SKILL.md` directories in a Pi-discoverable location in the Lifecycle Agent image. Leave automatic model invocation enabled, expose accurate names/descriptions to Pi, and load full instructions on demand. Remove `disable-model-invocation: true` from every included Skill that currently declares it. User `/skill:name` commands are an optional manual override, not a prerequisite |
| GitHub Issues | Include the `gh` CLI in the agent image and provide repository-scoped credentials with the permissions required for Issue, comment, label, sub-issue, dependency, and PR operations. Use a project-owned GitHub operating guide; verify the target repository before writes |
| Sub-agents | Provide Pi sub-agent execution with isolated context and parallel invocation. This is required by `code-review` for the Standards and Spec reviews and is useful for independent fact-finding during `grilling`. Do not create a separate Orchestrator Agent for this |
| Repository and test operations | Use the existing container filesystem, git, shell, language toolchains, and repository test commands. No extra testing service is required by these Skills |
| Web research | The current tool catalog declares `web_search` with no implementation, while the source instructions rely on an optional external web-search package. Do not install that package. If external research is required in V1, provide a project-owned, read-only search tool; until it exists, the agent must not pretend it searched the web and must identify when a conclusion depends on unavailable external information |

The GitHub operating guide, label vocabulary, glossary/ADR locations, and other repository conventions are fixed project-owned files/configuration. They are packaged with the Lifecycle Agent; there is no `/setup` command, runtime configuration interview, or external repository dependency.

The Lifecycle Agent uses `gh` directly for GitHub Issue and PR reads/writes. These calls do not pass through Publisher. Publisher remains for control-plane-originated publications and notifications. The control plane continues to own incoming-trigger authorization, event admission, Run scheduling, concurrency, retries, and cancellation.

There is no separate Verification Skill, Verification Agent, or Verifying Workflow stage in V1. Verification work required by the selected process happens inside `implement`: TDD where applicable, typechecking, focused tests, the full test suite, and the code-review procedure. Project-specific acceptance requirements remain part of the Issue/spec and are checked as part of implementation before completion.

## 9. Decisions established by this proposal

1. **Agent ownership:** use one general Lifecycle Agent profile with a shared Skill bundle for requirements discovery, specification, ticket decomposition, implementation, review, and verification. Do not create a separate primary profile or Orchestrator Task Type for every Skill.
2. **Sub-agents:** recommend sub-agents for focused independent work, parallel analysis, and additional review perspectives. They are supporting executions delegated by the Lifecycle Agent, not mandatory Workflow stages.
3. **Skill semantics:** a Skill is a text instruction set (typically `SKILL.md`), not an agent, process, or independently executing activity. The Lifecycle Agent reads and applies the relevant instructions.
4. **Run/Skill relationship and splitting policy:** one Run may use multiple Skills, but one Run always belongs to the Workflow of the Issue it works on. A parent coordination Task may contain multiple selector Runs over its lifetime. Each selector Run chooses one Child Issue and uses the constrained `start_child_issue` operation to request an implementation Task/Run in that Child Workflow; the parent Task then waits for that child. A child closure plus successful child execution releases the parent Task for another selector Run. The agent cannot request arbitrary follow-up Runs. Human handoffs resume the same Task in a new Run and restore the same persisted Pi session. Sub-agents remain supporting executions within a primary Run.
5. **Trigger semantics:** external events wake the Lifecycle Agent; they do not map directly to a Skill, stage, Task Type, or primary profile.
6. **Context ownership:** Run input carries the existing Issue/PR/checkout pointers plus the trigger reference and necessary immutable event-time facts. The agent retrieves current working context through `gh` and repository tools; the Orchestrator does not assemble a full context snapshot.
7. **Event idempotency:** duplicate source events must not create duplicate Runs. EventLog ingestion deduplication is necessary but not sufficient; orchestration must make source-event admission and Run scheduling idempotent.
8. **Workflow persistence and concurrency:** every GitHub Issue, including every Child Issue, has exactly one persisted Workflow row keyed by repository and Issue number. GithubSync ensures the row exists idempotently when the Issue is first observed; creating the row does not itself start an agent Run. The parent Workflow owns a coordination Task, not the implementation Runs for its children. A selector Run in the parent Workflow chooses one unblocked Child Issue and emits `start_child_issue`; the implementation Task/Run is created in the selected Child Workflow. The parent Task stores `AwaitingChildWorkflowId` and enters `waiting_for_child`, preventing another child from being selected until the current child execution succeeds and the Issue is closed. The parent Task then resumes with a new selector Run. Thus every implementation Run is owned by the Workflow for the Issue it changes; there is no `TargetWorkflowId` on Run. `Workflow.Status` represents the Issue-level lifecycle (`active`, `closed`, or `cancelled`); current execution progress is represented by that Workflow's Task and Run states.
9. **Child Issue event routing:** qualifying events on a Child Issue are routed to its own Workflow. A Child Issue closure updates that Child Workflow and also carries the parent Issue number so the Orchestrator can notify the parent Workflow. The parent Task resumes only after the child execution Task/Run succeeded and the child Issue is closed; the next parent Run selects the next child. The Orchestrator does not inspect parent/child relationships to evaluate blockers, determine readiness, calculate the `to-tickets` frontier, or select a Child Issue. Closing a Child Issue does not close the parent Issue or its Workflow.
10. **Event handling:** EventLog remains the only durable event storage. Ordinary Issue changes that are not explicitly configured triggers require no agent action and are not queued or deferred. They do not interrupt an active Run. Explicit control commands and Issue closure are handled according to their defined semantics. Event redelivery and Run admission remain idempotent.
11. **Primary Run initiation:** configured external events initiate parent or independently triggered Issue Tasks. The only agent-originated primary-Run dispatch is the constrained `start_child_issue` operation, which starts the selected Child Issue's implementation Run in that Child Workflow and puts the parent Task into `waiting_for_child`. Child closure plus successful child execution resumes the parent Task with its next selector Run. The Lifecycle Agent cannot request arbitrary follow-up Runs. Pi sub-agents remain delegated work and do not create primary Runs.
12. **V1 GitHub access:** the Lifecycle Agent uses the `gh` CLI directly for GitHub Issue and PR operations, including the reads and writes needed by the selected Skills. The agent receives credentials scoped to the configured repositories and minimum required GitHub permissions. These GitHub operations bypass Publisher; the control plane does not proxy each agent-issued GitHub command. Use a project-owned GitHub operating guide adapted to the target repository. Repository safety checks are mandatory.

## 10. Remaining V1 capability work

The Run input is based on the existing `RunInput` contract and its V1 field semantics are specified in Section 3. The one-Workflow-row-per-Issue invariant, same-Issue Run ownership, parent/child dispatch handshake, parent Task waiting state, and child-completion barrier are decided in this proposal. The existing session restoration behavior and absence of a separate verification stage are also retained.

The remaining implementation dependencies are:

1. Package the adapted Skills and supporting documents in a Pi-discoverable location in the Lifecycle Agent image; remove external Skill-tool and setup-Skill dependencies, and ensure every included Skill is automatically model-invocable.
2. Provide Pi sub-agent execution with isolated contexts and parallel invocation for the two-axis code review.
3. Include `gh` and repository-scoped credentials in the Lifecycle Agent runtime.
4. Add the `start_child_issue(issue_number)` communication tool and its typed `child_work_requested` event. Persist `AwaitingChildWorkflowId` and the parent Task's `waiting_for_child` state; create the child Task/Run under the Child Workflow; make parent resumption idempotent across the child Run terminal event and GitHub closure event.
5. The current runtime does not implement the declared `web_search` tool. External research is optional in the selected Skills, so it is not a prerequisite for the V1 lifecycle. If external research is required for a particular task, provide a project-owned read-only search capability; do not install a third-party package. Until then, the agent must state when external information could not be verified.

## 11. Scope

- V1 proposal only; no runtime, persistence, agent image, or configuration changes are included.
- The current Orchestrator and agent implementation are not claimed to already support this target lifecycle.
- The Run input field semantics are specified in Section 3; concrete serialization and validation must preserve the existing Run Worker contract.
- GitHub Issues and Projects V2 are the only tracker/board scope.

## References

The V1 agent image contains project-owned, model-invocable adaptations of these Skills and supporting instructions:

- `grill-with-docs`
- `grilling`
- `domain-modeling`
- `to-spec`
- `to-tickets`
- `implement`
- `tdd` (including its test and mocking guidance)
- `code-review`
- `triage` (including agent-brief and out-of-scope guidance)
- `retro`
- `codebase-design`
