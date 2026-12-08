# Run identity: GUID-keyed provisioning

The numeric run id is only unique per event-log database era, while the on-disk
`runtime/runs` tree outlives eras: after a DB reset the id counter restarts and provisioning
silently remapped new runs onto previous-era leftovers — issue #71's incident had an agent
working inside a clone of a *different repository* (and docker refusing reused container
names). We decided that the Orchestrator generates a globally unique **Run GUID** at every
fresh run-row creation (auto-retry included; a session-continuation resume may inherit the
pi session id but always gets a fresh GUID), and that all filesystem and container
provisioning keys on it: the run tree directory `run-<guid>`, the container name
`pi-session-<guid>`, the `pi.run.id` label, the exported `PI_RUN_ID` (and through it the
Bridge's terminal, tool and heartbeat eventIds), and the session-continuation mount pointer.

Considered options:

- **Promoting the pi session id to the primary identity** (the issue's alternative) —
  rejected: a session-continuation resume intentionally *inherits* the SessionId across
  runs, while every run must keep its own tree, logs, spool and input.json; keying the tree
  by SessionId would collapse a resumed run onto the previous run's tree.
- **Backfilling GUIDs onto legacy rows** — rejected: `RunInput` is jsonb, pre-guid rows
  deserialize the field null, and provisioning falls back to the numeric name (the
  session-id fix's precedent, git history: docs/run-session-id.md).
- **Belt guards on top** (a provisioning-time identity stamp plus an entry-side
  foreign-workspace refusal) — rejected for now by owner decision: with a fresh GUID on
  every run the collision window is closed at the source, and the guards would add
  destructive-by-default logic for a scenario that can no longer occur.
- **Automatic stale-tree cleanup at worker startup** — rejected by owner decision: legacy
  `run-<numeric>` trees become unreachable garbage, and the operator cleans them manually.

Consequences: numeric ids remain the Event Log's ordering/settling keys and the run
registry's key (`run_container` keeps its numeric PK; callback addressing is token-based,
so it never depended on the tree name). No schema migration is needed — the GUID travels
inside the run input. Existing numeric-named trees are never touched by new runs; the
registry's stored docker container id keeps addressing stop/inspect regardless of naming.
