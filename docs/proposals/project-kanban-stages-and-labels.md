# Proposal: agent-directed development lifecycle and tracker model

> **Status: proposal for discussion. No runtime or persistence changes are included.**
>
> This proposal describes an agent-directed development lifecycle for a deployable agent that carries a software change from requirements discovery through implementation and verification, while the existing control plane remains responsible for reliable execution.

## 1. Goals

- Make the agent, guided by Skills, responsible for deciding what development step is needed next.
- Use Matt Pocock's engineering Skills as the primary lifecycle foundation, adapting their local-agent assumptions to this deployed runtime.
- Keep GitHub Issues and Projects V2 as the first Work Tracker and Project Board providers.
- Keep Work Tracker and Project Board as separate provider capabilities so GitLab can be added later.
- Preserve deterministic execution guarantees: authorization, idempotency, concurrency limits, retries, cancellation, run timeouts, durable event delivery, and controlled publication.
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
| Publisher | Performs GitHub writes through the existing publication path; the Coder's branch push remains the documented exception |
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
     Existing communication boundary
       (typed, validated operations)
              |
       +------+------------------+
       |                         |
       v                         v
   Publisher                 EventLog
   GitHub writes             state / run events
       |
       v
     GitHub
~~~

The agent answers **what should happen next?** The control plane answers **is this operation allowed, and how is it executed reliably?**

### Agent, Run, and container boundaries

These are separate concepts and must not be treated as interchangeable:

- **Agent profile** defines the reusable agent configuration: model, tools, instructions, and the available Skill bundle. The same lifecycle profile can be used across many Runs.
- **Run** is one bounded execution attempt for a work item. The agent reads the current durable state, performs the work needed for that invocation, reports its results, and then the Run ends.
- **Container** is the isolated runtime environment for a Run. The Run Worker starts and supervises it; it is not a long-lived container expected to remain active throughout the work item's entire lifecycle. The container is terminated when the Run ends.
- **Skill** is an activity/instruction set the agent can invoke within a Run. A Run may execute one or more Skills; Skill boundaries do not have to coincide with Run boundaries.
- **Lifecycle** is the progression of a work item across multiple Runs and events. Different Runs may use the same agent profile, but they do not depend on sharing a container or hidden in-memory session state.

For example, requirements discovery, specification, ticket creation, implementation, and a later implementation fix may each happen in separate Runs. A later Run reconstructs the necessary context from the issue, comments, repository documentation, tickets, PRs, and other durable artifacts. Session reuse may be an optimization, but it must not be required for correctness.

### Orchestrator responsibilities that remain deterministic

- Validate that an incoming event is eligible for the relevant work item.
- Enforce author permissions and other authorization rules.
- Deduplicate events and agent actions.
- Enforce execution limits and prevent conflicting Runs for the same work item.
- Schedule, stop, retry, and time out Runs.
- Persist execution state and correlate events with Workflow, Task, and Run identifiers.
- Validate agent-requested operations against a fixed tool contract.
- Publish external changes through Publisher and handle publication retries.

### Orchestrator responsibilities proposed for removal

- Choosing the next development Skill or stage after a Run completes.
- Hard-coded command → Task Type → profile routing for lifecycle stages.
- Hard-coded Plan → Implement → Review → Testing transitions.
- Hard-coded branching from review/testing outcomes into the next development stage.
- Board-column transitions that directly select a particular development stage.

This does not mean that the agent can execute arbitrary code against PostgreSQL or write directly to GitHub. It requests supported operations through communication tools; the control plane validates and performs them.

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

The agent selects these Skills based on the state of the request. They are not separate hard-coded Orchestrator stages.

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
- **During a Run:** the agent reads and edits documentation in its own checkout. Its documentation changes are committed and published through the same branch and PR process as code changes.
- **After merge:** the merged commit becomes the canonical version. Other active checkouts do not change automatically; subsequent Runs pick up the merged revision when they are created or refreshed.
- **Long-running Runs:** before publishing, check whether the working branch is behind its target branch. Integrate the required upstream changes and resolve conflicts before publication; do not silently overwrite newer documentation.
- **Concurrent edits:** if multiple agents change the same document, normal Git merge/conflict handling applies. A conflict must be resolved explicitly as part of branch integration.

A Run must retain the commit SHA it started from so its decisions and changes can be traced to the exact code and documentation revision it saw. Reusing an existing checkout or agent session must not make its contents implicitly current.

Task dependencies also apply to documentation decisions. If implementation depends on an ADR or other document change that has not yet been merged, the dependent Run must not assume that change is present in the canonical repository. It should wait for the prerequisite change to be merged, or be explicitly given the prerequisite branch/commit and integrate against that exact revision. The dependency should be represented in the work-item relationship rather than relying on agents to discover an unmerged change by chance.

The Orchestrator/Run Worker owns checkout lifecycle and revision tracking: preparing the checkout from the selected ref, recording the starting SHA, refreshing it at defined boundaries, and ensuring the branch is up to date before publication. Agents continue to edit files and request supported Git/publication operations through the existing communication boundary; they do not synchronize files directly with other agent containers.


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

### Board proposal

Keep a simple human-facing board:

**Backlog → Clarifying → Todo → Active → Verifying → Done**

A board column describes the state of a **work item**, not the Skill currently executing. There is deliberately no one-to-one mapping between columns and Skills. Skills are activities the agent may invoke; the board is a progress projection for people. A Skill can run more than once, and the same column can contain work being handled by different Skills.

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
| Skill loading | Agent profiles already bundle local Skills | Pin the selected upstream Skills and all referenced dependencies into the agent image; provide a supported way for one Skill to invoke another |
| Repository access | Coder and Tech Lead have repository access; Triage is intentionally repository-free | The lifecycle agent needs repository access for grill-with-docs, to-spec, and implementation |
| Tracker reads | Agents can read issues, comments, PRs, and diffs through GitHub tools | Provide a consistent Work Tracker contract rather than depending on a local gh CLI setup |
| Ticket creation | Current communication tools do not expose the full to-tickets publication flow | Add validated operations to create/update child issues and their blocking relationships |
| Labels and board | Current project synchronization reads board state; Publisher has a limited publication vocabulary | Add the required label/board operations through Publisher, not direct agent GitHub writes |
| Agent actions | Current communication tools report a fixed set of stage-specific outcomes | Extend the typed operation contract for agent-requested work-item changes and execution requests |
| Skill composition | Some upstream Skills call a host-specific Skill tool | Adapt invocation to the deployed Pi runtime or load the referenced Skill instructions in a compatible way |

The selected Skills should be pinned and packaged with the deployed agent rather than downloaded at runtime. Start with the Matt Pocock lifecycle; do not install the whole Superpowers workflow alongside it. Add individual skills from another library only where a concrete gap is identified, and evaluate their cost in actual runs.

## 9. Decisions to settle before implementation

1. **Agent ownership:** use one general lifecycle agent profile with a shared Skill bundle, rather than one Orchestrator Task Type/profile for every Skill. Specialized sub-agents may still be used inside a Skill when justified.
2. **Trigger contract:** which external events wake the agent, which are configurable, and which user/label changes require actor authorization?
3. **Work-item structure:** store the specification on the root issue or as a separate linked item; represent delivery tickets as GitHub sub-issues with native blocking relationships.
4. **Agent execution boundaries:** one active agent execution per work item initially, with each delivery ticket implemented in a fresh Run; decide later whether independent unblocked tickets may execute concurrently.
5. **Human handoffs:** define when the agent applies each next-action label and how replies, approvals, and manual actions resume work. An item can have only one current next-action label; replace it when the required response or responsible actor changes.
6. **Verification policy:** use implement's TDD, test, and code-review procedure as the default; decide whether any projects require a separate acceptance-testing or manual-approval step.
7. **Skill adaptation and cost:** decide which upstream Skills are included unchanged and which need a Pi-specific adaptation, especially nested Skill invocation and code-review sub-agents.

## 10. Scope

- Proposal only; no runtime, persistence, agent image, configuration, or provider changes are included.
- The current Orchestrator and agent implementation are not claimed to already support this target lifecycle.
- This proposal does not finalize a JSON schema for event triggers or the revised Workflow/Task/Run data model.
- GitHub is the first provider; GitLab compatibility remains a design constraint, not part of this change.

## References

- [Matt Pocock Skills repository](https://github.com/mattpocock/skills)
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
