# The Worker Loop

> One autonomous worker agent (**azh-worker**) per GitHub Issue runs the whole delivery
> loop — requirements, specification, implementation, verification. There is no fixed
> pipeline and no per-stage agent: the worker decides every next step itself, from its
> skills. The control plane around it is a deterministic execution supervisor
> ([../orchestrator.md](../orchestrator.md)). The events that drive the loop are in
> [events.md](events.md), the tools in [tools.md](tools.md). Design decision:
> [../adr/0007-one-worker-agent-per-issue-no-project-tracking.md](../adr/0007-one-worker-agent-per-issue-no-project-tracking.md).

## The loop

```mermaid
flowchart TD
    U["User: @bot /start<br/>(the Issue body is the request)"] --> A["Orchestrator: admission<br/>authorization · one active Run · Workflow status"]
    A -->|"run_scheduled"| W["azh-worker Run<br/>reads the Issue, decides the next step"]

    W --> G["grill-with-docs skill<br/>clarify requirements with the User"]
    G -->|"request_clarification"| P1["Workflow → waiting_for_human<br/>awaiting-user overlay label"]
    P1 -->|"@bot /resume &lt;answer&gt;<br/>session continues"| W

    W --> S["to-spec skill<br/>write the Spec"]
    S -->|"submit_specs"| SP["Orchestrator publishes the Spec<br/>as an issue comment"]
    SP -->|"require_spec_approval: on"| P2["Workflow → waiting_for_human<br/>user decision requested"]
    P2 -->|"@bot /resume &lt;decision&gt;"| W

    W --> I["implement skill<br/>TDD · typecheck · tests · commit"]
    I -->|"report_progress"| L["Status label on the Issue<br/>(grilling / writing-spec / implementing / delivered)"]
    I -->|"submit_pr_description + report_completion"| PR["Orchestrator creates the PR<br/>Workflow → delivered"]

    PR --> R["Human review on the PR"]
    R -->|"review_added while idle"| W
    R -->|"@bot /resume &lt;feedback&gt;"| W

    W -->|"request_decision / report_blocker /<br/>report_env_issue"| P1
```

Every pass of the loop is a **Run** on the one **Workflow** (GLOSSARY): the worker reads the
Issue, picks the skill its current work calls for, and answers *what should happen
next?* itself. The control plane answers *is this allowed, and how is it executed
reliably?* — admission, one active Run, retries, timeouts, cancellation, publication.

## The three commands

Exactly three commands wake the worker; nothing else ever starts a Run from a user
action. Grammar, author permission and the trailing text travel in the `user_command`
payload; parsing lives in GithubSync alone.

| Command | Semantics |
|---|---|
| `/start` | Begins the loop on an Issue (the Issue body is the request). Refused while a Run is active or the Workflow is `waiting_for_human`; a `delivered`, `cancelled` or `closed` Workflow starts a fresh round |
| `/stop` | Cancels the Workflow: the active Run is stopped, no retry, status → `cancelled` |
| `/resume <text>` | The only release from `waiting_for_human`; the trailing text reaches the worker verbatim in the next Run, which continues the persisted pi session |

## Wake rules

Only admitted commands and the review wake reach the worker (details in
[events.md](events.md) and [../orchestrator.md](../orchestrator.md)):

| Incoming change | Effect |
|---|---|
| Issue created, edited, ordinary comments, label changes | Nothing — never queued, never deferred |
| Issue closed | Workflow → `closed`; in-flight Run stopped; nothing woken |
| `pr_updated` (new commits on the PR) | Never wakes the worker — pushes are the worker's own doing; the commit only pins the revision a review-feedback Run reviews |
| `review_added` on the linked PR | Wakes the worker **only when the Workflow is idle** (`delivered` or `waiting_for_human`, no active Run) as a resume-like Run pinned to the PR and its revision; while a Run is active, reviews are ignored — feedback goes through `@bot /resume` |
| Failed Run | Auto-retry (new Run, fresh session) up to the retry budget, then the Workflow parks `waiting_for_human` and the User is notified (one exception parks silently: a missing agent image — the notification would be pure noise) |

## Workflow statuses

| Status | Meaning |
|---|---|
| `working` | a Run is active |
| `waiting_for_human` | paused for exactly one user reply (escalation, decision, or retry budget spent) |
| `delivered` | the PR is published |
| `cancelled` | the User ran `/stop` |
| `closed` | the Issue is closed |

## Status labels

The User's visibility signal: a fixed label vocabulary
(`grilling` / `writing-spec` / `implementing` / `delivered`) set by the worker's
`report_progress(status, note?)` calls. A status switch removes the other vocabulary
labels, so the Issue shows one current status; the `awaiting-user` overlay is applied
whenever the Workflow parks and removed on release. Labels are published by the
Orchestrator, never by the worker (publication rule).

## Rules that hold across the loop

1. **Publication** — the worker never writes to GitHub; the Orchestrator publishes the
   Spec, progress notes, status labels, and the PR. The single exception is code
   delivery: the worker pushes its working branch via `git push` (ADR-0001).
2. **Completion** — every Run ends with `report_completion()` (no parameters); a Run
   that ends without it has failed ([tools.md](tools.md)).
3. **Resume** — every `waiting_for_human` state is released by exactly one user event:
   `@bot /resume` with the reply as trailing text ([events.md](events.md)); the loop
   continues as a new Run with the same persisted session.
4. **Escalation** — four escalation tools share one shape (what happened, context,
   options → resume on the user's reply); see [tools.md](tools.md).

## Reconstructing the acceptance scenario

A user comments `@bot /start` on an Issue → the worker grills unclear requirements
(label `grilling`, clarification comment) → the user answers with `@bot /resume <text>`
→ the worker publishes the Spec as an issue comment (`writing-spec`; with
`require_spec_approval` on, it pauses for the user's decision, settled by `/resume`)
→ the worker implements with tests and self-review (`implementing`) → pushes its
branch, hands over the PR description → the Orchestrator creates the PR and the
Workflow is `delivered` → a review comment on the PR wakes the idle worker to address
feedback → `/stop` cancels at any point; `/start` after delivery opens a second round.
