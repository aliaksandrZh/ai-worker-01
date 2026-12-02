# Work Tracking and Project Control architecture

## Goal

Support multiple project-control providers without teaching the Orchestrator, agent profiles, or flow definitions about GitHub or GitLab.

GitHub is the first provider. GitLab is a planned provider. Switching a project should be a configuration and adapter choice, not a rewrite of agent prompts or Workflow state machines.

## Separate the concerns

There are two independently configurable provider roles:

1. **Work Tracker** — work items, descriptions, comments, labels, relationships/dependencies, and change requests.
2. **Project Board** — optional board/card/column functionality and human-driven column transitions.

The roles may use the same vendor, but they are not the same abstraction. A project can use a tracker without a board. Provider identity and native IDs are scoped to each role; do not assume the Git remote identifies the tracker or the board provider.

GitHub mapping:

- Work Tracker: GitHub Issues and Pull Requests.
- Project Board: GitHub Projects V2.

GitLab mapping (planned):

- Work Tracker: GitLab Issues and Merge Requests.
- Project Board: GitLab Issue Boards.

GitHub Projects V2 columns are single-select field options. GitLab issue boards use label/list semantics. That difference belongs in the board adapters, not in agent or Orchestrator code.

## Ownership and data flow

| Concern | Owner |
|---|---|
| Work-item content, comments, labels, tracker relationships | External Work Tracker |
| Pull/Merge Request content, diffs, reviews | External Work Tracker |
| Workflow, Task, Run state machines and admission decisions | Orchestrator + PostgreSQL |
| Event delivery, ordering, retries, dead letters | Postgres Event Log |
| Agent tracker tool-call authorization and audit | Agent Tool Gateway + Run identity |
| Provider API reads | Work Tracker adapter |
| All provider mutations | Publisher + provider adapters |
| Board column projection policy | Project Board Projector + configuration |
| Board API representation | Project Board adapter |

Do not create a second GitHub-shaped database mirror. Keep only orchestration state, delivery state, publication markers, and invocation audit metadata in PostgreSQL. Work-item bodies/comments remain in the external tracker.

## Provider-neutral references and contracts

The initial contracts live in `src/WorkTracking/`:

- `WorkItemReference` — provider, project/scope, opaque native ID, kind, optional display ID and URL.
- `ChangeRequestReference` — provider-qualified PR/MR identity.
- `ProjectBoardReference` — provider-qualified board identity.
- `IWorkTrackerReader` / `IWorkTrackerWriter` — normalized tracker operations.
- `IProjectBoardReader` / `IProjectBoardWriter` — normalized board operations.
- Capability records — advertise optional features such as parent/child relationships, blocking dependencies, change requests, board reads, and card moves.

Opaque IDs are strings because GitHub commonly exposes numeric IDs/numbers while GitLab uses different ID and path conventions. A display ID such as `#123` is not an identity key. References always include the provider and project scope.

The interfaces are contracts only in this PR. Existing `GithubSync`, `Publisher`, and runtime MCP code are not yet migrated to them.

## Configuration target

Configuration must select providers per project and keep tracker and board independently optional. The intended shape is conceptually:

```json
{
  "projects": [
    {
      "key": "main",
      "work_tracker": {
        "provider": "github",
        "connection": "github-read",
        "project": "owner/repository"
      },
      "project_board": {
        "provider": "github-projects-v2",
        "connection": "github-board",
        "board": "owner/7",
        "status_mapping": {
          "backlog": "Backlog",
          "clarifying": "Clarifying",
          "ready": "Ready",
          "in_progress": "In progress",
          "in_review": "In review",
          "testing": "Testing",
          "waiting_for_human": "Waiting",
          "completed": "Done"
        }
      }
    }
  ],
  "connections": {
    "github-read": { "credential_file": "github-sync-pat.txt" },
    "github-board": { "credential_file": "github-write-pat.txt" }
  }
}
```

This is a target example, not the current configuration schema. The migration must preserve existing `repositories.json` and `projects.json` behavior until the new configuration is validated and switched over. No token values belong in configuration; only secret-file references are allowed.

## Agent Tool Gateway

### Why a custom gateway

The agent should see one stable tool contract independent of provider. The gateway is the only route for agent tracker operations; a vendor MCP server or `gh`/`glab` command must not be exposed directly to the agent.

A custom MCP server is the preferred agent-facing endpoint because it can:

- expose only the provider-neutral operations allowed by the agent profile;
- validate arguments before provider access;
- authenticate with a per-Run credential and derive Workflow/Task/Run identity server-side;
- route to the configured provider adapter;
- record successful and failed calls consistently;
- keep provider credentials outside the agent container;
- give the agent stable normalized result shapes.

The adapter may internally use REST, GraphQL, an official SDK, or a CLI. That is an implementation detail. Do not make the agent depend on the choice.

### Target tool surface

| Tool | Purpose |
|---|---|
| `work_item_read` | Read a work item |
| `work_item_list` | Search/list work items |
| `work_item_create` | Create a work item |
| `work_item_update` | Update title/body |
| `work_item_comments_read` | Read comments |
| `work_item_comment` | Add a comment request |
| `work_item_close` | Close a work item |
| `work_item_set_labels` | Set labels |
| `work_item_set_relationship` | Create a supported parent/child, blocking, or related relationship |
| `change_request_read` | Read a PR/MR |
| `change_request_diff` | Read a PR/MR diff |
| `change_request_reviews_read` | Read reviews and review discussion |

Only tools present in a profile manifest are callable. Tool presence does not bypass Orchestrator policy. In particular, agent-facing mutation requests must be translated into typed events and validated by the control plane; an agent must not gain a direct provider write credential.

The existing communication tools remain the separate agent-to-Orchestrator channel. They continue to report workflow artifacts such as requirements, plans, review findings, and completion. Tracker read/mutation tools must also pass through an audited gateway.

### Invocation audit

Every gateway invocation produces an audit record/event with:

- server-generated invocation ID;
- authenticated `workflow_id`, `task_id`, and `run_id`;
- provider and project key;
- tool name and operation category (read/write);
- target provider-qualified reference when known;
- start/end time and duration;
- outcome (succeeded, rejected, provider error, timeout);
- safe error classification and a redacted argument/result summary.

Never trust correlation IDs supplied by model arguments. They come from the Run token/context. Never log access tokens, secret-file contents, or unrestricted issue bodies/comments by default. Store a content hash/size or a bounded redacted summary when full payload retention is not required.

Audit both failed and successful calls. A validation rejection is still an attempted operation and must be visible.

## Event-driven Project Board Projection

The board is not updated by agents and does not subscribe directly to Run Worker technical lifecycle events.

1. Run Worker emits execution facts (`run_processing`, `run_completed`, `run_failed`).
2. Orchestrator consumes them, updates Workflow/Task/Run state, and applies retry, approval, review-loop, and waiting policies.
3. On an accepted Workflow transition, Orchestrator emits a provider-neutral stage-change event on the root WorkItem stream.
4. Project Board Projector consumes that event, maps the normalized stage to a configured logical column, and emits a generic board-move publication event.
5. Publisher consumes the publication event and calls the configured Project Board adapter.

The target stage-change event contains a provider-qualified root WorkItem reference, normalized stage, Workflow revision, source event ID, and correlation IDs. It must not contain GitHub option IDs or GitLab label IDs.

The Project Board Projector is a projection/integration consumer, not a second state machine. The Orchestrator remains the authority for Workflow state. Board API outages do not roll back Workflow progress; publication retries independently. Per-root-item ordering and deterministic idempotency prevent stale/repeated moves.

Board triggers are the reverse direction: GitHub Sync/GitLab Sync reads human board changes and translates them into provider-neutral input events. The Orchestrator validates them as commands/admission requests. A board-column transition never starts a Run by itself.

## Migration plan

### Phase 1 — contracts and documented behavior (this PR)

- Add provider-neutral Work Tracker and Project Board interfaces/models in `src/WorkTracking/`.
- Add the repository's `AGENTS.md` project-tracking rules.
- Add the adapted `setup-matt-pocock-skills`, GitHub issue-tracker instructions, and triage-label map.
- Document the current columns/triggers, proposed Waiting/Done columns, and the event-driven board projection.
- Keep existing runtime behavior unchanged.

### Phase 2 — provider configuration and GitHub adapters

- Add explicit provider/connection configuration; migrate current repository and Projects V2 settings without changing behavior.
- Implement GitHub Work Tracker read/write adapters behind the neutral contracts.
- Implement GitHub Projects V2 board read/move adapter behind the board contracts.
- Keep GitHub Sync read-only and Publisher as the only mutation path.
- Add contract tests with fake HTTP/provider responses; preserve existing sync/publisher tests.

### Phase 3 — audited Agent Tool Gateway

- Add a custom provider-neutral MCP endpoint to the shared runtime.
- Route each request through the Run-authenticated gateway; derive correlation IDs server-side.
- Implement invocation audit for success, validation rejection, provider failure, and timeout.
- Replace direct vendor GitHub MCP access profile by profile only after tool parity and audit verification.
- Keep communication tools and tracker tools as separate contracts.

### Phase 4 — event-driven Project Board Projector

- Add normalized Workflow-stage events emitted by Orchestrator after accepted state transitions.
- Add a Project Board Projector consumer that maps stages to logical column keys.
- Emit generic idempotent board-move publication events; let Publisher perform provider writes.
- Ensure Run Worker events are never projected directly and that missing boards are a no-op.
- Add tests for ordering, redelivery, stale moves, missing cards/columns, disabled boards, and provider failures.

### Phase 5 — GitLab provider

- Implement GitLab Issues/Merge Requests against the same Work Tracker contracts.
- Implement GitLab Issue Boards against the same Project Board contracts.
- Map GitLab labels/list semantics inside the board adapter.
- Add provider contract tests; no Orchestrator or agent-flow changes should be required.

### Phase 6 — real-provider verification

- A local agent with appropriately scoped PATs verifies permissions and real API behavior.
- Verify issue/comment/relationship operations, review/MR operations, board reads/moves, and board-trigger polling.
- Verify audit records contain Workflow/Task/Run correlation and do not contain secret values.
- Verify a project can switch providers by configuration and that an unconfigured board does not block workflows.

## Testing strategy

- Contract tests run against fakes and do not require AI models, tokens, or real GitHub/GitLab projects.
- Gateway tests assert that every tool invocation creates exactly one correlated audit record, including failed attempts.
- Projector tests feed deterministic Orchestrator events and assert the emitted logical board-move publication request.
- Publisher tests verify idempotency, per-item ordering, retry/dead-letter behavior, and adapter error classification.
- Real PAT tests are a separate local verification step; they are not a substitute for provider contract tests.
