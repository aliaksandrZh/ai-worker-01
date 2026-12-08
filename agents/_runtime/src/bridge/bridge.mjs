#!/usr/bin/env node
/**
 * Runtime Bridge — the supervisor INSIDE the agent container. Not a Pi
 * extension: it launches the agent CLI in `--mode rpc` (real Pi baked via PI_AGENT_BIN/PI_AGENT_ARGS;
 * the stub image keeps its pi-RPC-shaped protocol agent), reads the stdout JSONL
 * event stream (the realtime source; the session .jsonl is history), maps pi → RunEvent, spools every
 * callback to the durable per-Run spool BEFORE sending, turns each observed completed, error-free
 * communication tool call into a `tool` route callback (the manifest-listed COMMUNICATION tools,
 * deterministic eventId — docs/run-worker.md 'Communication tool callbacks'), retries network/5xx/429 with the same
 * eventId, coalesces heartbeats to the latest value, never drops lifecycle/terminal callbacks,
 * enforces the ONE completion mandate after every `agent_settled` (the hardcoded `report_completion`
 * must have an OBSERVED error-free completed execution; a settle without it is nudged back into the
 * same RPC session at most PI_COMPLETION_NUDGES times — a denied call fails immediately, exhausted
 * nudges or an agent exit fail the run with `outcome_missing`) and delivers the terminal `completed`
 * (or `failed`) callback — the delivery cycle ends only on the worker's `/events` endpoint's persistence
 * acknowledgement. On route `events` it forwards ONLY the RunEvent types listed in the profile
 * manifest's `forward_progress_events` (agents/<profile>/agent.json): an empty or missing/invalid list
 * forwards nothing — the mapper and the in-bridge derived state keep running unfiltered, and the
 * routes `tool`/`completed`/`failed`/`cancelled` are outside the filter and always pass. Before
 * the task prompt it probes pi's `/mcp` status (the FULL failure reason incl. the server's stderr
 * — `mcp_unavailable` on a failed server, before any work). It also captures Pi stdout/stderr plus
 * its own diagnostics into the per-Run log trio.
 */
import { spawn } from "node:child_process";
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { openSpool } from "./spool.mjs";
import { EventMapper, isSuccessfulToolEnd, normalizeToolName } from "./events.mjs"; // the mapper owns the observed-tool-call stream
import { RpcCorrelator, promptDisposition } from "./rpc.mjs";
import { openLogs } from "./logs.mjs";
import { gracefulStopSequence, cancelledTerminal } from "./stop.mjs";
import { renderPrompt, completionNudgePrompt } from "./prompt.mjs";
import { completedTerminal, gitFacts } from "./terminal.mjs";

const env = process.env;
// Every required read goes through the requiredEnv/requiredInt/requiredIntList helpers —
// ONE fail-loud idiom for the whole contract. The values arrive as env from the Run
// Worker: the per-Run credentials (PI_RUN_ID / PI_SESSION_ID / PI_RUN_TOKEN minted at
// run_scheduled — ADR-0001) and the Bridge group of the central settings file
// (deploy/config/settings.json, ADR-0011 — ticket #132): the container's paths, timings
// and budgets. The image carries no second copy, so nothing here is ever defaulted.
const runId = requiredEnv("PI_RUN_ID");
// the Orchestrator's globally unique pi session id: opens pi with
// `--session-id` and scopes the terminal eventIds — a reused run tree can never reopen another
// run's session, and the worker's callback guard keys on this id.
const sessionId = requiredEnv("PI_SESSION_ID");
const baseUrl = requiredEnv("PI_CALLBACK_BASE_URL").replace(/\/$/, "");
// the per-run token: the only credential the container holds — it authorizes appending
// events for this run and nothing else (ADR-0001)
const runToken = requiredEnv("PI_RUN_TOKEN");
// the run input (docs/run-worker.md): pointers written by the worker into the run tree
const inputFile = requiredEnv("PI_INPUT_FILE");
const workspace = requiredEnv("PI_WORKSPACE");
const sessionDir = requiredEnv("PI_SESSION_DIR");
const httpDeliveryTimeoutMs = requiredInt("BRIDGE_HTTP_DELIVERY_TIMEOUT_SECONDS") * 1000;
const backoffs = requiredIntList("BRIDGE_RETRY_BACKOFF_SECONDS");
const terminalRetrySeconds = requiredInt("BRIDGE_TERMINAL_RETRY_INTERVAL_SECONDS");
const emptySpoolPollMs = requiredInt("BRIDGE_EMPTY_SPOOL_POLL_INTERVAL_MS");
const rpcCommandTimeoutMs = requiredInt("BRIDGE_RPC_COMMAND_TIMEOUT_MS");
const maxLogBytes = requiredInt("PI_MAX_LOG_MB") * 1024 * 1024;
const logsDir = requiredEnv("PI_LOGS_DIR");
const spoolDir = requiredEnv("PI_SPOOL_DIR");
const terminalMarker = join(spoolDir, ".terminal-delivered");
// the image is the sole source of the runtime configuration — the baked env picks the
// agent binary and its fixed flags; the Bridge appends only the per-Run session flags.
// The agent process runs with cwd = the workspace (that cwd is pi's project scope). The stub default
// therefore resolves its agent module ABSOLUTELY (a relative arg would miss from /workspace).
const agentBin = env.PI_AGENT_BIN || "node";
const defaultStubAgent = fileURLToPath(new URL("../../stub-agent/pi-stub.mjs", import.meta.url));
const agentArgs = (env.PI_AGENT_ARGS || defaultStubAgent).split(" ").filter(Boolean);
// the ONE completion mandate (docs/flows/tools.md completion rule): the agent MUST call the
// hardcoded `report_completion` before the run can settle `completed` — the observed call is the
// "work is done" signal the control plane turns into the task's terminal state. A settle without
// the call is nudged back into the same RPC session (a follow-up prompt) at most PI_COMPLETION_NUDGES
// times, then fails the run with `outcome_missing` (the task ends Failed).
const COMPLETION_TOOL = "report_completion";
// the nudge budget is baked image env (the Dockerfile's PI_COMPLETION_NUDGES — an image
// contract, not a Bridge-group setting), so it keeps its clamp here
const completionNudges = (() => {
  const parsed = Number(env.PI_COMPLETION_NUDGES);
  return Number.isFinite(parsed) && parsed >= 0 ? Math.floor(parsed) : 2;
})();
// the /mcp status probe waits for pi's status notify EVENT-DRIVEN; the deadline only bounds the
// pathological no-notify case (agents that never notify — e.g. the non-mcp_failed stub behaviors)
const mcpProbeTimeoutMs = clampSeconds(env.PI_MCP_PROBE_TIMEOUT_SECONDS, 5) * 1000;
const heartbeatSeconds = clampSeconds(env.PI_HEARTBEAT_SECONDS, 15);
const eventCadenceSeconds = clampSeconds(env.PI_EVENT_CADENCE_SECONDS, 5);

/** One readable console line per mapped RunEvent (the mapper's stream — only the allow-listed
 * route-`events` types actually reach the durable spool and the worker's `/events` endpoint). */
function echoRunEvent(body) {
  const payload = body.payload ?? {};
  let detail = "";
  if (typeof payload.toolName === "string") detail = ` ${payload.toolName}`;
  if (body.type === "assistant_output" && typeof payload.text === "string") {
    const flat = payload.text.replace(/\s+/g, " ");
    detail = ` ${flat.slice(0, 160)}${flat.length > 160 ? "…" : ""}`;
  }
  process.stdout.write(`agent: ${body.type}${detail}\n`);
}

function fail(message) {
  process.stderr.write(`bridge: ${message}\n`);
  process.exit(4);
}
// every Bridge-group value arrives through env from the Run Worker (the settings file's
// Bridge group, ticket #132) — a missing value is a wiring bug, never a default to hide
function requiredEnv(name) {
  const value = env[name];
  if (typeof value !== "string" || value.length === 0)
    fail(`${name} is required (the Run Worker injects the central settings' Bridge group)`);
  return value;
}
function requiredInt(name) {
  const parsed = Number(requiredEnv(name));
  if (!Number.isFinite(parsed) || parsed <= 0)
    fail(`${name} must be a positive number (got: ${env[name]})`);
  return parsed;
}
function requiredIntList(name) {
  const values = requiredEnv(name).split(",").map((part) => Number(part.trim()));
  if (values.length === 0 || values.some((value) => !Number.isFinite(value) || value <= 0))
    fail(`${name} must be a comma-separated list of positive numbers (got: ${env[name]})`);
  return values;
}
function clampSeconds(value, fallback) {
  const parsed = Number(value);
  return Number.isFinite(parsed) && parsed > 0 ? parsed : fallback;
}
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

const bootLine = `bridge ${runId} boot (agent: ${agentBin} ${agentArgs.join(" ")})\n`;
// console mirror: `docker logs <agent container>` shows the run's activity, not just the entry's
// clone line; the durable per-Run trio (/logs/*) remains the source of truth.
const log = (line) => {
  process.stdout.write(line);
  logs.write("bridge.log", line);
};
const logs = openLogs(logsDir, maxLogBytes, bootLine); // the trio keeps the boot line
process.stdout.write(bootLine);                        // and the container stdout mirrors it

// Two startup knobs, both from the profile manifest (agents/<profile>/agent.json, baked at
// /opt/pi-agent/profile — the same file agent-entry reads clone_mode from):
// - `forward_progress_events` — the route-`events` forward allow-list (the built-in lifecycle/
//   progress RunEvents only). An empty list — or a missing field, a non-array, or an unreadable
//   manifest — forwards NOTHING on route `events`; only listed types reach the durable spool and
//   the worker's `/events` endpoint. A consumer-facing knob only: the EventMapper and the in-bridge derived state
//   run unfiltered regardless. Routes `tool`/`completed`/`failed`/`cancelled` are separate paths
//   and are always delivered.
// - `tools` — the agent's tool availability (agent.json). The route-`tool` wire is its
//   intersection with the communication vocabulary of agents/_runtime/tools.json (the carrier
//   classification: what the tool IS): each observed completed, error-free call of a listed
//   COMMUNICATION tool becomes exactly one `tool` route callback (docs/run-worker.md
//   'Communication tool callbacks'). A listed tool outside the vocabulary (there are no other
//   carriers left, T4) or an unknown name never routes. Missing/invalid manifest or registry →
//   empty: no route-`tool` callbacks.
//   report_completion is terminal-only, never a `tool` callback.
// - `initial_prompt` — the profile's boot-instructions file (sent as the head of the ONE task
//   prompt); absent/empty/unreadable → the pointers-only prompt goes out unchanged.
const { forwardEvents, routeTools, initialPrompt } = (() => {
  try {
    const manifest = JSON.parse(
      readFileSync(join(env.PI_CODING_AGENT_DIR || "/opt/pi-agent/profile", "agent.json"), "utf8"));
    const registry = JSON.parse(readFileSync(new URL("../../tools.json", import.meta.url), "utf8"));
    const stringSet = (value) =>
      new Set(Array.isArray(value) ? value.filter((entry) => typeof entry === "string") : []);
    const communication = new Set(Object.entries(registry?.tools ?? {})
      .filter(([, spec]) => spec?.carrier === "communication")
      .map(([name]) => name));
    // `initial_prompt` — the profile's boot instructions, sent once as the head of the ONE task
    // prompt (pi RPC allows one outstanding prompt, so prompt messages are combined, not queued).
    // Declared but unreadable → warn and continue without the boot section; the pointers prompt
    // still goes out.
    let boot = "";
    if (typeof manifest.initial_prompt === "string" && manifest.initial_prompt.trim().length > 0) {
      try {
        boot = readFileSync(manifest.initial_prompt, "utf8").trim();
      } catch (err) {
        process.stderr.write(`bridge: initial_prompt file unreadable (${manifest.initial_prompt}): ${err?.message ?? err}\n`);
      }
    }
    return {
      forwardEvents: stringSet(manifest.forward_progress_events),
      routeTools: new Set([...stringSet(manifest.tools)].filter((name) => communication.has(name))),
      initialPrompt: boot,
    };
  } catch {
    // a missing/invalid manifest or registry forwards nothing on route `events` and produces no `tool` callbacks
    return { forwardEvents: new Set(), routeTools: new Set(), initialPrompt: "" };
  }
})();
log(`route-events forward allow-list: ${[...forwardEvents].join(", ") || "none"}\n`);

/** Idempotent container restart: terminal delivered in an earlier lifetime → nothing left to do. */
if (existsSync(terminalMarker)) {
  log("terminal already delivered in an earlier bridge lifetime — nothing to do\n");
  process.exit(0);
}

const headers = () => ({
  "content-type": "application/json",
  "x-run-token": runToken,
});

/** One HTTP call to the app host's events endpoint; resolves {ok, status, retryable, detail} — never throws. */
async function post(route, body) {
  try {
    // every spooled body carries the session id: the worker's callback
    // guard settles nothing that does not name this run's session — terminals, tool calls and
    // event echoes alike
    const stamped = { sessionId, ...body };
    const response = await fetch(`${baseUrl}/events`, {
      method: "post",
      headers: headers(),
      body: JSON.stringify({ route, body: stamped }),
      signal: AbortSignal.timeout(httpDeliveryTimeoutMs),
    });
    if (response.ok) return { ok: true, status: response.status };
    const detail = (await response.text()).slice(0, 400);
    log(`POST /${route} -> ${response.status} ${detail}\n`);
    return {
      ok: false,
      status: response.status,
      // network/429/5xx/408 are retried with the same eventId
      retryable: response.status === 429 || response.status === 408 || response.status >= 500,
      detail,
    };
  } catch (error) {
    log(`POST /${route} transport failure: ${error?.message ?? error}\n`);
    return { ok: false, retryable: true, status: 0, detail: String(error?.message ?? error) };
  }
}

const spool = openSpool(spoolDir, {
  onTerminalDelivered: () => writeFileSync(terminalMarker, `${new Date().toISOString()}\n`),
});

/** Non-retryable statuses back off too, then park — but a parked entry is never dropped: a bridge
 * or container restart redelivers it (the endpoint restart cases), which is exactly the spool
 * redelivery contract. */
async function deliverNext() {
  const entry = await spool.next();
  if (!entry) return null;
  // The allow-list also holds at the send boundary: an `events` entry spooled by an earlier
  // lifetime (before the profile's forward_progress_events narrowed) is never sent — it simply leaves.
  // Routes `tool`/`completed`/`failed`/`cancelled` are outside this filter and always pass.
  if (entry.route === "events" && !forwardEvents.has(entry.body?.type)) {
    spool.remove(entry);
    return true;
  }
  // terminal routes (incl. the `cancelled`): never dropped
  const unbounded = entry.route === "completed" || entry.route === "failed" || entry.route === "cancelled";
  for (let attempt = 0; ; attempt++) {
    const result = await post(entry.route, entry.body);
    if (result.ok) {
      spool.remove(entry);
      return true;
    }
    // `cancelled` delivered into an already-terminal run (e.g. the worker's stop-confirm sweeper
    // reconciled the cancellation first): the terminal state exists — treat 409 (already terminal) and
    // 403 token_revoked (post-terminal callback refusal) as "done" and move on
    if (entry.route === "cancelled" && (result.status === 409 || result.status === 403)) {
      log(`terminal cancelled refused (already terminal: ${result.detail}) — accepted\n`);
      spool.remove(entry);
      return true;
    }
    if (!result.retryable) {
      // A validation-class (4xx) rejection of the completed callback: the API
      // persisted nothing from it — report the failure path instead, carrying the API's code.
      if (entry.route === "completed") {
        spool.remove(entry);
        spool.append(terminalRejected(result));
        return true; // the fallback is delivered by the next sender pass
      }
      spool.reject(entry, `permanent rejection ${result.status}: ${result.detail}`);
      log(`entry ${entry.id} parked as rejected — operator follow-up required\n`);
      process.exit(5);
    }
    // terminal routes retry forever on their own interval; everything else walks the
    // backoff sequence and parks when it is exhausted (the spool redelivers it later)
    const wait = unbounded ? terminalRetrySeconds : backoffs[Math.min(attempt, backoffs.length - 1)];
    log(`retrying entry ${entry.id} in ${wait}s (${result.detail})\n`);
    await sleep(wait * 1000);
  }
}

function terminalRejected(result) {
  try {
    const parsed = JSON.parse(result.detail);
    return terminalBody(parsed.code ?? "runtime_failure", `runtime API rejected the terminal callback: ${result.detail}`);
  } catch {
    return terminalBody("runtime_failure", `runtime API rejected the terminal callback (${result.status})`);
  }
}

function terminalBody(code, message) {
  return {
    // terminal ids are scoped by the session id AND the run id: a stale
    // spool terminal from a previous life never collides, and a continued session's later runs
    // stay distinct from earlier runs' terminals — the dedup must not swallow them
    id: `evt-${sessionId}-${runId}-failed`,
    route: "failed",
    body: {
      eventId: `evt-${sessionId}-${runId}-failed`,
      occurredAt: new Date().toISOString(),
      sessionId,
      ...(sessionFilePath ? { sessionFilePath } : {}),
      error: { code, message },
    },
  };
}

/** The single sender: FIFO deliveries with resilient per-entry retries, forever. */
async function senderLoop() {
  while (true) {
    const worked = await deliverNext();
    if (worked === null) await sleep(emptySpoolPollMs); // spool momentarily empty; producers keep appending
  }
}

/** The run input is a file in the run tree — the worker writes it before the container starts. */
async function pullInput() {
  for (let attempt = 0; attempt < 30; attempt++) {
    try {
      return JSON.parse(readFileSync(inputFile, "utf8"));
    } catch (error) {
      log(`input read failed: ${error?.message ?? error}\n`);
    }
    await sleep(1_000);
  }
  fail("input read retries exhausted");
}

// ---- run state shared across the launch/lifecycle/terminal stages ----
const completedToolNames = new Set(); // bare tool names with an error-free completed end (the completion mandate)
const toolNameByCallId = new Map(); // tool_started fallback: ends whose payload omits the name
let lastAssistantText = null; // the last aggregated assistant_output — the run's result summary
let sessionFilePath = null; // the actual session path, discovered via `get_state`
let mcpProbe = null; // active while the /mcp status probe is in flight: { lines, waiters }
let settled = false;
let resolveSettle = null; // resolves the settle wait (the completion-mandate loop awaits it per turn)
let agentExited = false;
let agentExitCode = null;

/** Terminal failure path: spool the `failed` callback, stop the agent, wait for the ack, exit. */
function spoolFailure(code, message) {
  log(`terminal failure (${code}): ${message}\n`);
  spool.append(terminalBody(code, message));
  return finishWait();
}

// ---- pipeline ----

async function main() {
  senderLoop(); // redelivery of pending spool entries from any earlier lifetime happens here

  const input = await pullInput();
  const prompt = initialPrompt
    ? `${initialPrompt}\n\n${renderPrompt(input)}`
    : renderPrompt(input);

  const mapper = new EventMapper((entry) => {
    const { type, payload } = entry.body;
    if (type === "tool_started" && typeof payload.toolCallId === "string")
      toolNameByCallId.set(payload.toolCallId, payload.toolName);
    if (type === "tool_completed" && isSuccessfulToolEnd(payload)) {
      const observed = typeof payload.toolName === "string"
        ? payload.toolName
        : toolNameByCallId.get(payload.toolCallId);
      // store the NORMALIZED name (the last __ segment): the consumers — the completion mandate
      // and the `tool` route — match bare tool names against this set
      const normalized = normalizeToolName(observed);
      if (typeof normalized === "string") completedToolNames.add(normalized);
    }
    // The communication wire (docs/run-worker.md 'Communication tool callbacks'): each observed
    // completed, error-free call of a manifest-listed tool becomes exactly ONE `tool` route
    // callback, spooled like every delivery — the deterministic eventId makes a restart/redelivery
    // repeat it verbatim (dedup happens at ingestion, never here). A failed (isError) or
    // permission-denied call produces no entry; ordinary tools keep flowing as `events`
    // tool_started/tool_completed.
    if (type === "tool_completed" && isSuccessfulToolEnd(payload)
        && !mapper.deniedToolCallIds.has(payload.toolCallId)) {
      const normalized = normalizeToolName(payload.toolName ?? toolNameByCallId.get(payload.toolCallId));
      if (routeTools.has(normalized) && normalized !== COMPLETION_TOOL) {
        const eventId = `${runId}-tool-${payload.toolCallId}`;
        spool.append({
          id: eventId,
          route: "tool",
          body: {
            eventId,
            occurredAt: new Date().toISOString(),
            toolName: normalized,
            args: mapper.argsByCallId.get(payload.toolCallId) ?? {}, // the tool_execution_start args (EventMapper)
          },
        });
      }
    }
    if (type === "assistant_output" && typeof payload?.text === "string") lastAssistantText = payload.text;
    echoRunEvent(entry.body);
    // The route-`events` forward allow-list boundary: an unlisted type never enters the durable
    // spool. Everything above ran BEFORE this boundary — the completion-mandate sets,
    // lastAssistantText and the `tool` route never depend on the filter.
    if (!forwardEvents.has(type)) return;
    spool.append(entry);
  }, eventCadenceSeconds);

  const agent = spawn(agentBin, [
    ...agentArgs,
    "--session-dir", sessionDir,
    "--session-id", sessionId,
  ], { cwd: workspace, env, stdio: ["pipe", "pipe", "pipe"] });

  // pi docs rpc.md: commands carry an id; the matching `response` repeats it. The correlator consumes
  // response records; every other stdout line is the realtime event stream.
  const correlator = new RpcCorrelator((line) => agent.stdin.write(line + "\n"), rpcCommandTimeoutMs);
  agent.on("error", (error) => log(`agent spawn error: ${error.message}\n`));
  agent.on("exit", (code, signal) => log(`agent exited code ${code} signal ${signal}\n`));
  const onAgentExit = new Promise((resolve) => {
    agent.on("exit", (code) => {
      agentExited = true;
      agentExitCode = code;
      resolve(code);
    });
  });
  agent.stdout.setEncoding("utf8");
  let stdoutBuffer = "";
  agent.stdout.on("data", (chunk) => {
    stdoutBuffer += chunk;
    let newline;
    while ((newline = stdoutBuffer.indexOf("\n")) >= 0) {
      const line = stdoutBuffer.slice(0, newline).trim();
      stdoutBuffer = stdoutBuffer.slice(newline + 1);
      if (line.length === 0) continue;
      logs.write("stdout.log", line + "\n"); // trio capture
      let record;
      try {
        record = JSON.parse(line);
      } catch {
        record = null; // not protocol output (e.g. pi shutdown notices) — logged verbatim only
      }
      if (correlator.onRecord(record)) continue; // a handshake response, not an event
      // the /mcp status probe captures pi's FULL MCP server status (stderr tail included) —
      // pi's own startup notice truncates the failure reason to the first line
      if (mcpProbe && record?.type === "extension_ui_request" && record.method === "notify"
          && typeof record.message === "string") {
        mcpProbe.lines.push(record.message);
        for (const wake of mcpProbe.waiters.splice(0)) wake(); // the probe stops waiting on the first notify
      }
      if (mapper.onLine(line) && mapper.settled && !settled) {
        settled = true; // stdin stays open: a missed completion call nudges a follow-up prompt
        if (resolveSettle) { resolveSettle(); resolveSettle = null; }
      }
    }
  });
  agent.stderr.setEncoding("utf8");
  agent.stderr.on("data", (chunk) => {
    logs.write("stderr.log", chunk);
    process.stderr.write(chunk); // mirror: pi's stderr must be visible in `docker logs` too
  });

  // heartbeat cadence → coalesced single-slot spool entry; heartbeat proves liveness
  // only and never counts as progress. Declared before the launch handshake so the
  // stop path (which may fire before/while the handshake runs) can clear them from anywhere.
  const beats = spool.coalescingHeartbeats(`hb-${runId}-${Date.now()}`);
  const heartbeatTimer = setInterval(() => {
    if (!settled) beats({ occurredAt: new Date().toISOString() });
  }, heartbeatSeconds * 1000);
  // event cadence → flush aggregated assistant text as ONE assistant_output RunEvent
  const flushTimer = setInterval(() => mapper.flushAggregated(), eventCadenceSeconds * 1000);

  // ---- graceful stop control ----
  // The signal is SIGTERM: the Run Worker stops the container on run_stop_requested (docs/run-worker.md)
  // — docker stop → SIGTERM to PID1 → the bridge. Once observed, the stop path owns the terminal:
  // every other lifecycle branch below defers to it and must never post another terminal around it.
  let stopSignal = null; // { reason } once requested
  let promptStageRelease = () => {}; // resolved when the RPC channel is free of the prompt handshake
  const promptStageDone = new Promise((resolve) => { promptStageRelease = resolve; });
  let stopSequenceStarted = false;
  let cancelledPosted = false;

  process.on("SIGTERM", () => {
    if (stopSignal || stopSequenceStarted) return;
    stopSignal = { reason: "container stopped" };
    log("stop signal observed (SIGTERM)\n");
    startStopSequence();
  });

  function startStopSequence() {
    if (stopSequenceStarted) return;
    stopSequenceStarted = true;
    void (async () => {
      await promptStageDone; // the RPC correlator allows one outstanding command
      await gracefulStopSequence({
        agent,
        sendCommand: (type) => correlator.command(type),
        isSettled: () => settled,
        waitForExit: (ms) => Promise.race([onAgentExit, sleep(ms)]),
        log,
        settleWaitMs: requiredInt("BRIDGE_STOP_SETTLE_WAIT_MS"),
        stdinGraceMs: requiredInt("BRIDGE_STDIN_GRACE_MS"),
        sigtermGraceMs: requiredInt("BRIDGE_SIGTERM_GRACE_MS"),
        childProcessPollIntervalMs: requiredInt("BRIDGE_CHILD_PROCESS_POLL_INTERVAL_MS"),
        childProcessWaitIntervalMs: requiredInt("BRIDGE_CHILD_PROCESS_WAIT_INTERVAL_MS"),
      });
      await finishCancelled();
    })().catch((error) => {
      log(`stop path crashed: ${error?.stack ?? error}\n`);
      process.exit(4);
    });
  }

  /** Terminal `cancelled` (idempotent append, then the standard terminal ack wait). */
  async function finishCancelled() {
    if (!cancelledPosted) {
      cancelledPosted = true;
      clearInterval(heartbeatTimer);
      clearInterval(flushTimer);
      mapper.flushAggregated();
      spool.append(cancelledTerminal(sessionId, runId, stopSignal?.reason ?? "stop_requested", sessionFilePath));
    }
    await finishWait();
  }

  // ---- launch handshake: discover the real session path, then deliver the ONE task prompt ----
  try {
    const state = await Promise.race([
      correlator.command("get_state"),
      onAgentExit.then((code) => {
        throw new Error(`agent exited before the launch handshake (code ${code})`);
      }),
    ]);
    sessionFilePath = typeof state.data?.sessionFile === "string" ? state.data.sessionFile : null;
    log(`pi session file: ${sessionFilePath ?? "not reported by the agent"}\n`);

    if (stopSignal) {
      // stop already requested: the task prompt is never delivered — the sequence owns the exit
      promptStageRelease();
      startStopSequence();
      return;
    }

    // ---- MCP status probe (pi-native): pi keeps a failed server's stderr in `connection.error`
    // (up to 2000 chars) but its startup notice truncates to the first line ("MCP connection closed").
    // The /mcp command prints the FULL status (formatStatus → the stderr tail). A run without its
    // communication tools is useless work — a failed server fails the run BEFORE the task prompt with
    // the exact cause; the agent process is stopped and no work is done.
    mcpProbe = { lines: [], waiters: [] };
    let probeDisposition = null;
    try {
      const probeResponse = await Promise.race([
        correlator.command("prompt", { message: "/mcp" }),
        onAgentExit.then((code) => {
          throw new Error(`agent exited during the MCP status probe (code ${code})`);
        }),
      ]);
      probeDisposition = promptDisposition(probeResponse);
      // the status notify may land right before or right after the command response — wait for the
      // first notify, not a fixed guess; the deadline only bounds agents that never notify
      if (mcpProbe.lines.length === 0) {
        await Promise.race([
          new Promise((resolve) => mcpProbe.waiters.push(resolve)),
          sleep(mcpProbeTimeoutMs),
        ]);
      }
    } catch (error) {
      mcpProbe = null;
      promptStageRelease();
      if (stopSignal) {
        startStopSequence();
        return;
      }
      agent.kill("SIGTERM");
      return await spoolFailure("runtime_failure", `MCP status probe failed — ${error.message}`);
    }
    const mcpStatus = mcpProbe.lines.join("\n").trim();
    mcpProbe = null;
    if (mcpStatus) log(`MCP status (pi /mcp):\n${mcpStatus}\n`); // healthy runs log it too — free diagnostics
    if (probeDisposition === "handled" && /: failed\b/m.test(mcpStatus)) {
      promptStageRelease();
      agent.kill("SIGTERM");
      return await spoolFailure("mcp_unavailable",
        `the agent's MCP servers failed to start — pi /mcp reports:\n${mcpStatus}`);
    }

    const promptResponse = await Promise.race([
      correlator.command("prompt", { message: prompt }),
      onAgentExit.then((code) => {
        throw new Error(`agent exited during prompt acceptance (code ${code})`);
      }),
    ]);
    promptStageRelease(); // the RPC channel is free from here on — the stop sequence may command it
    const disposition = promptDisposition(promptResponse);
    if (disposition !== "started") {
      // rpc-commands.md: "queued"/"handled" prompts start no run — nothing will settle afterwards
      agent.kill("SIGTERM");
      if (stopSignal) return await finishCancelled();
      return await spoolFailure("runtime_failure",
        `the task prompt did not start a run (disposition ${JSON.stringify(disposition)})`);
    }
  } catch (error) {
    promptStageRelease();
    if (stopSignal) {
      // the agent died while a stop was pending — the stop path owns the terminal (never `failed`)
      startStopSequence();
      return;
    }
    agent.kill("SIGTERM");
    return await spoolFailure("runtime_failure", `agent launch failed — ${error.message}`);
  }

  // ---- settle → completion mandate loop ----
  // After every agent_settled the Bridge verifies the ONE mandate against the OBSERVED event
  // stream: the hardcoded `report_completion` must have an error-free completed execution — the
  // agent never self-reports. A settle without it is nudged back into the same RPC session (at
  // most PI_COMPLETION_NUDGES times); a permission-denied call fails immediately (a nudge cannot
  // help); exhausted nudges or an agent exit fail the run with `outcome_missing`.
  const failNow = (code, message) => {
    clearInterval(heartbeatTimer);
    clearInterval(flushTimer);
    mapper.flushAggregated();
    return spoolFailure(code, message);
  };
  const settleWait = () => new Promise((resolve) => {
    resolveSettle = resolve;
    // the agent may settle BEFORE the loop starts (the prompt acceptance is slow, the run is fast):
    // the wake-up at the stream handler ran with resolveSettle = null — the recorded `settled` flag
    // must resolve the first wait immediately, or the loop hangs forever on a still-alive agent
    if (settled && !confirmed) resolve();
  });
  let nudgesLeft = completionNudges;
  let confirmed = false;
  for (;;) {
    await Promise.race([settleWait(), onAgentExit]);
    if (stopSignal) break; // the stop path owns the terminal
    if (!settled) break; // the agent exited without settling — judged below
    if (completedToolNames.has(COMPLETION_TOOL)) {
      confirmed = true;
      break;
    }
    // the completion call denied by the permission policy cannot be nudged into existence
    if (mapper.deniedToolNames.has(COMPLETION_TOOL))
      return await failNow("required_permission_denied",
        `the completion tool was denied by the run's permission policy: ${COMPLETION_TOOL}`);
    if (agentExited || nudgesLeft <= 0)
      return await failNow("outcome_missing",
        `the completion tool was never confirmed: ${COMPLETION_TOOL} — the work is not reported done`);
    nudgesLeft -= 1;
    log(`completion tool missing (${COMPLETION_TOOL}) — nudging the agent (${nudgesLeft} nudge(s) left)\n`);
    settled = false; // the nudge restarts the turn: heartbeats and the settle wait resume
    mapper.settled = false;
    mapper.flushAggregated();
    try {
      await Promise.race([
        correlator.command("prompt", { message: completionNudgePrompt(COMPLETION_TOOL) }),
        onAgentExit.then((code) => {
          throw new Error(`agent exited during nudge acceptance (code ${code})`);
        }),
      ]);
    } catch (error) {
      return await failNow("runtime_failure", `completion nudge failed — ${error.message}`);
    }
  }

  clearInterval(heartbeatTimer);
  clearInterval(flushTimer);
  mapper.flushAggregated();

  // the stop path owns the terminal: a run interrupted by /stop is `cancelled` regardless of the
  // exit shape (settled or killed) — no completed report
  if (stopSignal) return await finishCancelled();

  if (!confirmed || !settled) {
    // on a crash the Bridge reports failure with the agent's exit code
    return await spoolFailure("runtime_failure",
      `agent process exited (code ${agentExitCode}) without settling — reported by the Runtime Bridge`);
  }

  // ---- completion confirmed: collect the run result (summary + git facts) ----
  const summary = (lastAssistantText ?? "").trim() || "run completed";

  // graceful agent exit: stdin EOF ends real pi; a one-shot stub exits by itself after settling
  if (!agentExited) {
    agent.stdin.end();
    const exited = await Promise.race([onAgentExit.then(() => true), sleep(30_000).then(() => false)]);
    if (!exited) {
      log("agent did not exit 30s after the result collection — SIGTERM, then SIGKILL\n");
      agent.kill("SIGTERM");
      const killed = await Promise.race([onAgentExit.then(() => true), sleep(5_000).then(() => false)]);
      if (!killed) agent.kill("SIGKILL");
    }
    await onAgentExit;
  }
  log(`agent lifecycle done (exit ${agentExitCode}, completion confirmed)\n`);
  if (agentExitCode !== 0) {
    return await spoolFailure("runtime_failure",
      `agent process exited (code ${agentExitCode}) after settling — reported by the Runtime Bridge`);
  }

  spool.append(completedTerminal(sessionId, runId, sessionFilePath, summary, gitFacts(workspace)));
  await finishWait();
}

/** The delivery cycle ends only on the worker's `/events` endpoint's persistence acknowledgement of the terminal. */
async function finishWait() {
  for (let waited = 0; !existsSync(terminalMarker); waited += 1000) {
    if (waited % 60_000 === 0 && waited > 0) log(`still waiting for terminal acknowledgement (${waited / 1000}s)\n`);
    await sleep(1000);
  }
  log(`terminal persisted by the run worker — bridge done\n`);
  process.exit(0);
}

main().catch((error) => {
  log(`bridge crashed: ${error?.stack ?? error}\n`);
  process.exit(4);
});
