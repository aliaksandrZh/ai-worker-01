# Agent Tools

> **Status: contract.** The worker loop's tool set is fixed by ADR-0007: eight
> communication tools plus two read tools. The machine declaration of the catalog
> (names, carriers, field specs) is
> [`agents/_runtime/tools.json`](../../agents/_runtime/tools.json); the ten names are the
> Runtime Bridge's `tool`-route vocabulary (see
> [../run-worker.md](../run-worker.md)): the Bridge observes each completed call and
> turns it into exactly one event.
>
> The worker communicates with the Orchestrator / User **only through tools**. There is
> one profile — **azh-worker** — and its `agent.json` `tools` array is the availability
> gate; a tool absent there never routes.
>
> **The reverse direction is not a tool.** The Orchestrator reacts to events
> ([events.md](events.md)): an `@bot /resume` reply or the review wake resumes the loop
> as a **new Run** — there is no "receive" tool.
>
> **Publication rule.** The worker never writes to GitHub directly. Every artifact it
> produces (the Spec, progress notes, the Pull Request itself) is published to GitHub by
> the Orchestrator; the worker only signals it through a communication tool.
>
> **Code delivery carve-out.** The working branch is the single exception: the worker
> alone holds the workspace, so it delivers the branch itself via `git push` (git
> protocol, not the GitHub API) with a repo-scoped, contents-only write credential. The
> PR entity itself is still created/updated by the Orchestrator after `run_completed` —
> a PR cannot exist before its head branch.
>
> **Completion rule.** Every Run ends with a call to `report_completion` — a
> parameterless signal that the Run's work is done. The Orchestrator validates it: a Run
> that ends without it has failed. Payloads travel through the specific tools below;
> `report_completion` only marks the end.
>
> **Event rule.** Every communication tool call produces exactly one Orchestrator event
> (tool → event mapping in [events.md](events.md)); the Orchestrator reacts only to
> events.
>
> **Out of scope:** file operations (read / search / edit / write) and `git push` are
> built-in agent capabilities, and building the project / running tests is
> project-specific — neither belongs to this tool list.

## Categories

1. **Context (read-only)** — reading GitHub entities (issue, PR) through the GitHub MCP
   server.
2. **Communication** — the only channel to the Orchestrator/User.

---

## 1. Context tools (read-only)

### `issue_read`
- **Purpose:** Read a GitHub issue (title, body, labels, state) and its comments — the
  worker's primary input: the request is the issue body, the conversation is the
  comments.
- **Signature:** `issue_read(issueId) → Issue`

### `pull_request_read`
- **Purpose:** Read a pull request: description, changed files, review threads — the
  input of the review-feedback rounds.
- **Signature:** `pull_request_read(prId) → PullRequest`

## 2. Communication tools (worker → Orchestrator/User)

### `report_progress`
- **Purpose:** Report where the work stands before a state transition. The Orchestrator
  sets the Status label on the issue from the fixed vocabulary (`grilling` /
  `writing-spec` / `implementing` / `delivered`) and publishes the note (when present)
  as a short comment. The status must be one of the vocabulary values — the worker never
  invents labels.
- **Signature:** `report_progress(status, note?) → void`
- **Publication:** label and note are published by the Orchestrator (publication rule).

### `report_completion`
- **Purpose:** Explicit, parameterless signal that the Run's work is done — the
  mandatory final call of every Run; the Orchestrator validates it (a Run that ends
  without it has failed).
- **Signature:** `report_completion() → void`

### `submit_specs`
- **Purpose:** Submit the implementation spec: problem, solution, user stories,
  implementation decisions (modules, interfaces, architecture), testing decisions, out
  of scope — one Markdown document. The Orchestrator publishes it **as a comment in the
  issue**. This settles nothing by itself — with `require_spec_approval` on, the worker next
  requests the User's decision before implementing; the loop itself continues.
- **Signature:** `submit_specs(specs) → void`

### `submit_pr_description`
- **Purpose:** Carry the result to the Orchestrator: the title and body of the pull
  request the Orchestrator creates after `report_completion` (publication rule — the
  worker never writes to GitHub). This is the summary carrier: `report_completion`
  stays parameterless, the payload travels here.
- **Signature:** `submit_pr_description(title, body) → void`

### `request_clarification`
- **Purpose:** Ask the User for missing information via the Orchestrator (a grilling
  question, a requirement gap). Parks the Workflow until an `@bot /resume` reply starts
  the next Run.
- **Signature:** `request_clarification(question, context?) → void`

### `report_blocker`
- **Purpose:** Report a blocker the worker cannot resolve independently: cause,
  context, and possible solutions. Parks until an `@bot /resume` reply.
- **Signature:** `report_blocker(description, cause, options[]) → void`

### `request_decision`
- **Purpose:** Escalate a choice that cannot be made without user input: issue,
  context, and possible solutions (e.g. the spec-approval decision). Parks until an
  `@bot /resume` reply — the plain-text answer **is** the decision; there is no
  approve/changes grammar.
- **Signature:** `request_decision(issue, context, options[]) → void`

### `report_env_issue`
- **Purpose:** Report an environment or access problem blocking execution (missing
  credentials, broken toolchain). Parks until an `@bot /resume` reply after the User
  restores the environment.
- **Signature:** `report_env_issue(description, whatIsNeeded) → void`

## Escalation pattern

`request_clarification`, `report_blocker`, `request_decision` and `report_env_issue`
share one shape — *what happened, context, options → the loop resumes on the user's
`/resume` reply* — but they are deliberately four separate tools, not one:

- **Clarifications** (`request_clarification`) ask for missing information;
  **blockers/decisions** (`report_blocker`, `request_decision`) hand the User a choice;
  `report_env_issue` reports a broken environment.
- The distinct names carry distinct typed events (`events.md`), so the Orchestrator
  notifies and routes each escalation class separately while the release rule stays one:
  `/resume`.

## Tool availability per profile

One profile — `azh-worker` (GLOSSARY); the PoC per-stage profiles are deleted. The
`agents/azh-worker/agent.json` `tools` array is the gate:

| Tool | azh-worker |
|---|:---:|
| `issue_read` | ✅ |
| `pull_request_read` | ✅ |
| `report_completion` | ✅ |
| `report_progress` | ✅ |
| `submit_specs` | ✅ |
| `submit_pr_description` | ✅ |
| `request_clarification` | ✅ |
| `report_blocker` | ✅ |
| `request_decision` | ✅ |
| `report_env_issue` | ✅ |

The **stub** profile (`agents/stub/`) is the pipeline-test fake: it carries the same
communication vocabulary, scripted by scenario levers (`STUB_BEHAVIOR`,
`STUB_SPEC_APPROVAL`), and is test-only.
