# Observations — known non-critical debt

> Created 2026-11-20 out of the task-01 self-review (`docs/tasks/01-stack-and-skeleton.md`,
> branch `task-1-stack-and-skeleton`). Owner call 2026-11-20: nothing here is critical —
> record now, revisit later. Each item names its revisit trigger, so none of them rot silently.

## OBS-1: `/healthz` `/readyz` `/metrics` are unauthenticated on the dev-published port

- **Where:** `src/compose.yaml` (`runtime-api` ports: `"${RUNTIME_API_HOST_PORT:-8080}:8080"`), `src/Platform/Http/PlatformEndpointExtensions.cs`.
- **State today:** acceptable — local dev only. The host port exists so walkthrough curls work without tokens; `X-Service-Token` auth is reserved for the internal API (later tasks), and decision-65 contour is otherwise intact (postgres private-only; Komodo's 9120 is UI/bootstrap).
- **Revisit trigger:** any deployment beyond the dev machine, or the first time the runtime-api port is reachable by someone else.
- **Fix sketch:** gate `/metrics` and `/readyz` with `RequireServiceToken()`, or stop publishing the port at all and reach the service through the compose network only.



## OBS-4: Dockerfile has no restore-cache layering

- **Where:** `src/Dockerfile` — a single `dotnet publish` step after the full source `COPY`.
- **Effect:** NuGet restore re-runs on every image build (any source change invalidates the layer). Speed issue only, not correctness — negligible at current size, noticeable as packages/files grow.
- **Revisit trigger:** build times become annoying, or the package set grows.
- **Fix sketch:** standard layered pattern — copy `*.props` + `*.csproj` → `dotnet restore` → copy sources → `dotnet publish`.

## OBS-5 GitHub polls
- An unparseable issue_url/pull_request_url tail (issue_number 0) pins a stream's cursor at that comment
   permanently — data-safe, unrealizable from real GitHub payloads.
- per_page > 100 silently capped by GitHub REST (pagination still correct via Link headers).
## OBS-6: `max_context_tokens` is enforced with a bytes/4 token estimate (decision 63/56)

- **Where:** `src/Hosts/Orchestrator/Context/ContextBudget.cs` — `ContextTokenEstimator` (the named V1 helper): tokens = `ceil(utf8_bytes / 4)` over the SERIALIZED input (the frozen RunContextSnapshot content).
- **State today:** acceptable — V1 has no tokenizer (model selection deferred to V2) and the estimate is deterministic and conservative (JSON overhead and escaped non-ASCII inflate the count). The fit-against-the-model-window check (whether `max_context_tokens` itself fits the model with an answer reserve) is decision 56's V2 validation. The 256 KiB / 512 KiB byte limits are exact and unaffected.
- **Revisit trigger:** model selection lands (V2) — replace the estimate with a real tokenizer; also when profiles start targeting non-ASCII-heavy models the estimate only gets safer (over-counts).
- **Fix sketch:** keep `ContextTokenEstimator` as the single seam; swap the byte-division for a tokenizer call and keep `TokenBudgetBytes` inverted accordingly. Consumers: ContextAssembler only.

## OBS-7: Review-thread resolution state is not part of the V1 sync (decision 64)

- **Where:** `src/Hosts/Poller/PrReviewCommentsStream.cs` (REST `pulls/comments` — no resolved/unresolved field), `src/Hosts/Orchestrator/Context/ContextAssembler.cs` (`ComposeThreads` writes `resolved: null`, ordering treats unknown as unresolved).
- **State today:** acceptable — REST review comments carry threading (`in_reply_to_id`) but GitHub only exposes thread resolution via GraphQL `pullRequest.reviewThreads.isResolved`. So the reviewer context marks every thread `resolved: null` and orders deterministically (newest activity first); the "unresolved threads first" hook is in place and activates the moment resolution data arrives.
- **Revisit trigger:** ticket 19 (reviewer profile) needs real resolution state, or the Poller gains a GraphQL stream — then sync `isResolved` per thread and set the field.
- **Fix sketch:** poller: a per-PR GraphQL fetch of `reviewThreads { id, isResolved, comments { databaseId } }` stored as a thread-state column on `github_comment` (or a small thread table); assembler: read it, sort `unresolved → resolved` and stop writing `null`.

## OBS-8: `run_context_snapshot.content` moved jsonb → text (ticket 11)

- **Where:** `src/Infrastructure/Persistence/AppDbContext.cs` (`Content` column type), migration `20261121142504_SnapshotContentExactBytes`.
- **State today:** fine — `jsonb` re-serialized stored JSON (key order + whitespace), so the frozen input the Bridge pulls via `/input` was not the exact bytes the Orchestrator hashed and budget-checked. As `text`, the assembled bytes are `content_hash`-verifiable end to end. This amends ticket 09's jsonb choice (its note recorded the column as an incidental addition, not an immutability requirement).
- **Revisit trigger:** none expected; reconsider only if a future feature needs server-side JSON operators on the snapshot content (excluded/included sources remain jsonb).

## OBS-9: the planner's LLM provider is a dev-posture baked config (ticket 12)

- **Where:** `src/config/agents/planner/models.json` + `settings.json` (baked into the version image,
  PoC `poc/pi/pi-agent-state` shape): provider `ollama` → `http://host.docker.internal:11434/v1`, model
  `glm-5.3-flash:cloud` (the deployment-time Ollama app proxy). Decision 56 defers LLM model/provider
  selection to V2 — but ticket 12's real Pi runs need SOME model now.
- **State today:** acceptable dev posture — the config is baked per profile version (pinned, no
  floating anything), no secret travels (Ollama's local proxy needs no credential), and a provider
  change is the normal configuration-plane flow (edit → new version → automatic build). The container
  reaches the host via Docker Desktop's `host.docker.internal` (on plain Linux compose, add
  `extra_hosts: host.docker.internal:host-gateway` to the agent deployment or use a LAN IP).
- **Revisit trigger:** V2 model selection (decision 56) — replace with the real per-deployment model
  configuration (or secret-based auth); also if Ollama proxy errors (see `docs/ollama-error.md`) recur,
  flip `defaultModel` to a tool-capable local model (e.g. `qwen3.5:4b`) — one config change + rebuild.

## OBS-10: incus mode deliberately partially reopens the "no ports published to the host" posture (ticket 86, ADR-0010)

- **Where:** `deploy/compose.incus.yaml` — `app-host` publishes its HTTP surface (the
  agents' callback path) on the Incus bridge interface only
  (`${INCUS_BRIDGE_IP}:${RunWorker__IncusCallbackPort}:8080`, never `0.0.0.0`), and `registry`
  publishes on the bridge for the VM daemons' pull-through mirror. `deploy/.env.example`
  documents both as bridge-only.
- **State today:** deliberate and recorded — ADR-0004 closed OBS-1 with "no ports are
  published to the host"; ADR-0010's incus mode needs two bridge-side publications
  because the agent containers live on per-Workflow VM daemons and the VM's view of the
  host is the bridge gateway. Both binds are the bridge IP (a host-internal network), so
  the exposure is host-local, not LAN-wide; ADR-0010 records the decision.
- **Revisit trigger:** any deployment shape where the Incus bridge interface is reachable
  beyond the dev machine (LAN-routed bridge, multi-host), incus mode reaching production,
  or a change to the callback/registry delivery paths — then re-close the posture.
- **Fix sketch:** return to zero publications: route the agent callbacks through the
  Incus transport itself (a per-VM proxy device to the app host), and bake the profile
  images into the VM image (or a VM-side registry mirror) instead of publishing the host
  registry on the bridge; drop both `ports:` entries from `deploy/compose.incus.yaml`.

## OBS-11: the VM's virtiofs shares have no `mmap` — MSBuild is worked around by the VM-internal workspace (ticket 86)

- **Where:** the incus-mode VM's disk devices (`WorkflowVmManager.Devices` — the host
  run-tree root and secrets dir mounted into every VM at their existing absolute paths):
  the share is virtiofs, and `MAP_SHARED` mmap on it fails with `ENODEV` (virtiofsd runs
  without `--allow-mmap`; Incus 6.0.7 offers no knob — `io.cache=metadata` is accepted on
  the device but does not unlock mmap, and `virtfsmode` is not an instance device option).
  MSBuild's assembly resolution (`ResolveAssemblyReference`) memory-maps DLLs, so
  `dotnet build/test` against a bind sourced from the share failed with `MSB3248 ...
  "No such device"` (ticket 86's acceptance run, observed live).
- **State today:** fixed for the workspace — the agent's workspace no longer rides the
  share: it lives on the VM's own ext4 (`Incus:WorkspaceRoot/run-<dir name>`, created
  through the files API owned by the container user from birth; ADR-0010 amendment).
  Verified live: the full solution test suite runs green directly on `/workspace` with
  Testcontainers Postgres starting on the VM's daemon, and the failing-suite gate fires
  locally on the bind. The share itself stays unchanged and correct for everything that
  does not mmap: the provisioning plane (input.json, spool, logs, session) and secrets.
- **Revisit trigger:** the first time a served project's toolchain needs `mmap` on a
  share-sourced path (e.g. a rust/npm/other tool that maps files under `/session` or any
  non-workspace mount), or Incus exposing virtiofsd's `--allow-mmap` (then the split
  could be undone — one option, not a need). Note observed incidentally during the
  acceptance: an unbounded VM (no limits) froze under a full-suite build; the dev
  machine's VMs may want explicit `limits.cpu`/`limits.memory`.
- **Fix sketch:** nothing pending for MSBuild. For a future mmap-needy toolchain: move
  that toolchain's working set onto VM-internal storage the same way (a second
  `Incus:WorkspaceRoot`-like knob), or revisit when `--allow-mmap` lands.
