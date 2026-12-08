# Settings in a committed settings.json with reload

Configuration was scattered across `deploy/.env`, `deploy/config/system.json`,
`deploy/config/repositories.json`, C# Options-class defaults, and hardcoded values, with
one de-facto config for everything. We decided: **system (global) settings live in
`deploy/config/settings.json`** — committed to the repo, every value explicit, read with
reload-on-change (`IOptionsMonitor`), so editing the mounted file applies without a
restart. Options classes become DTOs without defaults: a missing or invalid key is an
explicit error at its read site (startup validation fails fast for startup-read groups).
Whether a consumer reads a value once at startup or at the point of use is decided per
consumer in code. There are no run-scheduled settings snapshots: Runs read settings
live, so an operator can unstick a hung Run by editing the file mid-run — two
exceptions: profile secret *names* and `profile_resume_session` stay frozen into
`run_scheduled` as today (mounted secret files cannot change mid-run anyway), and
`ProvisionMode` is read once when a Workflow's VM is provisioned and stored on the
provisioning record as a fact — a mid-run mode flip must not move provisioning between
the host daemon and the VM (ADR-0010's isolation).

**Amendment (the machine plane collapses into the file, ticket #132):** there is no
separate machine plane — every machine value (the Incus endpoint, certificate path and
fingerprints, the project, the bridge IP, the registry port, the PAT file paths, the
stub levers, the provisioning posture, the Run Worker's bind targets) is a
`deploy/config/settings.json` key in its own group, like every other setting. The
committed file carries this machine's values; `deploy/.env` keeps only what compose
itself consumes or interpolates (`POSTGRES_*`, the published host ports — paired with
the settings mirror where one exists —, the bind paths `STORAGE_*`/`SECRETS_*`,
`INCUS_BRIDGE_IP`, the Grafana admin credentials), and while compose still forwards
`Section__Name` lines, those lines are *overrides*: the host loads the settings file
UNDER the environment variables, so env wins only where the machine must differ. The
agent containers' internal paths stay in the settings file's Bridge group (the worker
injects them into the container, and they double as the container bind targets so mounts
and runtime can never disagree). The posture is an agent-level knob in the larger
picture — a repository/agent-scoped value later, not a system setting.

The **repository registry is the only configuration that lives in Postgres**:
`repositories.json` is deleted and the registry becomes rows
(owner/name/enabled/allowlist/PR base branch). `system.json` is deleted too.

Post-mortem "which values was this Run under" is answered by the committed file's git
history plus the fact columns on provisioning records; there is no settings audit table.

## Considered Options

- **`appsettings.json`** — rejected: runtime edits need a *directory* bind (single-file
  binds break on atomic rename), and `deploy/config` is already the mounted config
  plane; a dedicated file also keeps product settings out of the platform file.
- **Database store for these settings** — deferred, not rejected: repository-specific
  VM-image and agent settings are a future candidate for Postgres once per-repository
  variation materializes.

## Consequences

- `system.json` and `repositories.json` are deleted; tests configure by writing or
  omitting keys in a fixture `settings.json` (the "value absent" case is a missing key).
- The Bootstrap reports missing or invalid keys in `settings.json` like it does for
  `deploy/.env`; nothing generates the file.
- Agent settings — profiles, Agent packages, what is baked into images — are out of
  scope and untouched.
