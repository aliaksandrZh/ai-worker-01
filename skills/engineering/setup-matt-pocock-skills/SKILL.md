---
name: setup-matt-pocock-skills
description: "Configure this repository for the engineering skills with a provider-neutral work tracker and triage-label vocabulary."
disable-model-invocation: true
---

# Setup engineering skills

Configure the repository-specific files consumed by the engineering skills. This adapts Matt Pocock's setup conventions to the project's provider-neutral tracker architecture.

GitHub is the current provider. GitLab is planned. The skills must not depend on `gh`, `glab`, or a vendor-specific MCP server.

## Process

### 1. Explore

Read the existing configuration and docs before proposing changes:

- `git remote -v`
- `AGENTS.md` and any existing `CLAUDE.md`
- `deploy/config/repositories.json` and `deploy/config/projects.json`
- `docs/project-control.md` and `docs/work-tracking-architecture.md`
- `skills/engineering/setup-matt-pocock-skills/`
- `agents/triage/` and its installed skills

Treat repository configuration as authoritative. Do not assume the Git remote, issue tracker, and project board must always use the same provider.

### 2. Resolve the tracking setup

There are two independent choices:

- **Work tracker** — owns work items, comments, labels, relationships, and change requests.
- **Project board** — an optional view/control surface that maps work items to workflow columns.

Recommend the provider already configured for the repository. If no provider is configured, propose the provider matching the existing project setup and ask the user to confirm it. Do not silently switch an existing repository to another provider.

Only select providers that have an implemented adapter. GitHub is the current provider; GitLab remains unavailable until its adapter is delivered.

Record provider selection in repository configuration, not in agent prompts or workflow code. Keep credentials as secret-file references; never put tokens in JSON configuration, Markdown, prompts, or tool arguments.

A project may have a work tracker without a board. Do not require a board to use issue-tracking skills.

### 3. Triage labels

Run this section only when the triage skill is installed.

Ask whether the repository should use the canonical labels from [triage-labels.md](./triage-labels.md). Preserve existing labels if the repository already has an established vocabulary and record an explicit mapping instead of creating duplicates.

The current triage flow does not mutate labels. Do not create, rename, add, or remove labels during setup unless a supported administrative operation is explicitly available and the user asks for it. The label file records vocabulary and meaning; it does not grant a tool permission.

### 4. Write the setup documentation

Use the templates in this folder:

- [issue-tracker-github.md](./issue-tracker-github.md) — GitHub adapter behavior and agent-facing rules.
- [triage-labels.md](./triage-labels.md) — canonical triage labels and their meanings.

Keep provider-specific API details inside adapter documentation. General instructions in `AGENTS.md` and workflow docs must remain provider-neutral.

When updating `AGENTS.md`, preserve unrelated instructions and update the existing section in place. Do not create a second `## Project tracking` section.

### 5. Verify

Check that:

- the configured tracker provider has an implementation;
- board configuration is optional and points to a supported board provider;
- no secret value is present in tracked files;
- the agent manifest exposes only tools implemented by the selected provider/gateway;
- no agent instruction tells the agent to invoke `gh`, `glab`, or provider APIs directly.

Do not claim that a real provider connection works unless it has been tested with the appropriate credentials.
