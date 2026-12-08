# Per-run session IDs

> **Status: completed change record.** The rule below is current; the touch-point snippets
> in "Before you start" predate the worker model (ADR-0007 — the Task entity and
> `PlanCommentId` are gone, session continuation via `ResumeRunId` was added since).
> The live behavior is [orchestrator.md](orchestrator.md) §7.

Give every Run a globally unique pi session id: the Orchestrator generates it when the run row is
created, the run row persists it, the worker exports it as container env, and the Bridge opens pi
with `--session-id <id>`. A run created after a DB reset (new id counter, reused run tree on the
host) can then never open or inherit another run's session context — and every session becomes
resumable by id.

This fixes session-context isolation only. A stale spool terminal from a previous life of the same
run id still settles a fresh run as cancelled; scoping terminal eventIds and validating callback
tokens is a separate change.

## Before you start

Locate the four touch points in your tree:

- the agent spawn block in the Bridge (search for `--session-id` in `agents/_runtime/bridge/bridge.mjs`)
- the run input record `RunInput` in `src/Events/Events/RunEvents.cs`
- the run creation site `CreateRunAndScheduleAsync` and the auto-retry site (`HandleRunFailedAsync`'s
  `CreateRunAsync` call) in `src/Orchestration/Orchestrator.cs`
- the container env export in `src/RunWorker/RunWorkerConsumer.cs` (`PI_RUN_ID=...`)

`RunInput` is serialized as jsonb into `orch_run.input` by `CreateRunAsync` — a new field persists
with no schema migration. Old rows deserialize with the field null; the worker falls back to the
legacy behavior for them.

## 1. Add `SessionId` to the run input

`src/Events/Events/RunEvents.cs` — add the field last (JSON options are camelCase; existing rows
without it deserialize as null):

```csharp
public sealed record RunInput(
    string Owner,
    string Repo,
    long ItemNumber,
    long? PrNumber,
    string Command,
    long PlanCommentId,
    string Profile,
    string? AgentBranch,
    string DefaultBranch,
    string? ReviewHeadSha,
    string? SessionId = null) : IEvent
```

The optional initializer keeps every existing construction site compiling; step 2 fills it.

## 2. Generate the id where the run row is created

`src/Orchestration/Orchestrator.cs` — `CreateRunAndScheduleAsync` is the only place fresh runs are
born; pass the input through a `with` clone carrying the new id:

```csharp
var input = new RunInput(workflow.Owner, workflow.Repo, workflow.ItemNumber,
    PrNumber: task.Type is TaskTypes.Review ? workflow.ItemNumber : null,
    Command: commandText ?? task.Type, PlanCommentId: 0,
    Profile: CommandRegistry.ProfileFor(task.Type),
    AgentBranch: task.Type is TaskTypes.Implement ? agentBranch : null,
    DefaultBranch: DefaultBranchFor(workflow.Owner, workflow.Repo),
    ReviewHeadSha: task.Type is TaskTypes.Review ? workflow.HeadSha : null);
input = input with { SessionId = Guid.NewGuid().ToString("N") };
var runId = await state.CreateRunAsync(taskId, input, uow, ct);
```

**Auto-retry must regenerate.** `HandleRunFailedAsync` re-schedules with `run.Input` copied
verbatim — a retry would inherit the failed run's session and, on a reused tree, resume its
context. Clone there too:

```csharp
var newRunId = await state.CreateRunAsync(task.Id, run.Input with { SessionId = Guid.NewGuid().ToString("N") }, uow, ct);
await log.AppendAsync(new RunScheduled(newRunId, task.Id, workflow.Id,
    run.Input with { SessionId = /* the same value passed to CreateRunAsync */ },
    SecretsFor(run.Input.Profile)), uow.Events, ct);
```

Generate the id once into a local and use it in both calls so the row and the event agree:

```csharp
var retryInput = run.Input with { SessionId = Guid.NewGuid().ToString("N") };
var newRunId = await state.CreateRunAsync(task.Id, retryInput, uow, ct);
await log.AppendAsync(new RunScheduled(newRunId, task.Id, workflow.Id, retryInput,
    SecretsFor(run.Input.Profile)), uow.Events, ct);
```

The session id also rides into `/run/input.json` (the Bridge renders the prompt from it) — the
agent can read its own session id from there.

## 3. Export it as container env

`src/RunWorker/RunWorkerConsumer.cs` — in the env list next to `PI_RUN_ID`, with a fallback that
keeps pre-existing runs (rows created before step 1) on the legacy behavior:

```csharp
var env = new List<string>
{
    $"PI_RUN_ID={scheduled.RunId}",
    $"PI_SESSION_ID={scheduled.Input.SessionId ?? scheduled.RunId.ToString()}",
    $"PI_RUN_TOKEN={token}",
    ...
```

## 4. Open pi with it

`agents/_runtime/bridge/bridge.mjs` — declare it with the other required env (fail-closed, like
`PI_RUN_ID`):

```js
const runId = env.PI_RUN_ID || fail("PI_RUN_ID is required");
const sessionId = env.PI_SESSION_ID || fail("PI_SESSION_ID is required");
```

and use it in the spawn block:

```js
const agent = spawn(agentBin, [
    ...agentArgs,
    "--session-dir", sessionDir,
    "--session-id", sessionId,
], { cwd: workspace, env, stdio: ["pipe", "pipe", "pipe"] });
```

`--session-id` means: use the current directory's existing session with this id, creating it
otherwise. Because the id is a GUID, "otherwise" (a fresh session) is the only branch a new run can
take — even inside a reused run tree. A same-run reprovision (worker restart) takes the other
branch and reopens its own session, which is the desired idempotent recovery.

## 5. Verify

1. Rebuild and start everything:

   ```bash
   task rebuild && task run && task build-agents
   ```

2. Admit a run (e.g. an `@bot /start` comment), then check the id traveled the whole chain:

   ```bash
   # run row + RunScheduled event carry it
   docker compose --env-file deploy/.env -f deploy/compose.yaml exec postgres \
     psql -U pi_agent -d pi_agent -c \
     "SELECT id, input->>'sessionId' FROM orch_run ORDER BY id DESC LIMIT 1;"
   # container got it
   docker exec pi-session-<runId> env | grep PI_SESSION_ID
   # pi opened a session file for it — the bridge boot log prints the discovered path
   docker logs pi-session-<runId> | grep "pi session file"
   ```

   The discovered path must reference the new session id; the Bridge reports the same path in
   terminal payloads (`sessionFilePath`).

## Restoring a session (session-continuation resumes)

Profiles flagged `true` in the settings file's `Orchestrator:ProfileResumeSession` (ADR-0011) resume a parked Workflow by
CONTINUING the previous Run's pi session: the Orchestrator's resume clones the previous run's
`SessionId` into the new run's input plus a `ResumeRunId` pointer, and the worker mounts that
run tree's `session/` directory — pi reopens
the session by id inside it. Everything else (workspace, logs, spool, input.json) stays the new
run tree's; auto-retry always regenerates a fresh session id and clears the pointer. The
`sessionFilePath` in the terminal payloads remains diagnosability only.

## Gotchas

- The Bridge validates env fail-closed (`PI_RUN_ID is required`): any container started from an
  old image without step 4 crashes at boot — rebuild agent images (`task build-agents`) whenever
  `agents/_runtime` changes.
- `--session-id` is scoped to the working directory the agent spawns in (`/workspace`). Uniqueness
  is only *required* per directory, but the GUID makes it global — that global uniqueness is what
  survives a DB reset plus tree reuse.
- `orch_run.input` rows written before this change deserialize `SessionId` as null; the step-3
  fallback keeps them bootable, but their sessions stay addressable by the legacy run-id-based id.

## 6. Instance-scoped callbacks

The session id above fixes which pi session a run opens; it does not stop a stale callback from
the *previous* life of a run id from settling the fresh run. Two lifetime-bound artifacts key on
the run id today: the Bridge's deterministic terminal eventIds (`evt-<runId>-cancelled` and
friends, spool filenames included) and the spool itself. If a DB is reset while a run tree on the
host still holds an undelivered spool terminal, the fresh run boots, and ~2 s later the old
terminal is redelivered — the run is settled as cancelled before the agent does any work (the
run-5 incident).

Three coordinated changes close that hole:

1. **Terminal ids are scoped by the session id AND the run id.** Every terminal builder —
   `cancelledTerminal` (`agents/_runtime/bridge/stop.mjs`), `completedTerminal`
   (`agents/_runtime/bridge/terminal.mjs`), and the Bridge's failure terminal (`terminalBody` in
   `agents/_runtime/bridge/bridge.mjs`) — ids are `evt-<sessionId>-<runId>-cancelled` /
   `-terminal` / `-failed`, and each terminal body now carries `sessionId`. Two reasons for the
   double scope: a stale spool entry from a previous lifetime can never collide with this run's
   terminal, and — because a CONTINUED session reuses one pi session id across resumed runs —
   the run id keeps two different runs' terminals distinct, so the EventLog dedup never swallows
   a later run's terminal as an earlier run's redelivery (the run-12 incident). Belt and
   suspenders: the store's dedup key is scoped by the run too — `ux_events_run_event_id
   (type, run_id, payload->>'eventId')` for run-scoped events, the global `(type, eventId)` key
   remains for run-less events only (the git-sync content fingerprints; migration
   `20261130000000_DedupScopeRunId`). Terminal bodies self-identify as foreign via `sessionId`
   (the worker's strict guard, below). Non-terminal entries (tool callbacks, events, heartbeats)
   keep their run-id-scoped eventIds — and since the strict guard requires sessionId on every
   callback, the Bridge's `post()` stamps it into **every** outgoing body at the single delivery
   choke point (`agents/_runtime/bridge/bridge.mjs`): a body that already names a session keeps
   its own, everything else gains the run's session id.

2. **The Bridge opens pi with the session id** (step 4) and declares `PI_SESSION_ID` fail-closed
   like `PI_RUN_ID`.

3. **The worker guards settlement on the session id — strict.** In `HandleCallbackAsync`
   (`src/RunWorker/RunWorkerConsumer.cs`), right after the registry lookup and above the route
   switch: parse `sessionId` from the callback body (tolerantly, like `ParseGitFacts`). If it is
   not exactly the in-flight run's `Input.SessionId` — a mismatch **or a missing one** — log
   `run {run}: callback from session {sid} skipped (current session {cur})` and return without
   appending anything. Sitting above the switch covers completed/failed/cancelled AND the tool
   route (a stale tool callback would otherwise post events on the item stream).

The guard rule: **a callback settles this run only if its body names the run's own session.**
There is no legacy tolerance: a session-less body (pre-fix spool entries, mixed-version bridges)
is not ours and is skipped. A mixed-version deploy (new app-host, old agent images) fails every
run visibly at settlement — rebuild both sides together (`task rebuild && task build-agents`).

4. **Provisioning wipes the run tree's spool.** `RunTree.Ensure` deletes and recreates `spool/`
   (the `.terminal-delivered` marker lives inside it) on every provisioning. A reprovision means
   the previous attempt never settled, so its undelivered entries belong to a dead attempt — and
   pre-fix entries carry no sessionId, so the guard alone cannot attribute them. The wipe removes
   them at the source; the guard stays as the second line for anything that arrives after the
   wipe.

## Run identity follows the same pattern (ADR-0009)

The session id fixed which pi session a run opens; the *run identity* itself stayed
numeric — and a numeric id is only unique per event-log database era, while the
`runtime/runs` tree, the container name and the Bridge-facing `PI_RUN_ID` outlive eras
(issue #71: a fresh-era run remapped provisioning onto a previous era's run tree, and the
agent worked inside a clone of a different repository). [ADR-0009](adr/0009-run-guid-provisioning.md)
extends the same principle to the run: the Orchestrator generates a globally unique
**Run GUID** on every fresh run row, and provisioning keys on it (`run-<guid>` tree,
`pi-session-<guid>` container, `pi.run.id` label, `PI_RUN_ID` and the eventIds the Bridge
derives from it). Workspace, session and container now rotate together on every new run,
in every era. Legacy (pre-guid) rows fall back to the numeric naming, exactly as the
session id's own fallback does.
