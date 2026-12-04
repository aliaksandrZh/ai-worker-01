# Agent-direct GitHub access via `gh`; the Publisher keeps labels and notifications

The extension-phase 1 change (spec #50, tickets T3–T6): the worker writes its own
content to GitHub through the `gh` CLI — issue comments (questions, decision
requests, blockers, environment reports, the Spec, progress notes) and the Pull
Request with its description — instead of relaying every payload through the
control plane. This supersedes the publication-rule scope of
[ADR-0001](0001-agents-never-write-to-github.md) for the worker profile: the
Orchestrator is no longer the publisher of agent content. What remains
Orchestrator-authored is exactly what only the control plane can own — Status
labels and system notifications — and the Publisher shrinks to those two write
kinds.

Why the reversal: the agent is the one party that knows what the change is and
what to say; the orchestrated path forced a second GitHub interface (a GitHub MCP
server with read-only allow-lists next to the write PAT the worker already holds
for `git push`) and a payload vocabulary (`submit_specs`, `submit_pr_description`,
progress notes) whose authoring belonged to the agent. The guardrail moves from
tool availability to the token scope plus the worker's instructions — tool
availability was never a security boundary, because the token permits direct API
calls anyway. [ADR-0007](0007-one-worker-agent-per-issue-no-project-tracking.md) is the
frame: V1 deliberately dropped agent-direct `gh` access along with the board and
ticket machinery, and named it as the extension path — this phase re-opens ADR-0001's
scope without touching ADR-0007's decisions (one worker per Issue, no project
tracking, the control plane as execution supervisor).

## Scope of the change

- **Content writes are agent-direct.** Everything the user reads that the agent
  produces is the agent's own `gh` write, posted before the matching signal call.
  The escalation markers (`request_clarification`, `request_decision`,
  `report_blocker`, `report_env_issue`) park the Workflow and carry only an
  optional pointer (`commentUrl`) to the comment the agent just posted — they
  publish nothing. `report_progress(status)` is label-only; progress notes die
  as payloads (an ordinary comment is a note). `report_pr_creation(prUrl)`
  records the PR the agent created itself; the Publisher's `publish_pr`,
  `pr_published`, and `publish_failed` events are deleted.
- **The Orchestrator keeps zero GitHub knowledge.** It validates the reported PR
  URL structurally (it must parse to the Workflow's owner/repo), records the PR
  number as the Workflow's head PR, and — on run completion with a reported PR —
  flips the Workflow `delivered`. A Run that completes with pushed commits but no
  reported PR parks `waiting_for_human` with a system notification: incomplete
  delivery must be visible, not silent.
- **The GithubSync read side is untouched.** Server-side reads stay
  read-only-sync; only the worker's agent-facing reads moved to `gh`.

## Guardrails

- **Token-scope boundary.** One repo-scoped fine-grained PAT serves both
  consumers — `git push` (the existing credential helper) and `gh` (a file-backed
  wrapper with the same fail-closed discipline: absent or empty file refuses to
  authenticate; the token value never enters a remote URL, persisted git config,
  or a long-lived environment). Scopes: Contents read/write (branch push),
  Pull requests read/write (the PR the agent creates and updates), Issues
  read/write (the comments it posts and reads). One secret, one trust surface.
- **The Status-label monopoly is behavioral.** A fine-grained PAT cannot express
  "no label writes" — `Issues: write` necessarily includes labels — so the rule
  "you never write Status labels directly with the GitHub API; the label
  vocabulary belongs to the control plane" lives in the worker's instructions,
  not in the credential. The mechanical backstop is the existing self-heal:
  every `report_progress` sets exactly one vocabulary label and removes the
  others, so a misbehaving run cannot permanently scramble the visible status.
  The `awaiting-user` overlay stays Orchestrator-only.
- **Duplicate content on retries is accepted.** The content rule orders the
  agent to read its own posted comments before posting again, but the control
  plane does not deduplicate agent content: a retried Run can post a duplicate
  comment, which is visible and manually removable. The PR is structurally
  protected — `gh pr create` fails fast when a PR for the branch already exists,
  and the content rule routes that failure to find-and-report the existing PR.

## Considered options

- **Orchestrated-only publication (the ADR-0001 posture)** — rejected now: its
  auditability is real (one auditable write path, control-plane idempotency over
  every artifact), but the control plane relays content the agent authors
  better. Every agent-produced word traveled as a typed payload the Orchestrator
  validated, keyed, and published — a second GitHub interface nobody needed, and
  the PR description became a payload the Orchestrator turned into a PR after
  the Run.
- **Agent-direct publication (chosen)**: the agent writes through `gh` with the
  one credential it already holds; the communication tools become pure signals;
  the Publisher keeps only the writes the control plane uniquely owns. The write
  path is no longer single, but it is still auditable (comment authorship is on
  GitHub) and the control plane's own writes keep their idempotency keys.
- **Enforce the label monopoly by credential or code** — rejected: the token
  cannot express it and code enforcement would re-introduce a tool-list boundary
  the token scope already makes fictional. Behavioral rule + self-heal backstop
  instead.

## Consequences

- The worker image carries `gh`; there is no GitHub MCP server and no read-tool
  entries — the CLI is the one GitHub interface for reads and writes alike.
- The seven communication signals (`report_progress`, `report_pr_creation`,
  `report_completion`, and the four escalation markers) are the whole
  agent→Orchestrator surface; content discipline (when to report, what to post
  before which signal, read-before-write) lives in the worker profile's system
  prompt as the behavioral contract.
- The escalation `commentUrl` pointers are recorded events with no consumer yet
  — the hook for a later delivery channel (webhooks, board, email).
- The credential upgrade path is unchanged: short-lived GitHub App installation
  tokens replace the long-lived repo-scoped PAT when the fleet is ready; the
  file-backed wrapper and the credential helper swap the token source, the
  guardrail posture stays one secret per worker.
