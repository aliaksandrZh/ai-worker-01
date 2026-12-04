# Publisher — interface contract

> The EventLog consumer that performs every GitHub write ([ADR-0005](adr/0005-github-publisher.md)),
> implementing the publication rule of ADR-0001. **Interfaces only — no implementation.**

## Events

Consumed (emitted only by the Orchestrator):

| Event | Covers |
|---|---|
| `publish_comment` | the Spec, progress notes, notifications — an issue or PR comment |
| `publish_pr` | PR creation after a Run completes with git facts; later update against the published PR |
| `publish_label` | one Status label mutation: `add` posts the label, `remove` deletes it (including absent-label removals — the desired end state) |

Emitted (the beats the Orchestrator consumes back):

| Event | Meaning |
|---|---|
| `pr_published` | a PR create succeeded — carries the real PR number GitHub assigned; the Orchestrator records it as the Workflow's head PR number and flips the Workflow `delivered` |
| `publish_failed` | a `publish_pr` died permanently — announced before dead-lettering so the Orchestrator can park the Workflow waiting on that PR |

**Label writes are Status labels only.** The fixed status vocabulary (`grilling` /
`writing-spec` / `implementing` / `delivered`, plus the `awaiting-user` overlay) is the
one label set the Publisher writes; AI-scope trigger labels stay read-only — adding one
is a human act. There is no review submission and no board write: reviews stay on the
human side of the loop, and the board is out of V1 (ADR-0007).

## Idempotency key

Every `publish_*` event carries a deterministic key; the Publisher never performs the
same publication twice, whatever the redelivery count:

```
{kind}:{source}
```

- `kind` — `specs` / `progress` / `notification` / `pr` / `label`;
- `entityId` — the GitHub entity reference when it exists (`#123` for issue/PR
  comments, `pr#N` for PR updates); for PR creation it is absent (the PR does not exist
  yet — the key binds the attempt to the Workflow instead);
- `source` — the orchestration source of the artifact, derived from Workflow and Run
  ids only (no task ids anywhere — the Task entity is deleted):

| Publication | Source |
|---|---|
| Spec comment | `specs:{workflowId}:{runId}` |
| Progress note | `progress:{workflowId}:{runId}:{sha256(note)}` |
| Notification | `notification:{workflowId}:{sha256(body)}` |
| PR | `pr:{workflowId}:{runId}` |
| Status label | `label:{workflowId}:{runId}:add\|remove:{label}` |
| awaiting-user overlay | `label:{workflowId}:park:{causationId}:add:{label}` — keyed on the triggering event's causation id, so a redelivered park cannot re-publish while every distinct park applies the overlay again |

The key is checked against the marker table before the call; the marker is written in
the same transaction as the successful call.

## Error handling

Each `publish_*` event is **one atomic GitHub mutation** (one REST call or one GraphQL
mutation). There are no partial publications; multi-step flows are read-before-write
and safe to re-run from scratch on retry.

| Error class | Examples | Reaction |
|---|---|---|
| Transport | network error, timeout | throw → visibility timeout → redelivery (`attempt` grows); after `MaxAttempts` → dead-letter |
| GitHub 5xx | 500 / 502 / 503 / 504 | same as transport |
| Rate limit | 403/429 with `X-RateLimit-Remaining: 0`, secondary limits, `Retry-After` | same as transport; the `VisibilityTimeout` knob is sized above a typical rate-limit window, so precision beyond "wait and retry" is not modelled |
| Gone | 404 (issue/PR deleted), 422 (invalid payload, head branch vanished) | dead-letter immediately — retrying cannot succeed; the event stays for inspection and replay |
| Permission | 401 (bad token), 403 (not rate-limit) | dead-letter immediately + one user-facing notification — a configuration incident, not a transient failure |

Dead-lettered publication is visible in the DB and replayable; the notification about
it is best-effort (a dead-lettered notification is recorded, not re-notified).

## Invariants

1. **Single write credential.** The Publisher holds the only GitHub write PAT (the
   worker's git push credential is the other one, by ADR-0001's carve-out); read-only
   tokens stay with the readers.
2. **Ordered publication.** `publish_*` events ride the root item's stream — artifacts
   appear on GitHub in event order, consistent with orchestration, with no extra
   coordination.
3. **Key-once.** Same key → at most one publication, regardless of redelivery count.
4. **Status-label writes only.** The Publisher's label surface is the fixed status
   vocabulary (and the awaiting-user overlay); AI-scope trigger labels are never written.
5. **Emission is Orchestrator-only.** Agents never emit `publish_*`; their tool calls
   reach the Orchestrator as tool events, which decide and emit.

## Configuration knobs

| Knob | Meaning |
|---|---|
| `Workers:Publisher:Enabled` | run the publisher on this instance |
| `Publisher:PatFile` | the write credential (mounted read-only secret) |
| `VisibilityTimeout`, `MaxAttempts`, `Batch` | inherited from the EventLog contract |
