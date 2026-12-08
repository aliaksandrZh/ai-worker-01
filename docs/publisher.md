# Publisher — interface contract

> The EventLog consumer that performs the control plane's GitHub writes
> ([ADR-0005](adr/0005-github-publisher.md)). Since ADR-0008 it owns **two write kinds
> only** — Status labels and system notifications; the agent publishes its own content
> (comments, the PR) via `gh`. **Interfaces only — no implementation.**

## Events

Consumed (emitted only by the Orchestrator):

| Event | Covers |
|---|---|
| `publish_comment` | a **system notification** — Orchestrator-authored content: command rejections, run failures with exhausted retries (except the silent image-missing park), incomplete-delivery parks |
| `publish_label` | one Status label mutation: `add` posts the label, `remove` deletes it (including absent-label removals — the desired end state) |

Emitted: nothing. The PR-publication beats (`pr_published`, `publish_failed`) are gone
with `publish_pr` (ADR-0008): the agent creates the PR itself and reports it; delivery
keys on run completion reading the Run's `pr_reported` event
([orchestrator.md](orchestrator.md)).

**Label writes are Status labels only.** The fixed status vocabulary (`grilling` /
`writing-spec` / `implementing` / `verifying` / `delivered`, plus the `awaiting-user` overlay) is the
one label set the Publisher writes; AI-scope trigger labels stay read-only — adding one
is a human act. There is no review submission and no board write.

## Idempotency key

Every `publish_*` event carries a deterministic key; the Publisher never performs the
same publication twice, whatever the redelivery count. The key is checked against the
marker table before the call; the marker is written immediately after the call succeeds —
the pre-call check plus the marker make a redelivery a no-op.

| Publication | Key |
|---|---|
| System notification (run failures, parks) | `notification:{workflowId}:{sha256(body)}` — keyed on the body, so a redelivered trigger cannot duplicate the notice |
| Command rejection | `rejected:{owner}/{repo}#{itemNumber}:{sha256(reason)}` |
| Status label (add/remove on a progress switch) | `label:{workflowId}:{runId}:add\|remove:{label}` |
| `awaiting-user` overlay (the park) | `label:{workflowId}:park:{causationId}:add:{label}` — keyed on the triggering event's causation id, so a redelivered park cannot re-publish while every distinct park applies the overlay again |

Agent-authored content (comments, the PR) carries no control-plane idempotency: the
duplicate-content risk on retries is accepted (ADR-0008) and the PR is structurally
protected by `gh pr create`'s fail-fast on an existing PR for the branch.

## Error handling

Each `publish_*` event is **one atomic GitHub mutation** (one REST call). There are no
partial publications; safe to re-run from scratch on retry.

| Error class | Examples | Reaction |
|---|---|---|
| Transport | network error, timeout | throw → visibility timeout → redelivery (`attempt` grows); after `MaxAttempts` → dead-letter |
| GitHub 5xx | 500 / 502 / 503 / 504 | same as transport |
| Rate limit | 403/429 with `X-RateLimit-Remaining: 0`, secondary limits, `Retry-After` | same as transport; the `VisibilityTimeout` knob is sized above a typical rate-limit window, so precision beyond "wait and retry" is not modelled |
| Gone | 404 (issue deleted), 422 (invalid payload) | dead-letter immediately — retrying cannot succeed; the event stays for inspection and replay |
| Permission | 401 (bad token), 403 (not rate-limit) | dead-letter immediately — a configuration incident, not a transient failure |

Dead-lettered publication is visible in the DB and replayable; nothing notifies about
it.

## Invariants

1. **Two write kinds.** Status labels and system notifications — everything else on
   GitHub is written by the agent itself via `gh` (ADR-0008); the Publisher contains
   only code the control plane uniquely needs.
2. **Ordered publication.** `publish_*` events ride the root item's stream — label
   state and notices appear on GitHub in event order, consistent with orchestration,
   with no extra coordination.
3. **Key-once.** Same key → at most one publication, regardless of redelivery count.
4. **Status-label writes only.** The Publisher's label surface is the fixed status
   vocabulary (and the awaiting-user overlay); AI-scope trigger labels are never written.
5. **Emission is Orchestrator-only.** Agents never emit `publish_*`; their tool calls
   reach the Orchestrator as tool events, which decide and emit.

## Configuration knobs

| Knob | Meaning |
|---|---|
| `Workers:Publisher:Enabled` | run the publisher on this instance |
| `PI_AGENT_GITHUB_PAT_FILE` | the credential the Publisher actually reads (`PublisherServiceCollectionExtensions`) — as of now the sync-side read PAT path, which looks like a wiring bug: `PI_AGENT_GITHUB_WRITE_PAT_FILE` is set in compose but read by no code |
| `VisibilityTimeout`, `MaxAttempts`, `Batch` | inherited from the EventLog contract |
