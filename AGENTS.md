# Agent instructions

## Project tracking

Read [docs/project-control.md](docs/project-control.md) and [docs/work-tracking-architecture.md](docs/work-tracking-architecture.md) before changing tracker, board, or agent-tool behavior.

- Work items, comments, change requests, and project boards belong to a configured provider. GitHub is the current provider; GitLab is planned. Do not make GitHub-specific assumptions in Orchestration or flow contracts.
- Use only tracker tools exposed by the agent manifest. Do not invoke `gh`, `glab`, raw GitHub/GitLab HTTP APIs, or a vendor MCP server directly from an agent container.
- Tracker reads must go through the Agent Tool Gateway so every invocation can be correlated with its authenticated Workflow, Task, and Run. Provider credentials stay outside agent containers.
- Tracker mutations must go through the control plane and Publisher. Agents must not write directly to a tracker. The Coder's Git push is the existing, explicit exception.
- A project board is optional. Do not infer workflow state from a board when no board is configured.
- Keep triage labels (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`) separate from AI-scope labels (`AI:Plan`, `AI:Code`, `AI:Review`, `AI:Test`).
- Project boards are projections of Orchestrator-owned Workflow state. Do not move cards directly from agent tools or from raw Run Worker lifecycle events.
- Never hard-code provider-native IDs in orchestration logic. Use provider-qualified references and resolve native IDs inside an adapter.

The provider-neutral contracts are introduced in `src/WorkTracking/`. They are not yet wired into the existing GitHub Sync, Publisher, or MCP runtime. Until the Agent Tool Gateway migration is complete, preserve current runtime behavior and do not add another direct provider integration. The target tool surface and migration plan are documented in [docs/work-tracking-architecture.md](docs/work-tracking-architecture.md).
