# agent-runtime-base (ticket 08): the ONE shared agent runtime. Pi (pinned here — the only pin
# in the repo), the Runtime Bridge, the MCP server bundle (built at image build —
# zod inlined, no runtime dependencies), the ONE shared entry, and the tool set every agent
# carries (git, ripgrep, distro Python). Agent profiles are slim layers over this base: their
# delta is data (agent.json + the prompt) plus coder's heavy toolchain. Per-agent mcp.json is
# generated at build from agent.json by the generator baked below (mcp/generate-mcpjson.mjs).
# Non-root posture: the base stays root — each profile layer bakes its profile files, chowns
# /opt/pi-agent/profile and drops to USER node.
# Build plane (ticket #132): the pins are the Build group of deploy/config/settings.json,
# passed as build args by the task recipes (deploy/config/settings-env.sh) — no defaults
# here: an unpinned build fails loudly.
ARG NODE_IMAGE
ARG PI_VERSION

# Builder: the MCP server and its manifest generator. Both are bundled so profile builds
# never need node_modules in the final image. No GitHub MCP server ships: `gh` is the
# agent's one GitHub interface (the communication tools ride this bundle's MCP transport).
FROM ${NODE_IMAGE} AS runtime-build
# global ARGs do not cross the FROM boundary — re-declared per stage to consume
ARG NODE_IMAGE
ARG PI_VERSION
# fail loudly on an unset pin (empty ARGs would otherwise build an unpinned image)
RUN test -n "$NODE_IMAGE" || { echo "NODE_IMAGE build arg required (settings.json Build:NodeImage)" >&2; exit 1; } \
    && test -n "$PI_VERSION" || { echo "PI_VERSION build arg required (settings.json Build:PiVersion)" >&2; exit 1; }
COPY package.json package-lock.json /build/runtime/
COPY tools.json /build/runtime/tools.json
WORKDIR /build/runtime
RUN npm ci
COPY src/mcp /build/runtime/src/mcp
RUN npm run build

FROM ${NODE_IMAGE}
ARG PI_VERSION
# bash/ca-certificates/git/ripgrep + the distro Python (bookworm's python3, pip and venv —
# pinned by the distro; a new Python major = a base image bump, same policy as the Node pin).
RUN apt-get update \
    && apt-get install -y --no-install-recommends bash ca-certificates git ripgrep python3 python3-pip python3-venv \
    && rm -rf /var/lib/apt/lists/* \
    && npm install -g --ignore-scripts "@earendil-works/pi-coding-agent@${PI_VERSION}" \
    && npm cache clean --force

COPY --from=runtime-build /build/runtime/dist/mcp /opt/agent-runtime/mcp
COPY tools.json /opt/agent-runtime/tools.json
COPY src/bridge/ /opt/agent-runtime/src/bridge/
COPY entry /usr/local/bin/agent-entry

LABEL pi.version="${PI_VERSION}"

WORKDIR /workspace
# Profile configuration lands at /opt/pi-agent/profile (each profile layer bakes it there);
# uid 1000 (`node`) is the user the Run Worker chowns the per-Run mounts to.
RUN mkdir -p /opt/pi-agent/profile \
    && chmod +x /usr/local/bin/agent-entry

# The baked bridge env contract — the image-level constants only (ticket #132 moved the
# Bridge's operational settings to the central settings file: the Run Worker injects the
# container paths, timings, budgets and identity env per Run; the bridge fails loudly when
# one is missing): the agent binary and its fixed flags, the ONE completion mandate's nudge
# budget (PI_COMPLETION_NUDGES), the /mcp probe deadline, and the callback cadences.
# Per-Run env (PI_RUN_ID, PI_RUN_TOKEN, ...) is injected by the worker.
ENV PI_CODING_AGENT_DIR=/opt/pi-agent/profile \
    PI_AGENT_BIN=pi \
    PI_AGENT_ARGS="--mode rpc" \
    PI_COMPLETION_NUDGES=2 \
    PI_MCP_PROBE_TIMEOUT_SECONDS=5 \
    PI_HEARTBEAT_SECONDS=15 \
    PI_EVENT_CADENCE_SECONDS=5

ENTRYPOINT ["/usr/local/bin/agent-entry"]
CMD ["node", "/opt/agent-runtime/src/bridge/bridge.mjs"]
