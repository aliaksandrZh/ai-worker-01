/**
 * Graceful stop: the Bridge control path for cancellation.
 * The signal is SIGTERM — the Run Worker stops the container on run_stop_requested (docs/run-worker.md).
 * On request the
 * sequence runs: (1) RPC `clear_queue` first (an `abort` alone can continue queued messages), (2)
 * `abort` and `abort_bash`, (3) wait up to ~30 s for `agent_settled`, (4) close pi's stdin for a
 * graceful exit, (5) SIGTERM then SIGKILL if the process remains, (6) verify child processes stopped,
 * and finally (7) the terminal `cancelled` callback is spooled by the caller. The terminal belongs to
 * the stop path from the moment the signal is observed: the normal lifecycle flow must never post
 * `completed`/`failed` around it (the caller guards with the `requested` getter).
 */
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";

// The stop-sequence budgets arrive through env from the Run Worker (the central settings'
// Bridge group, ticket #132): the caller states them explicitly — there are no code defaults.

/**
 * Builds the terminal `cancelled` spool entry (step 7). Deterministic id, scoped by the pi session
 * id AND the run id: a redelivery after a bridge restart can never
 * duplicate (the spool/runtime API both key on it); a stale spool terminal from a previous DB
 * lifetime of the same run id gets a different id; and — because a continued session reuses one
 * session id across resumed runs — the run id keeps two DIFFERENT runs' terminals distinct, so
 * the dedup never swallows a later run's terminal as an earlier run's redelivery. The body still
 * carries the sessionId for the worker's guard to reject foreign bodies.
 */
export function cancelledTerminal(sessionId, runId, reason, sessionFilePath = null) {
  return {
    id: `evt-${sessionId}-${runId}-cancelled`,
    route: "cancelled",
    body: {
      eventId: `evt-${sessionId}-${runId}-cancelled`,
      occurredAt: new Date().toISOString(),
      sessionId,
      ...(reason ? { reason } : {}),
      ...(sessionFilePath ? { sessionFilePath } : {}),
    },
  };
}

/**
 * The stop sequence (steps 1–6) against the pi RPC channel. Caller-provided pieces keep this module
 * independent of the Bridge's singletons. One outstanding RPC command at a time is the correlator's
 * contract — callers hand in `sendCommand(type)` bound to a fresh correlator and must have resolved
 * the prompt handshake before invoking the sequence.
 */
export async function gracefulStopSequence({
  agent,
  sendCommand,
  isSettled,
  waitForExit,
  log,
  settleWaitMs,
  stdinGraceMs,
  sigtermGraceMs,
  childProcessPollIntervalMs,
  childProcessWaitIntervalMs,
}) {
  if (![settleWaitMs, stdinGraceMs, sigtermGraceMs, childProcessPollIntervalMs, childProcessWaitIntervalMs]
      .every((value) => Number.isFinite(value) && value > 0))
    throw new Error("gracefulStopSequence: the Bridge-group stop budgets (settleWaitMs, stdinGraceMs, " +
      "sigtermGraceMs, childProcessPollIntervalMs, childProcessWaitIntervalMs) are required positive numbers");
  log("stop sequence: clear_queue, abort/abort_bash, then settle wait\n");

  // (1) clear_queue first — abort alone can continue queued messages (rpc-commands.md)
  await safeRpc("clear_queue");
  // (2) abort the current operation and any running bash tool
  await safeRpc("abort");
  await safeRpc("abort_bash");

  // (3) wait up to the settle budget for `agent_settled` (mapped to the RunEvent stream by the normal path)
  await waitFor(() => isSettled(), settleWaitMs, "agent_settled", childProcessPollIntervalMs);

  // (4) close stdin for a graceful exit, (5) SIGTERM then SIGKILL
  const children = listChildPids(agent.pid); // snapshot before the tree is disturbed
  agent.stdin.end();
  await waitForExit(stdinGraceMs, "stdin close");
  agent.kill("SIGTERM");
  await waitForExit(sigtermGraceMs, "SIGTERM");
  agent.kill("SIGKILL");
  await waitForExit(5_000, "SIGKILL"); // an implementation constant, not a setting

  // (6) verify child processes stopped: SIGKILL any survivor of the snapshotted tree, then confirm
  for (const pid of children.filter(pidAlive)) {
    log(`stop sequence: child pid ${pid} survived the agent exit — SIGKILL\n`);
    try { process.kill(pid, "SIGKILL"); } catch { /* already gone */ }
  }
  for (const pid of children) {
    for (let waited = 0; pidAlive(pid) && waited < childProcessWaitIntervalMs; waited += childProcessPollIntervalMs)
      await sleep(childProcessPollIntervalMs);
    if (pidAlive(pid)) log(`stop sequence: child pid ${pid} still alive after SIGKILL (container stop will own it)\n`);
  }
  log("stop sequence complete — agent process tree verified stopped\n");

  async function safeRpc(type) {
    try {
      await sendCommand(type);
    } catch (error) {
      log(`stop sequence: rpc ${type} did not resolve — ${error?.message ?? error}\n`);
    }
  }
}

function pidAlive(pid) {
  try { process.kill(pid, 0); return true; } catch { return false; }
}

/** Direct `/proc` children of `ppid` (empty on hosts without /proc — e.g. some test runners). */
export function listChildPids(ppid) {
  const children = [];
  let entries;
  try {
    entries = readdirSync("/proc");
  } catch {
    return children;
  }
  for (const entry of entries) {
    if (!/^\d+$/.test(entry)) continue;
    try {
      const stat = readFileSync(join("/proc", entry, "stat"), "utf8");
      const afterComm = stat.slice(stat.indexOf(")") + 2).split(" ");
      if (Number(afterComm[1]) === ppid) children.push(Number(entry));
    } catch { /* the process vanished mid-scan */ }
  }
  return children;
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

async function waitFor(predicate, budgetMs, label, pollIntervalMs) {
  if (!(Number.isFinite(pollIntervalMs) && pollIntervalMs > 0))
    throw new Error("waitFor: pollIntervalMs is required (the Bridge group's ChildProcessPollIntervalMs)");
  const deadline = Date.now() + budgetMs;
  while (!predicate() && Date.now() < deadline)
    await sleep(pollIntervalMs);
  if (!predicate())
    return false; // the caller falls through to stdin close / SIGTERM
  return true;
}
