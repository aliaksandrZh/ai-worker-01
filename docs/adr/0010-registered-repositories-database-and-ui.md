# Registered repositories: database + management UI, out of the config plane

Registered repositories (the sync's polling working set and the PR-base branch map)
moved from `deploy/config/repositories.json` into the `orch_repository` table, managed
through a Blazor UI the AppHost serves under `/ui/repositories`. The deciding line:
"desired configuration is JSON" (docs/orchestrator.md) — but the set of repositories we
work on is *runtime-managed state*, not desired configuration. An operator adds, edits,
disables and removes a repository while the stack runs, with GitHub verification on the
write (`GET /repos/{owner}/{name}` with the sync read PAT, fail-closed); the sync picks
the change up at the top of its next poll cycle and the Orchestrator resolves the branch
when scheduling — no restart. Anything still config-plane (`system.json`, the profile
maps, `agents/*/agent.json`) stays JSON, read-only at startup.

Considered options:

- **Keeping repositories.json** (with a hot-reload file watcher) — rejected: it keeps a
  second surface for the same state, needs a watcher per consumer, and the operator
  would still hand-edit JSON for what is a CRUD form with validation and GitHub
  verification.
- **Seeding the table from repositories.json on first start** — rejected by owner
  decision: the table starts empty and entries are added through the UI; no seed, no
  import, no compat shim. The config-plane file and its readers are deleted outright.

Consequences: disabling or removing a registered repository touches no existing
Workflow — active Runs continue under their own lifecycle; only future sync cycles and
Run scheduling consult the table. The UI publishes on `127.0.0.1:8081 → app-host 8080`
with no authentication in v1 (single-user, localhost deployment; auth is its own issue
later). A wrong but format-valid repository is rejected at write time only if GitHub
cannot see it; no periodic re-verification — the sync logs a repository that becomes
unreachable, as before.
