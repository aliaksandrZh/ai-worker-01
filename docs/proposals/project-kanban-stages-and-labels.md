# Proposal: agent-directed development lifecycle and tracker model

> **Status: proposal for discussion. No runtime or persistence changes are included.**
>
> This proposal describes an agent-directed development lifecycle for a deployable agent that carries a software change from requirements discovery through implementation and verification, while the existing control plane remains responsible for reliable execution.

## 1. Goals

- Make the agent, guided by Skills, responsible for deciding what development step is needed next.
- Use Matt Pocock's engineering Skills as the primary lifecycle foundation, adapting their local-agent assumptions to this deployed runtime.
- Keep GitHub Issues and Projects V2 as the first Work Tracker and Project Board providers.
- Keep Work Tracker and Project Board as separate provider capabilities so GitLab can be added later.
- Preserve deterministic execution guarantees for the control plane: authorization, event/run idempotency, concurrency limits, retries, cancellation, run timeouts, and durable event delivery. In V1, the Lifecycle Agent performs GitHub Work Tracker operations directly through `gh` using repository-scoped credentials; a provider-neutral mediation layer may be introduced in V2.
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
       (Work Tracker reads/writes)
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
- **Run** is one bounded execution of the Lifecycle Agent for a work item. A Run may involve several Skills; a Skill boundary does not by itself require a new Run. A Workflow may span one Run or multiple Runs. The exact policy for deciding when to split continuous work into another Run is described below as a design proposal and remains to be finalized.
- **Container** is the isolated runtime environment for a Run. The Run Worker starts and supervises it; it is not a long-lived container expected to remain active throughout the work item's entire lifecycle. The container is terminated when the Run ends.
- **Skill** is a set of text instructions (typically a `SKILL.md` file) that tells the agent how to approach a kind of work. A Skill is not an agent, executable process, or independently running activity. The agent reads and applies the relevant instructions; the Orchestrator does not start Skills.
- **Lifecycle** is the progression of a work item across multiple Runs and external events. Different Runs may use the same agent profile, but correctness must not depend on sharing a container or hidden in-memory session state.

A small change may be clarified, specified, implemented, and reviewed within one Run when those actions form a coherent execution and do not require waiting for an external response or a fresh execution boundary. A human response, a separate delivery ticket, or a need for a clean independent context may require another Run. Each delivery ticket is implemented in a fresh Run. A later Run reconstructs the necessary context from the issue, comments, repository documentation, tickets, PRs, and other durable artifacts. Session reuse may be an optimization, but it must not be required for correctness.

### Run completion and execution boundaries

`report_completion` means that the agent has finished the work it undertook in the current Run. It does **not** mean that the entire Workflow or Work Item is complete.

The agent should call `report_completion` only when all of the following are true:

- The work undertaken in this Run has reached a stable stopping point.
- Required outputs have been persisted or submitted through the appropriate communication operations.
- Checks that belong to this unit of work have been performed and their results have been reported.
- There are no outstanding tool operations or delegated sub-agent results that the agent still needs to evaluate.
- There is no remaining action that should reasonably be performed in the same Run before handing control back.

The agent must not call `report_completion` merely because it finished reading one Skill or reached the end of one instruction file. If another relevant action can be performed coherently with the same context and checkout, it should normally continue.

A handoff that requires a human response (for example, `request_clarification`, `request_decision`, or `report_blocker`) is a different terminal outcome: the agent transfers control and the Run is stopped/settled as waiting for human input. It must not call `report_completion` after such a handoff. Runtime failure, cancellation, and timeout are also not successful `report_completion` outcomes; they are settled by the Run Worker.

A successful `report_completion` settles only the current Run. It does not automatically tell the Orchestrator to start the next development stage or another Run. A subsequent primary Lifecycle Agent Run is started only in response to a newly admitted external event; the agent has no operation to request a follow-up Run.

### Proposed guidance for splitting work across Runs

Use a continuous-work model with explicit Run boundaries. The Lifecycle Agent decides when the current part of the work has reached a stable stopping point and whether the work should continue in another Run. Run boundaries are not tied to fixed Workflow stages, Skills, or Task Types.

Do not use a fixed rule such as one Skill per Run. Prefer to keep work in the same Run when the next actions are a coherent continuation, use the same checkout and relevant context, do not require an external response, and fit within the configured execution budget.

A new Run may be appropriate:

- when work is handed off and must wait for a human response or decision;
- for a separate, independently executable delivery task;
- when a separate externally-triggered execution is needed for a delivery ticket or another unit of work. For focused work that only needs an independent context, the Lifecycle Agent can use a sub-agent instead of requesting another primary Run.

The agent should not split work solely because one Skill ends and another begins. Sub-agents are the preferred first option for focused independent analysis within a Run; a new primary Run is appropriate when a separate execution boundary is actually needed.

### Orchestrator responsibilities that remain deterministic

- Validate that an incoming event is eligible for the relevant work item.
- Enforce author permissions and other authorization rules.
- Deduplicate events and agent actions.
- Enforce execution limits and prevent conflicting Runs within the same Workflow.
- For a configured event on a Child Issue, use the parent Work Item reference carried by GithubSync to associate the event with the parent Workflow and emit the event for that Workflow. This is only event correlation/routing: the Orchestrator does not inspect parent/sub-issue graphs or issue dependencies, determine whether a Child Issue is blocked or unblocked, calculate the frontier, or choose a Child Issue for implementation. Closing a Child Issue emits an event for the parent Workflow; it does not close that Workflow.
- Schedule, stop, retry, and time out Runs.
- Persist execution state and correlate events with Workflow, Task, and Run identifiers.
- Validate the Lifecycle Agent's runtime communication operations (completion and handoff) against a fixed tool contract. GitHub Work Tracker commands issued through `gh` are not individually mediated by the Orchestrator in V1; their authority is bounded by the credential's repository permissions and the agent's operating instructions.
- Publish control-plane-originated changes and notifications through Publisher where applicable. Agent-initiated Work Tracker operations in V1 are performed directly by the agent through `gh`, not proxied by the Orchestrator.

### Orchestrator responsibilities proposed for removal

- Choosing the next development Skill or stage after a Run completes.
- Hard-coded command → Task Type → profile routing for lifecycle stages.
- Hard-coded Plan → Implement → Review → Testing transitions.
- Hard-coded branching from review/testing outcomes into the next development stage.
- Board-column transitions that directly select a particular development stage.

In V1, the Lifecycle Agent is allowed to perform GitHub Work Tracker reads and writes directly through the `gh` CLI, using credentials scoped to the configured repositories and the minimum required GitHub permissions. These calls do not pass through the Publisher. The agent still cannot access PostgreSQL or the EventLog directly: completion, handoff, and other runtime interactions use the project's typed communication boundary. The control plane continues to own execution state, event admission, authorization of incoming triggers, concurrency, retries, and cancellation.

### Trigger events, Run input, and context retrieval

The event that wakes the agent and the context the agent needs to do its work are different things.

- The **trigger event** explains why this Run was scheduled. It identifies the event type, source event ID(s), and the affected resource.
- **Run input** carries internal correlation IDs and pointers to the relevant Work Item, related resources, and checkout revision. It is not a preassembled copy of the entire Workflow context.
- The **agent retrieves working context** through `gh` and repository tools: current Issue and discussion, specification, delivery tickets and dependencies, PR and review data, repository documentation, and source code as needed.

Do not copy an entire Issue, comment history, specification, repository documentation, or PR diff into every Run input by default. For a comment-triggered Run, the comment ID and Work Item reference are normally sufficient to let the agent read the current discussion. The full comment body remains in the durable source event; it need not be duplicated in Run input unless exact event-time content is required and cannot otherwise be retrieved.

Run input must preserve **immutable trigger facts** that could be lost or changed before the agent reads the source: for example, the exact PR head SHA that caused a review trigger, a deletion/tombstone fact, or an authorization decision resolved by the Poller. The agent must not be assumed to have direct access to EventLog storage. If the agent needs an event payload that cannot be retrieved from the provider, either pass the minimal required fields in Run input or expose a narrowly scoped event-detail read operation.

The proposed provider-neutral Run input should contain:

| Field | Purpose |
|---|---|
| `workflowId`, `runId` | Internal execution correlation |
| `rootWorkItem` | Root request and discussion |
| `currentWorkItem` | The specific Issue/ticket being handled; equals the root item when work is not decomposed |
| `trigger.events[]` | Source event ID, event type, and resource reference for each event admitted into this Run |
| `trigger.facts` | Only immutable event-time facts that cannot be recovered reliably from the provider |
| `relatedResources` | Relevant PR/ticket references and pinned SHAs, when applicable |
| `checkout` | Repository, selected branch/ref, and starting commit SHA |

The exact JSON schema and the read mechanism for event details remain to be designed. The Run input must not contain a preselected Skill, development stage, or instruction such as "run implement"; selecting the action belongs to the Lifecycle Agent.

### Duplicate delivery and events received during an active Run

The EventLog provides at-least-once delivery. Its event-ID deduplication prevents the same detected source event from being appended more than once, but it does not by itself guarantee that replaying an admitted event cannot create a second Run. Run scheduling therefore needs its own idempotency boundary: persist the source event-to-scheduled-Run relationship atomically with the scheduling state, and enforce uniqueness so redelivery returns the existing result rather than creating another Run.

Initially, allow no more than one active Lifecycle Agent Run per Workflow, even when that Workflow contains multiple Work Items. EventLog is the only durable storage for events, including triggers that arrive while a Workflow has an active Run. A pending trigger is the original EventLog row that has not been acknowledged (`processed_at IS NULL`); it is not copied into a separate pending-events table, queue, repository, or Workflow snapshot. The EventLog row ID is the event's internal identity, and its `workflow_id` column correlates it with the Workflow when known.

Do not hold an EventLog delivery claim open for the entire duration of an agent Run. If a configured trigger arrives while its Workflow has an active Run, defer the same EventLog row in place: release its claim and set `not_before` so it becomes eligible for delivery again later. Deferral is not a delivery failure and must not consume the failure-attempt budget or move the event to dead-letter. The current EventLog schema and claim query already include `not_before`, but the current queue contract has no explicit defer operation; that operation must be added to the existing EventLog rather than implemented as separate storage. Once the Workflow has no active Run, the still-unprocessed EventLog row can be delivered and may schedule the next Run.

A configured event on a Child Issue is correlated to the parent Workflow before it enters this pending-trigger handling. GithubSync supplies the Child Issue reference and its parent Work Item reference; the Orchestrator uses the parent reference only to route the event to the parent Workflow. It does not inspect GitHub's blocking relationships or decide whether the Child Issue is ready.

Examples of configured trigger events received during an active Run:

| Event | Recommended handling |
|---|---|
| An authorized user replies to an outstanding clarification question | Persist the event; process the reply in a subsequent Run after the active Run settles. |
| A configured label or Project Board field changes | Persist the event; the subsequent Run reads the current Work Item and Board state. |
| A linked PR is updated or receives a review | Persist the event and its PR reference; process it in a subsequent Run after the active Run settles. |
| A Child Issue is closed | Route the event to its parent Workflow and persist it as a pending trigger; after the active Run settles, the Lifecycle Agent reads the current tickets and decides what to do next. |

Do not start parallel Runs for different Work Items belonging to the same Workflow. This is a proposed queueing policy, not a claim that the current implementation already has a pending-trigger store. The exact pending-trigger persistence and scheduling mechanics remain to be designed.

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

The upstream Skill composes the grilling and domain-modeling Skills. Both dependencies must be available in the deployed Skill bundle. The agent needs repository read/write access for the documentation work; the current Triage profile is not sufficient for this.

### 4.2 Specification — to-spec

Run after requirements have been settled.

- Explore the current codebase and respect its glossary and ADRs.
- Synthesize the agreed conversation and repository understanding into a specification.
- Identify the important test seams and confirm them with the user.
- Publish the specification to the configured Work Tracker.

This Skill explicitly does not interview the user again. Missing requirements return to the clarification step rather than being silently guessed.

### 4.3 Ticket decomposition — to-tickets

Use only when the change spans multiple fresh contexts or independently deliverable pieces. If the whole change fits into one context, skip ticket decomposition and implement directly.

- Split the specification into narrow, end-to-end vertical slices.
- Give each ticket acceptance criteria and explicit blocking dependencies.
- Present the proposed breakdown to the user and obtain approval before publishing tickets.
- Publish the tickets in dependency order, using native tracker relationships where available.
- Work on the frontier: tickets whose blockers are complete.

Tickets produced by this Skill are agent-ready by construction. They must not be sent through Triage again.

### 4.4 Implementation — implement

Run once per ready ticket, or directly against the specification when no decomposition is needed.

- Implement the requested behavior using TDD where practical.
- Run relevant type checks and tests during implementation, then the full test suite at the end.
- Commit the implementation.
- Invoke the code-review Skill and commit any fixes it identifies.

Therefore, code review is part of the implementation Skill's completion procedure; it is not a separate fixed Orchestrator transition. The upstream code-review Skill uses separate Standards and Spec review sub-agents. Its context/token cost should be measured in this runtime before assuming that exact execution strategy is the only acceptable deployment option.

### 4.5 Optional Skills

- **Triage** is for incoming work that arrived independently of this agent-led process. It is not a mandatory stage and is not run over tickets produced by to-tickets.
- **Retro** is an optional retrospective on an agent session, used to propose improvements to the agent environment and repository guardrails. It is not a mandatory step for every issue.
The specification and, when needed, the approved ticket breakdown provide the inputs for implementation.

## 5. Durable work context

The agent must not depend on an in-memory conversation being alive indefinitely.

The durable context should live in existing project artifacts:

| Information | Durable location |
|---|---|
| Initial request and user discussion | Root Work Tracker item and its comments |
| Confirmed requirements / specification | Published specification linked to the root item |
| Delivery breakdown | Child issues or linked delivery tickets |
| Ticket dependencies | Native blocking relationships where supported |
| Design vocabulary and durable decisions | Repository glossary and ADRs |
| Implementation state | Repository branch, commits, and linked PR |
| Review feedback and decisions | PR reviews/comments and the root/ticket discussion |

A resumed execution may reuse an agent session where configured, but correctness must not depend on hidden session memory. After a restart, the agent must be able to reconstruct the relevant state from the work item, repository, PR, and recorded artifacts.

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

- **Run start:** create or update the working copy from the selected repository ref and record the exact starting commit SHA. A new Run starts from the latest eligible repository revision.
- **During a Run:** the agent reads and edits documentation in its own checkout. Its documentation changes are committed and pushed to its assigned branch; the agent uses `gh` to create or update the associated PR and link the work item as required.
- **After merge:** the merged commit becomes the canonical version. Other active checkouts do not change automatically; subsequent Runs pick up the merged revision when they are created or refreshed.
- **Long-running Runs:** before publishing, check whether the working branch is behind its target branch. Integrate the required upstream changes and resolve conflicts before publication; do not silently overwrite newer documentation.
- **Concurrent edits:** if multiple agents change the same document, normal Git merge/conflict handling applies. A conflict must be resolved explicitly as part of branch integration.

A Run must retain the commit SHA it started from so its decisions and changes can be traced to the exact code and documentation revision it saw. Reusing an existing checkout or agent session must not make its contents implicitly current.

Task dependencies also apply to documentation decisions. If implementation depends on an ADR or other document change that has not yet been merged, the dependent Run must not assume that change is present in the canonical repository. It should wait for the prerequisite change to be merged, or be explicitly given the prerequisite branch/commit and integrate against that exact revision. The dependency should be represented in the work-item relationship rather than relying on agents to discover an unmerged change by chance.

The Orchestrator/Run Worker owns checkout lifecycle and revision tracking: preparing the checkout from the selected ref, recording the starting SHA, refreshing it at defined boundaries, and ensuring the branch is up to date before publication. Agents edit files and use Git directly within their assigned checkout. In V1, they may use `gh` directly for the associated GitHub Work Tracker and PR operations; they do not synchronize files directly with other agent containers.


### Retrieval and RAG

A vector RAG system is not required initially.

The deployed agent already checks out the repository. It can start with ordinary repository navigation and search: read the root README and glossary, inspect the documentation index, use filename/text search (for example `rg`), then open the relevant ADRs and technical documents. This keeps retrieval current with the checked-out commit and avoids a second index that can become stale.

Add a retrieval service only when there is a measured discovery problem, for example when the agent must search across many repositories and external knowledge sources (Wiki, Issues, manuals), or lexical search repeatedly misses relevant documents. Start with indexed full-text search; add hybrid keyword/vector retrieval if evaluations show that semantic retrieval improves recall. Any future index should return source paths/URLs and revision metadata, enforce the source permissions, and be refreshed when source content changes. Code navigation should continue to use repository search, language servers, and symbol-aware tools rather than treating embeddings as a replacement for source-code navigation. RAG introduces indexing, chunking, latency, token, and access-control concerns, so it should solve a demonstrated retrieval problem rather than be a prerequisite. [RAG overview and trade-offs](https://learn.microsoft.com/en-us/azure/ai-studio/concepts/retrieval-augmented-generation)

The current `GLOSSARY.md` describes the existing fixed Flow/Plan pipeline. Before the new lifecycle agent relies on it, its terms must be reviewed and updated to match the accepted agent-directed model. Until then, it is existing documentation to reconcile, not an authoritative description of the proposed target.

## 6. External event configuration

Declarative configuration defines which external events wake the agent; it does not define the development lifecycle.

Configuration should declare **which external events wake the agent**, for example:

- A new work item is created in a configured repository or project.
- An authorized user posts a supported command or replies to an outstanding question.
- A configured label or Project Board field changes.
- A Child Issue is closed; the event wakes the parent Workflow, not a separate Workflow for the Child Issue.
- A linked PR is updated or receives a review.

A matched trigger starts an agent turn with the event and references to the affected work item. It does **not** prescribe a particular Skill or Task Type. The agent decides what to do after inspecting the current state.

The configuration should therefore not contain a workflow graph with internal transitions, guards, or a fixed list of next-stage actions. A genuinely new external event source or filter may require code support; composing supported trigger conditions should be configuration.

Illustrative distinction:

| Declarative trigger | Agent decision |
|---|---|
| An authorized reply was added to the root issue | Resume the open clarification and decide whether requirements are now settled |
| A configured new issue arrived | Decide whether to triage it or start requirements discovery |
| A delivery ticket became unblocked | Read its acceptance criteria and decide whether it is ready to implement |
| A PR received new commits or review feedback | Inspect the PR and decide whether to review, fix, ask for a decision, or take another supported action |

The current auto_plan / auto_code / auto_fix / auto_review configuration is stage routing, not just event subscription. Under this proposal those direct stage mappings are removed or replaced with wake-up conditions.

Trigger authorization must remain explicit. User commands already carry the Poller's resolved author permission. The current item snapshot exposes the full label set, but does not by itself identify who changed a label; label-based actions that require actor authorization need a reliable actor source.

## 7. Work Tracker and Project Board

Keep these as separate provider capabilities.

- **Work Tracker** stores requests, specifications, delivery tickets, comments, labels, and dependency relationships.
- **Project Board** provides the human-facing overview of work and its current status.
- GitHub Issues and Projects V2 are the first providers. Provider-specific IDs and fields stay inside adapters; GitLab Issues and Issue Boards remain a future provider option.

### Work-item structure

| Artifact | Purpose |
|---|---|
| Root issue | Captures the overall request and conversation |
| Specification | Records the agreed behavior and implementation decisions |
| Child delivery issue | Describes one independently verifiable implementation slice |
| Blocking relationship | Says which delivery tickets must finish first |
| Pull Request | Contains the implementation and review history |

The original request and the delivery tickets are tracker work items. Workflow, Task, and Run remain internal execution records; they must not be confused with the ticket graph.

The Lifecycle Agent uses the selected `to-tickets` Skill and GitHub issue-tracker instruction to create and inspect native Parent / Sub-issue and blocking relationships. Those relationships remain in GitHub as the source of truth. The Orchestrator does not interpret them: it does not inspect blockers, calculate which tickets are unblocked, or select the next ticket. For a configured Child Issue event, GithubSync supplies its parent reference and the Orchestrator only routes/emits that event for the parent Workflow.

### Board proposal

Keep a simple human-facing board:

**Backlog → Clarifying → Todo → Active → Verifying → Done**

A board column describes the state of a **work item**, not the Skill instructions currently being applied. There is deliberately no one-to-one mapping between columns and Skills. Skills are instruction sets the agent may use; the board is a progress projection for people. The agent may apply multiple Skills during one Run, and the same column can contain work handled using different Skills.

| Board column | Meaning for the work item | Skills / activity normally associated with it |
|---|---|---|
| **Backlog** | Newly received work that has not yet been assessed or accepted for delivery | Usually no development Skill yet. **Triage** may be used for work arriving independently of the agent-led lifecycle |
| **Clarifying** | The intended behavior, scope, or implementation specification is still being established | **grill-with-docs** clarifies requirements and decisions; **to-spec** records the agreed specification; **to-tickets** prepares and gets approval for a multi-ticket breakdown |
| **Todo** | Scope is agreed and the work is ready to implement, but implementation has not started | No Skill needs to be running. A delivery ticket is Todo when its prerequisites are complete and it is available to be picked up |
| **Active** | Implementation is in progress | **implement**, including its TDD, local test, and code-review steps. Review findings that require code changes remain Active while the implementation is fixed |
| **Verifying** | A candidate result exists and is being checked before acceptance/integration | CI, PR checks, required integration or acceptance tests, and any required human acceptance. A failed check that needs code changes returns the item to Active; a newly discovered requirements gap returns it to Clarifying |
| **Done** | The agreed result has passed required verification and is complete | No development Skill is running. For code changes, the default completion point is the merged PR; for work that does not produce a PR, it is accepted delivery of the agreed artifact |

This gives the following normal path for a single work item:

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
Active      -- implement (TDD + code-review)
   |
   | candidate result submitted
   v
Verifying   -- CI / required acceptance checks
   |
   | checks pass and result is integrated
   v
Done
~~~

If a feature is decomposed into delivery tickets, the root issue is the umbrella for the request, discussion, and specification. The board should show the **delivery tickets** as the executable work items, rather than duplicating the parent request as another implementation card. Each child ticket enters Todo when its blockers are complete, then moves independently through Active, Verifying, and Done. The parent is complete when all its delivery tickets and the overall acceptance requirements are complete. If the work does not need decomposition, the root issue itself is the work item and follows the full board path.

A board transition does not directly invoke a named Skill. External events may wake the agent, but after reading the work item and its artifacts the agent decides what action is appropriate. Likewise, a Skill invocation does not automatically imply a board move: the item moves when its work state changes. Backward movement is valid when clarification, implementation, or verification exposes a gap. A Run retry does not move a card by itself.

### Labels

Keep labels separate from board columns.

- Category: bug, enhancement.
- Intake/terminal triage: needs-triage, wontfix.
- Current next action: needs-info, needs-approval, ready-for-human, ready-for-agent.

There must be exactly one current next-action label at a time. Replace it when the required response or responsible actor changes. These labels can be relevant at any board stage; they do not map one-to-one to columns or Skill names. needs-approval is a project-specific extension; the other names are based on Matt Pocock's triage vocabulary.

A label can be configured as an event trigger, but the label itself does not encode a transition to a particular Skill.

## 8. Required adaptations for a deployable agent

The Skills are instruction files, not a complete hosted workflow service. The current runtime already provides agent containers, sessions, tools, event delivery, and publication, but several integrations need adapting:

| Area | Existing capability | Required adaptation |
|---|---|---|
| Skill loading | Agent profiles already bundle local Skills | Pin the selected upstream Skill instructions and dependencies into the Lifecycle Agent image; provide a supported way for the agent to discover/load referenced instructions |
| Repository access | Coder and Tech Lead have repository access; Triage is intentionally repository-free | The lifecycle agent needs repository access for grill-with-docs, to-spec, and implementation |
| Work Tracker tools | Current agents use a limited set of GitHub/MCP and communication tools | In V1, provide the Lifecycle Agent with the `gh` CLI and repository-scoped credentials for direct Work Tracker reads and writes. Use the Matt Pocock GitHub issue-tracker instruction as the initial operating guide, adapted to the configured target repository |
| Ticket creation | Current communication tools do not expose the full to-tickets publication flow | In V1, create child issues and native blocking relationships directly with `gh` following the issue-tracker instruction; do not build a parallel set of stage-specific publication tools |
| Labels and board | Current project synchronization reads board state; Publisher has a limited publication vocabulary | In V1, the agent may use `gh` for supported issue/PR labels and Project operations where the configured credentials and CLI support them. Keep control-plane-originated notifications/publications separate |
| Agent actions | Current communication tools report a fixed set of stage-specific outcomes | Retain a small runtime communication contract for completion, handoff, continuation, and other execution control; do not use it as a duplicate Work Tracker API |
| Skill composition | Some upstream Skills call a host-specific Skill tool | Adapt invocation to the deployed Pi runtime or load the referenced Skill instructions in a compatible way |

The selected Skills should be pinned and packaged with the deployed agent rather than downloaded at runtime. Start with the Matt Pocock lifecycle; do not install the whole Superpowers workflow alongside it. Add individual skills from another library only where a concrete gap is identified, and evaluate their cost in actual runs.

For V1 GitHub issue-tracker operations, use the upstream [GitHub issue-tracker instruction](https://github.com/mattpocock/skills/blob/main/skills/engineering/setup-matt-pocock-skills/issue-tracker-github.md) as the initial operating guide. Adapt its repository safety checks and conventions to the configured repository; the agent must verify the target repository before creating issues and must never create project issues in the upstream Skills repository. V1 intentionally gives the agent direct `gh` access rather than introducing a project-owned Work Tracker tool layer.

A provider-neutral Work Tracker adapter may be considered for V2 if GitLab support or stronger centralized mutation controls justify the additional abstraction. It is not a V1 prerequisite.

## 9. Decisions established by this proposal

1. **Agent ownership:** use one general Lifecycle Agent profile with a shared Skill bundle for requirements discovery, specification, ticket decomposition, implementation, review, and verification. Do not create a separate primary profile or Orchestrator Task Type for every Skill.
2. **Sub-agents:** recommend sub-agents for focused independent work, parallel analysis, and additional review perspectives. They are supporting executions delegated by the Lifecycle Agent, not mandatory Workflow stages.
3. **Skill semantics:** a Skill is a text instruction set (typically `SKILL.md`), not an agent, process, or independently executing activity. The Lifecycle Agent reads and applies the relevant instructions.
4. **Run/Skill relationship and splitting policy:** one Run may use multiple Skills. A Skill boundary does not automatically create a Run boundary. A Workflow may span one or multiple Runs. Use a continuous-work model with explicit Run boundaries: the Lifecycle Agent decides when the current part of the work is complete and whether another Run is needed. Boundaries are not tied to fixed Workflow stages, Skills, or Task Types. A new Run may be appropriate for a human handoff, a separate independently executable task, a clean execution context, or an explicit follow-up request from the Lifecycle Agent.
5. **Trigger semantics:** external events wake the Lifecycle Agent; they do not map directly to a Skill, stage, Task Type, or primary profile.
6. **Context ownership:** Run input carries IDs, resource references, trigger references, and necessary immutable event-time facts. The agent retrieves current working context through read tools; Orchestrator does not assemble a full context snapshot.
7. **Event idempotency:** duplicate source events must not create duplicate Runs. EventLog ingestion deduplication is necessary but not sufficient; orchestration must make source-event admission and Run scheduling idempotent.
8. **Initial concurrency:** allow no more than one active Lifecycle Agent Run per Workflow, including when it contains multiple Work Items. Events for any Work Item in that Workflow are durably retained as pending triggers and considered after the active Run settles.
9. **Child Issue event routing:** configured events on Child Issues are routed to their parent Workflow using the parent Work Item reference supplied by GithubSync. The Orchestrator only correlates and emits the event for the parent Workflow. It does not inspect blocking dependencies, determine readiness, calculate the `to-tickets` frontier, or select a Child Issue. Closing a Child Issue does not close the parent Workflow.
10. **Event storage:** EventLog is the only durable storage for source and Workflow-scoped events, including events waiting behind an active Run. A pending event is its original unprocessed EventLog row (`processed_at IS NULL`); there is no separate PendingEvents table, queue, repository, or Workflow snapshot. Deferred delivery uses the existing EventLog row and its `not_before` column; the EventLog contract must expose deferral without treating it as a failed delivery.
11. **Primary Run initiation:** only configured external events can initiate a new primary Lifecycle Agent Run. The Lifecycle Agent cannot request a follow-up primary Run. The agent uses sub-agents for delegated work that needs an independent context or parallel execution; these do not create additional primary Runs for the Workflow.
12. **V1 GitHub access:** the Lifecycle Agent uses the `gh` CLI directly for GitHub Work Tracker operations, including the reads and writes needed by the selected Skills. The agent receives credentials scoped to the configured repositories and minimum required GitHub permissions. These Work Tracker operations bypass Publisher; the control plane does not proxy each agent-issued GitHub command. The GitHub issue-tracker instruction from Matt Pocock's Skills repository is the initial operating guide, adapted to the target repository. Repository safety checks are mandatory. A provider-neutral Work Tracker layer is a possible V2 enhancement, not part of V1.

## 10. Design decisions still to finalize

1. **Terminal operation contract:** align `report_completion` and handoff tools. `report_completion` is only for successful completion of the current Run; clarification/blocker/decision handoffs terminate the Run without a subsequent `report_completion`. Define whether an explicit yielded/continuation outcome is needed.
2. **V2 Work Tracker abstraction:** consider introducing a provider-neutral Work Tracker tool/API layer if GitLab support or stronger centralized write controls justify it. This is not required for V1; V1 uses direct `gh` from the Lifecycle Agent.
3. **Pending-event policy:** EventLog is the sole storage; pending events remain as unprocessed EventLog rows and are deferred in place while their Workflow has an active Run. Finalize how multiple rows for one Workflow are consumed (separate Runs versus one Run admitted from a batch of EventLog rows), which event types can be coalesced, and whether any event types invalidate/interrupt a running execution. The EventLog's current queue contract needs an explicit defer operation using `not_before` without counting deferral as delivery failure.
4. **Run input schema:** finalize provider-neutral identifiers for root/current Work Items, event references, immutable trigger facts, related PR/ticket references, checkout branch/ref and starting SHA. Avoid embedding full source objects or a preassembled Workflow context.
5. **Work-item structure:** decide whether the specification lives on the root Issue or as a separate linked artifact; confirm provider-neutral representation of child delivery tickets and blocking dependencies.
6. **Human handoffs and labels:** define how replies, approvals, and manual actions resume work and which next-action label applies. Retain the rule that exactly one current next-action label may be present.
7. **Verification policy:** use implement's TDD, test, and code-review procedure as the default; decide whether any projects require separate acceptance-testing or manual-approval steps.
8. **Skill adaptation and cost:** decide which upstream Skills are included unchanged and which need a Pi-specific adaptation, especially Skill composition and code-review sub-agent use.

## 11. Scope

- Proposal only; no runtime, persistence, agent image, configuration, or provider changes are included.
- The current Orchestrator and agent implementation are not claimed to already support this target lifecycle.
- This proposal does not finalize a JSON schema for event triggers or the revised Workflow/Task/Run data model.
- GitHub is the first provider; GitLab compatibility remains a design constraint, not part of this change.

## References

- [Matt Pocock Skills repository](https://github.com/mattpocock/skills)
- [GitHub issue-tracker instruction](https://github.com/mattpocock/skills/blob/main/skills/engineering/setup-matt-pocock-skills/issue-tracker-github.md)
- [grill-with-docs](https://github.com/mattpocock/skills/blob/main/skills/engineering/grill-with-docs/SKILL.md)
- [grilling](https://github.com/mattpocock/skills/blob/main/skills/productivity/grilling/SKILL.md)
- [domain-modeling](https://github.com/mattpocock/skills/blob/main/skills/engineering/domain-modeling/SKILL.md)
- [to-spec](https://github.com/mattpocock/skills/blob/main/skills/engineering/to-spec/SKILL.md)
- [to-tickets](https://github.com/mattpocock/skills/blob/main/skills/engineering/to-tickets/SKILL.md)
- [implement](https://github.com/mattpocock/skills/blob/main/skills/engineering/implement/SKILL.md)
- [tdd](https://github.com/mattpocock/skills/blob/main/skills/engineering/tdd/SKILL.md)
- [code-review](https://github.com/mattpocock/skills/blob/main/skills/engineering/code-review/SKILL.md)
- [triage](https://github.com/mattpocock/skills/blob/main/skills/engineering/triage/SKILL.md)
- [retro](https://github.com/mattpocock/skills/blob/main/skills/engineering/retro/SKILL.md)
- [Superpowers](https://github.com/obra/superpowers) — not included as a second default workflow
