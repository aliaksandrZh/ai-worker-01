# GitHub Sync — interface contract

> The adapter at the GitHub side of the EventLog ([ADR-0006](adr/0006-github-sync-and-no-snapshot.md)).
> **Interfaces only — no implementation.** It is the only module that knows GitHub's
> shape: REST polling, the command grammar, and the sync-event vocabulary. It has zero
> loop knowledge and never writes to GitHub.

## What it does

Polls the configured repositories and appends (detection is stateless — each cycle re-reads
the working set and appends content-fingerprinted events; the EventLog's unique
`(type, eventId)` index silently drops an unchanged re-detection, so the fingerprint is the
cursor — there is no cursor table):

1. **Sync events** — raw normalized GitHub state changes (vocabulary below);
2. **`user_command`** — the derived event when a `comment_changed` carries a bot-mention
   directive: GithubSync parses the grammar, resolves the command author's permission
   (one API call per command) and appends the typed event with the permission and the
   trailing text in the payload. Command parsing happens here and nowhere else.

The command surface is exactly `start`, `stop`, `resume` ([ADR-0007](adr/0007-one-worker-agent-per-issue-no-project-tracking.md),
GLOSSARY "Command"): any other directive a bot-mention comment may carry is dropped at
derivation — the worker has no stage commands (`/triage`, `/to-spec`, `/plan`, `/code`
are gone with the pipeline). There are no label or board-column triggers either: the
worker starts on a `/start` comment, and only a review on the linked PR can wake it
besides commands ([flows/README.md](flows/README.md) wake rules).

## Sync events

| Event | Carries |
|---|---|
| `item_changed` | issue/PR: title, body, state (open/closed), labels — the item's whole visible state; the eventId fingerprints all of it, so a label change is an item change |
| `item_closed` | explicit terminal beat when state → closed |
| `comment_changed` | added / edited / **deleted** (tombstone flag — deletions stay visible) |
| `review_added` | submitted review: verdict + body + inline comments |
| `pr_updated` | new commits on the PR (head sha) |

Stream key: the root item when derivable, otherwise a repo-level stream.

## Invariants

1. **Fingerprints, not mirrors.** Detection is stateless: every emitted event carries a
   content-fingerprinted `eventId` (id + timestamp + content hash), and the EventLog's unique
   `(type, eventId)` index drops an unchanged re-detection. The sync never stores GitHub
   content, and Postgres gains no GitHub-shaped tables. Only open items are synced — a closed
   item leaves the working set and gets only its `item_closed` terminal beat.
2. **Deletions are events.** A removed comment is a tombstone `comment_changed`,
   never a silent absence.
3. **Permission travels in the event.** `user_command` carries the author's resolved
   permission; the Orchestrator gates on the payload and never reads GitHub.
4. **The grammar lives here.** The command set is defined separately from the loop;
   when it changes, this module is the only code that notices.
5. **Read-only module.** Every GitHub call it makes is a read.
6. **Single instance.** There is no cursor-claim machinery to distribute repositories
   across instances — running a second sync worker would double-append commands.

## Configuration knobs

| Knob | Meaning |
|---|---|
| `Workers:Poller:Enabled` | run the sync on this instance (standard consumer gating) |
| `PollInterval` | per stream-type polling cadence |
| repositories | the `orch_repository` table (registered repositories, managed through the AppHost's `/ui` — ADR-0010): resolved from the database at the top of every cycle, so UI changes apply without restart |
