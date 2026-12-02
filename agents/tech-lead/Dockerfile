# Tech-lead agent profile image: a slim layer over agent-runtime-base (pi + the Runtime Bridge +
# the communication-channel bundle + the ONE shared entry). The agent delta is data:
# agent.json (clone_mode + tools) + the prompts + the BAKED SKILLS (agents/tech-lead/skills/ —
# vendored engineering skills plus any technology skills an operator drops into that directory
# before task build-agents); mcp.json is GENERATED at build from agent.json (the ticket-04
# generator baked in the base). The GitHub MCP allow-list is READ-ONLY: agents never write to
# GitHub (ADR-0001) — every publication is the Orchestrator's act.
FROM agent-runtime-base:latest

COPY agent.json APPEND_SYSTEM.md INITIAL_PROMPT.md settings.json models.json /opt/pi-agent/profile/
COPY skills/ /opt/pi-agent/profile/skills/
RUN node /opt/agent-runtime/mcp/generate-mcpjson.mjs \
      /opt/pi-agent/profile/agent.json \
      --bundle /opt/agent-runtime/mcp/server.mjs \
      --manifest-arg /opt/pi-agent/profile/agent.json \
      --github-token-file /run/secrets/github-read-pat.txt \
      -o /opt/pi-agent/profile/mcp.json

# The token-file path pointer is non-secret configuration only — the token VALUE stays in the
# host-managed read-only secret file. The tech lead holds the read-only PAT (context reads and
# the clone_mode plain checkout).
#
# Naming: the profile (agent) is tech-lead; /to-spec is the command and to_spec the task type —
# the command names the flow stage, not the agent.
ENV GIT_CLONE_TOKEN_FILE=/run/secrets/github-read-pat.txt

# uid 1000 (`node`) is the user the Run Worker chowns the per-Run mounts to. /opt/pi-agent/profile
# is chowned to `node` — the FILES remain image-baked (nothing mounts over them), the ownership
# only lets pi write its own state files (mcp.log et al.) inside the ephemeral container layer.
RUN chown -R node:node /opt/pi-agent/profile
USER node
