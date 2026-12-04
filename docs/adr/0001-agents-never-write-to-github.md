# Agents never write to GitHub

> **Superseded in part** by [ADR-0008](0008-agent-direct-github-access.md)
> (extension phase 1, ticket T6): the worker profile now writes its own content
> to GitHub through the `gh` CLI — comments and the Pull Request with its
> description — under the token-scope guardrail. The orchestrated path this ADR
> describes remains for what only the control plane owns: Status labels and
> system notifications (the Publisher's two surviving write kinds). The text
> below is kept as the historical record of the orchestrated-only posture.

The agent docs (`docs/flows/tools.md`) give agents read-only GitHub access: every
publication — under the worker model (ADR-0007), the Spec comment, status labels,
progress notes, and PR creation/updates — is performed by the Orchestrator on the
agent's behalf, triggered by an agent communication tool call (`submit_specs`,
`report_progress`, `submit_pr_description`, `report_completion` — these tools were
removed in ADR-0008). We chose orchestrated
publication over direct agent writes so that
there is a single, auditable write path: an agent's run is validated by its tool calls,
agents hold no write credentials, and a misbehaving run cannot touch GitHub directly.

## Code delivery carve-out

The publication rule covers GitHub API entities. The working branch is the single
exception: the worker alone holds the workspace, so it delivers the branch itself via
`git push` (git protocol, not the GitHub API) — the only direct write agents perform.
It requires exactly one write credential in the system: a repo-scoped, contents-only
PAT held by the worker container (branch protection on the base branches contains the
blast radius; short-lived GitHub App installation tokens are the upgrade path). The PR
entity is still created/updated by the Orchestrator after the worker's `run_completed` —
a PR cannot exist before its head branch.

## Considered Options

- **Direct agent writes via GitHub MCP** (the older PoC posture): fewer moving parts,
  but every agent holds a write PAT and the write path is per-agent — harder to audit
  and easier to misuse.
- **Orchestrated publication (chosen)**: agents signal through communication tools; the
  Orchestrator validates the completion call and publishes. Agents hold read-only API
  access only — the single exception is the worker's git-scoped push credential
  (see carve-out).
