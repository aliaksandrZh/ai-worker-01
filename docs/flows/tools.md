# Agent Tools

> **Status: contract.** The worker loop's tool set is fixed by ADR-0007 (one worker
> profile) and ADR-0008 (agent-direct GitHub access): **seven communication signals**,
> no read tools. The machine declaration of the catalog (names, carriers, field specs)
> is [`agents/_runtime/tools.json`](../../agents/_runtime/tools.json); the six markers
> are the Runtime Bridge's `tool`-route vocabulary (see
> [../run-worker.md](../run-worker.md)) — the Bridge observes each completed call and
> turns it into exactly one event; `report_completion` is terminal-only (the settle
> callback, never a `tool` callback).
>
> The worker communicates with the Orchestrator / User **only through tools and its own
> GitHub writes**. There is one profile — **azh-worker** — and its `agent.json` `tools`
> array is the availability gate; a tool absent there never routes.
>
> **The reverse direction is not a tool.** The Orchestrator reacts to events
> ([events.md](events.md)): an `@bot /resume` reply or the review wake resumes the loop
> as a **new Run** — there is no "receive" tool.
>
> **Publication rule.** The worker publishes everything except Status labels itself,
> through the `gh` CLI, with the one repo-scoped write PAT it already holds for
> `git push` ([ADR-0008](../adr/0008-agent-direct-github-access.md)): its comments and
> the Pull Request with its description are its own writes. The Orchestrator keeps
> exactly two write kinds — Status labels and system notifications
> ([../publisher.md](../publisher.md)).
>
> **Content rule.** *When to report progress, what to post before which signal, and
> read-before-write* is the behavioral contract living in the worker profile's system
> prompt (`agents/azh-worker/APPEND_SYSTEM.md`) — not in this document. In brief:
> `report_progress(status)` on every loop transition; content posts via `gh` before the
> corresponding signal; the marker carries the posted comment's URL; own comments are
> re-read before posting again.
>
> **Completion rule.** Every Run ends with a call to `report_completion` — a
> parameterless signal that the Run's work is done. The Orchestrator validates it: a Run
> that ends without it has failed. The signals carry no content payloads;
> `report_completion` only marks the end.
>
> **Event rule.** Every communication tool call produces exactly one Orchestrator event
> (tool → event mapping in [events.md](events.md)); the Orchestrator reacts only to
> events.
>
> **Out of scope:** file operations (read / search / edit / write), `git push`, the
> `gh` CLI itself, and building the project / running tests are built-in agent
> capabilities — none belongs to this tool list.

## The seven signals (worker → Orchestrator)

Each signal moves the loop; none publishes content. The user-visible content is the
agent's own `gh` comment (or the PR it created) — posted before the call.

### `report_progress`
- **Purpose:** Report where the work stands before a state transition. The Orchestrator
  sets the Status label on the issue from the fixed vocabulary (`grilling` /
  `writing-spec` / `implementing` / `verifying` / `delivered`) — the label is the whole visible
  contract; a switch removes the other vocabulary labels. The status must be one of the
  vocabulary values — the worker never invents labels (an unknown status is logged and
  dropped). There is no note field: notes are ordinary comments the worker posts itself.
- **Signature:** `report_progress(status) → void`
- **Effect:** the Status label; nothing else.

### `report_pr_creation`
- **Purpose:** Report the Pull Request the worker created itself (delivery is
  agent-direct: push the branch, create the PR with its own description via `gh`, then
  report it). The Orchestrator validates the URL structurally — it must parse to the
  Workflow's owner/repo — and records the PR number as the Workflow's head PR; when the
  Run completes, the Workflow delivers. This call writes nothing to GitHub — the PR
  already exists; the URL is the signal. A URL that does not match the Workflow's
  repository is logged and dropped, never recorded.
- **Signature:** `report_pr_creation(prUrl) → void`
- **Effect:** records the head-PR pointer; delivery keys on the Run's completion.

### `report_completion`
- **Purpose:** Explicit, parameterless signal that the Run's work is done — the
  mandatory final call of every Run; the Orchestrator validates it (a Run that ends
  without it has failed). Its observed call is the terminal completion callback (the
  settle mandate), not a payload event.
- **Signature:** `report_completion() → void`
- **Effect:** settles the Run; run completion then delivers or parks.

### `request_clarification`
- **Purpose:** Ask the User for missing information (a grilling question, a requirement
  gap). Post the question yourself as an issue comment via `gh`, then call this with the
  posted comment's URL — your comment is the user-visible question; the Orchestrator
  only parks. Parks the Workflow until an `@bot /resume` reply starts the next Run.
- **Signature:** `request_clarification(commentUrl?) → void`
- **Effect:** `waiting_for_human`; no publication.

### `request_decision`
- **Purpose:** Escalate a choice that cannot be made without user input (e.g. the
  spec-approval decision). Post the decision request yourself via `gh`, then call this
  with its URL. Parks until an `@bot /resume` reply — the plain-text answer **is** the
  decision; there is no approve/changes grammar.
- **Signature:** `request_decision(commentUrl?) → void`
- **Effect:** `waiting_for_human`; no publication.

### `report_blocker`
- **Purpose:** Report a blocker the worker cannot resolve independently: cause, context,
  and possible solutions — posted as the worker's own comment first, its URL carried
  here. Parks until an `@bot /resume` reply.
- **Signature:** `report_blocker(commentUrl?) → void`
- **Effect:** `waiting_for_human`; no publication.

### `report_env_issue`
- **Purpose:** Report an environment or access problem blocking execution (missing
  credentials, broken toolchain) — posted as the worker's own comment first, its URL
  carried here. Parks until an `@bot /resume` reply after the User restores the
  environment.
- **Signature:** `report_env_issue(commentUrl?) → void`
- **Effect:** `waiting_for_human`; no publication.

The `commentUrl?` pointers are recorded on the events only — a Workflow pointer with no
consumer yet, the hook for a later delivery channel ([events.md](events.md)).

## Escalation pattern

`request_clarification`, `request_decision`, `report_blocker` and `report_env_issue`
share one shape — *post the comment via `gh`, then the marker with its URL → the loop
parks and resumes on the user's `/resume` reply* — but they are deliberately four
separate tools, not one:

- **Clarifications** (`request_clarification`) ask for missing information;
  **decisions** (`request_decision`) hand the User a choice; **blockers**
  (`report_blocker`) report an impasse; `report_env_issue` reports a broken
  environment.
- The distinct names carry distinct typed events ([events.md](events.md)), so the
  Orchestrator routes each escalation class separately while the release rule stays
  one: `/resume`.

## Tool availability per profile

One profile — `azh-worker` (GLOSSARY); the PoC per-stage profiles are deleted. The
`agents/azh-worker/agent.json` `tools` array is the gate:

| Tool | azh-worker |
|---|:---:|
| `request_clarification` | ✅ |
| `request_decision` | ✅ |
| `report_blocker` | ✅ |
| `report_env_issue` | ✅ |
| `report_progress` | ✅ |
| `report_pr_creation` | ✅ |
| `report_completion` | ✅ |

The **stub** profile (`agents/stub/`) is the pipeline-test fake: it carries the same
seven-signal vocabulary, scripted by scenario levers (`STUB_BEHAVIOR`,
`STUB_SPEC_APPROVAL`), and is test-only.
