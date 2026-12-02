# Issue tracker: GitHub

## Provider role

GitHub is the first Work Tracking provider. Issues and pull requests remain the source of truth for work-item content and discussion. PostgreSQL stores orchestration state and tool-call audit records; it is not a mirror of GitHub content.

The provider boundary is defined in `src/WorkTracking/`. GitHub-specific REST and GraphQL identifiers must not leak into Orchestrator state machines, flow definitions, or agent prompts.

## Agent access

Agents must use the provider-neutral Work Tracker MCP tools exposed by their profile manifest. The target tool vocabulary is:

| Operation | Target tool |
|---|---|
| Read one issue | `work_item_read` |
| List/search issues | `work_item_list` |
| Create an issue | `work_item_create` |
| Update title/body | `work_item_update` |
| Read issue comments | `work_item_comments_read` |
| Add a comment | `work_item_comment` |
| Close an issue | `work_item_close` |
| Set labels | `work_item_set_labels` |
| Link parent/child or dependencies | `work_item_set_relationship` |
| Read a pull request | `change_request_read` |
| Read a pull request diff | `change_request_diff` |
| Read reviews/discussion | `change_request_reviews_read` |

This is the target tool contract, not a promise that every tool is already enabled. Only call tools present in the current agent's manifest. The current runtime still exposes legacy GitHub MCP read tools; replacing them with the audited gateway is a planned implementation phase.

Never run `gh` from an agent container. Never call GitHub REST/GraphQL directly from an agent. The GitHub adapter may use REST, GraphQL, or the `gh` CLI internally, but that implementation choice is hidden behind the provider contract and Agent Tool Gateway.

## Read and write rules

- Read issues, comments, pull requests, diffs, and reviews through the Work Tracker Gateway.
- Every tracker tool invocation is audited with the authenticated `workflow_id`, `task_id`, and `run_id`. These IDs are derived from the Run credential, not accepted from model-supplied arguments.
- Tracker mutations are requests to the control plane. The Orchestrator validates them and emits typed publication events; the Publisher performs the GitHub write.
- Do not create, edit, close, comment on, label, or link GitHub items through shell commands, a separate MCP server, or direct HTTP.
- The Coder's `git push` is the only existing agent-side write exception. Creating or updating the pull request itself remains a Publisher operation.
- Use canonical provider-qualified references rather than treating an issue number as globally unique.

## Work-item conventions

- A work item is an issue or another supported issue-like object. A change request is a pull request in GitHub and a merge request in GitLab.
- GitHub uses one number space for issues and pull requests. Resolve a reference by its type and repository; do not infer its type from a bare number.
- Use native parent/child issue relationships and native blocking dependencies when the adapter advertises support. If a capability is unavailable, report that limitation; do not silently invent a relationship.
- When a skill says **publish to the issue tracker**, request the corresponding work-item creation or update through the Work Tracker Gateway. Never publish directly.
- When a skill says **fetch the relevant ticket**, read the issue and its comments through the tracker tools.
- Keep comments as discussion/context. Keep the durable orchestration plan in the existing plan artifact/comment contract; do not create a second source of truth in PostgreSQL.

## GitHub Projects V2

A board is optional and is configured independently from the work tracker. The current repository uses Projects V2. The board adapter translates provider-neutral column keys to GitHub field and option IDs; these native IDs never enter agent tools or Orchestrator state.

Agents do not move cards. The Orchestrator emits normalized Workflow-stage events; the Project Board Projector maps those stages to configured columns and asks the Publisher to move the card. GitHub Sync may read board changes to detect human triggers, but it does not write board state.

Current board triggers and AI-scope labels are documented in [../../../docs/project-control.md](../../../docs/project-control.md).

## Pull requests as a request surface

External pull requests are not triage requests by default. Pull requests created by the Coder are implementation artifacts linked to the root work item. Do not turn arbitrary incoming PRs into agent tasks unless the repository explicitly opts into that policy.
