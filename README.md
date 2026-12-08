# GitHub-native pi agent system

> **Worker model landed (ADR-0007): one autonomous worker agent per Issue.** The fixed
> plan → develop → review → test pipeline, the Task entity, the per-stage agent
> profiles, and the board automation are deleted; what remains is a worker loop and a
> deterministic control plane around it. One app host runs the whole control plane as
> EventLog consumers: **GithubSync** (trigger detection at the edge, stateless — no
> GitHub mirror) → **Orchestrator** (a pure event reactor: Workflow → Run, command
> admission, one active Run per Workflow, retries, timeouts, cancellation, publication
> routing) → **Run Worker** (container provisioning, per-run tokens, `POST /events`
> egress) → **Publisher** (the only GitHub write path, key-once idempotent). The
> transport is a **Postgres Event Log** (`docs/eventlog.md`): at-least-once,
> per-stream order, visibility timeout, dead-letter. Agents read GitHub themselves and
> communicate only through **communication tools** — each call is exactly one event;
> the schema is owned centrally by `PiAgent.Persistence` and evolved through EF Core
> migrations. Worker loop docs: `docs/flows/`; component contracts:
> `docs/{orchestrator,eventlog,run-worker,publisher,github-sync}.md`.

A control plane that runs one pi coding agent — the **azh-worker** — on GitHub Issues:
users command it with `@bot /start`, `@bot /resume <reply>` and `@bot /stop` in
comments, an event log carries every signal, and per-Run containers execute Pi
sessions whose results flow back to GitHub. PostgreSQL is the source of truth for
orchestration state and the event log; GitHub remains the source of truth for
issues/PRs/comments/reviews; desired configuration is JSON in `deploy/config/` (+
`agents/` manifests).

## The loop

```
              ┌──────────────── private compose network pi-agent-net ────────────────┐
GitHub ──> GithubSync ──events──> EventLog (Postgres) <──events── Publisher ──> GitHub
  ▲          (stateless,        │  ▲   per-stream order,     ▲   (publish_*,   (labels, system
  │           no webhooks —     │  │   visibility timeout,   │    comments,
  │           the fingerprint   │  │   dead-letter)          │    key-once)
  │           IS the cursor —  ▼  │                         │
  │           trigger parsing   Orchestrator ──run_scheduled──> Run Worker
  │           outside the       (admission, wake rules, one     │  docker socket
  │           worker's loop)     active Run, retries,           ▼
  │                              cancellation, publication   pi-session-<id> container
  │                              routing)                    azh-worker: bridge +
  └── agents author their own                               communication tools
      GitHub content (comments,                    ▲                   │
      the PR — ADR-0008); git push                 └── POST /events ───┘  (route tool: one
      is the code path (ADR-0001)                                        call = one event)
```

One comment travels like this:

1. **Command** — GithubSync pulls the configured repos (stateless re-detection —
   the fingerprint is the cursor, no webhooks) and detects the only user triggers at
   the edge: a
   bot-mention command (`@bot /start`, `/resume <reply>`, `/stop`). The author's
   permission and the trailing text travel in the `user_command` payload (ADR-0006) —
   the Orchestrator has zero GitHub knowledge. Issue edits, ordinary comments, and
   label changes wake nothing.
2. **Admission** — the Orchestrator gates the command (permission tier, Workflow
   status, one active Run per Workflow) and schedules a Run: `run_scheduled` with the
   pointer set (item, PR, command text, branch/review pins, session id) — no frozen
   context snapshot; agents read GitHub themselves.
3. **Provision** — the Run Worker claims the Run, writes the run tree (`input.json` —
   pointers only), binds the profile's secrets read-only, and starts the container
   (`agent-azh-worker:latest` from the shared `agent-runtime-base`; the shared entry
   clones by `clone_mode`: plain / branch-continue / pinned-review / none — a resumed
   Run continues the persisted pi session).
4. **Execute** — the worker reads the Issue and decides the next step itself: grill
   unclear requirements, write the Spec, implement with tests and self-review — guided
   by its skills (`grill-with-docs`, `to-spec`, `implement`). It signals back **only
   through communication tools** (`report_progress`, `report_pr_creation`,
   `request_clarification`, `request_decision`, `report_blocker`,
   `report_env_issue`, `report_completion`): each observed, error-free call becomes
   exactly one `tool` callback → one typed event on the root item's stream (dedup by
   deterministic `eventId`; the full payload lands in the JSONB audit). The agent
   authors its own GitHub content (comments, the PR — ADR-0008); the signals only
   park, label, and settle.
5. **Control** — the Orchestrator reacts to the tool events: sets the status labels
   and system notifications through the Publisher (the Spec and the PR are the
   worker's own `gh` writes); parks escalations in
   `waiting_for_human` (the `awaiting-user` overlay goes on; the User replies
   `@bot /resume <answer>`, which starts the next Run with the session restored);
   applies the run retry policy. A Run that ends without an observed
   `report_completion` settles `run_failed` (`outcome_missing`) and the retry policy
   takes over.
6. **Settle** — the terminal callback (`completed` with summary + git facts + session
   path, `failed`, `cancelled`) becomes the Run lifecycle event; the Workflow is
   `delivered` once the completed Run has reported its PR (`pr_reported` +
   `run_completed`). A human review on the PR
   wakes the idle worker; `@bot /stop` cancels; issue closure closes the Workflow.

## Quick start

See `src/README.md` for the full walkthrough; the short version:

```sh
mkdir -p secrets               # sync PAT: its login must equal GithubSync:BotLogin in deploy/config/settings.json
printf '<pat>' > secrets/github-sync-pat.txt
printf '<write-pat>' > secrets/github-write-pat.txt
task run                         # postgres + one-shot migrator + app-host + logging stack (direct)
task run-incus                   # the same, layered with compose.incus.yaml (the Incus transport)
task build-agents              # agent-runtime-base + agent-<profile>:latest (idempotent)
# compose parses the whole file, so even an exec needs the settings-exported build values
source deploy/config/settings-env.sh \
  && docker compose --env-file deploy/.env -f deploy/compose.yaml exec app-host curl -sf localhost:8080/healthz
```

CI runs on GitHub Actions for every pull request (`.github/workflows/ci.yml` — two
parallel jobs: the agent-runtime node suite, and restore → build → `dotnet test` on the
full solution). Development is local;
`dotnet test` (from `src/`) runs all suites (some spin a Testcontainers postgres, so Docker
must be running).
