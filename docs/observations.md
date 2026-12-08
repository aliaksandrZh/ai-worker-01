# Observations — known non-critical debt

> Created 2026-11-20 out of the task-01 self-review (branch `task-1-stack-and-skeleton`). Owner call 2026-11-20: nothing here is critical —
> record now, revisit later. Each item names its revisit trigger, so none of them rot silently.

## OBS-4: Dockerfile has no restore-cache layering

- **Where:** `src/Dockerfile` — a single `dotnet publish` step after the full source `COPY`.
- **Effect:** NuGet restore re-runs on every image build (any source change invalidates the layer). Speed issue only, not correctness — negligible at current size, noticeable as packages/files grow.
- **Revisit trigger:** build times become annoying, or the package set grows.
- **Fix sketch:** standard layered pattern — copy `*.props` + `*.csproj` → `dotnet restore` → copy sources → `dotnet publish`.

## OBS-10: incus mode deliberately partially reopens the "no ports published to the host" posture (ticket 86, ADR-0010)

- **Where:** `deploy/compose.incus.yaml` — `app-host` publishes its HTTP surface (the
  agents' callback path) on the Incus bridge interface only
  (`${INCUS_BRIDGE_IP}:${RunWorker__IncusCallbackPort}:8080`, never `0.0.0.0`), and `registry`
  publishes on the bridge for the VM daemons' pull-through mirror. `deploy/.env.example`
  documents both as bridge-only.
- **State today:** deliberate and recorded — ADR-0004 closed the port-exposure observation with "no ports are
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
