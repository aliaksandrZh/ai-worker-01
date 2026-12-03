# azh-worker profile image: agent-runtime-base + the worker's toolchain and the BAKED SKILLS.
# The agent delta is data: agent.json (clone_mode + tools + the profile settings the worker
# interprets itself) + the prompts + the skills (agents/azh-worker/skills/ — the loop-stage
# skills and the bundled reference skills; Pi discovers them at PI_CODING_AGENT_DIR/skills and
# loads them model-invocably). mcp.json is GENERATED at build from agent.json (the ticket-04
# generator baked in the base). The GitHub MCP allow-list is READ-ONLY: agents never write to
# GitHub (ADR-0001) — every publication is the Orchestrator's act; the branch is the single
# carve-out, delivered with git push.
# The .NET SDK the worker builds/tests with is a FLEET policy, not a per-repository fit: the
# worker runs against every repository in deploy/config/repositories.json, so the image carries
# the latest SDK of the major the fleet is expected to use. A target repo's own global.json
# (it arrives via the workspace clone) remains the repo's lever. Supporting a NEW SDK major =
# bump this ARG = a profile image bump. Copied from the official image, never a curl|bash
# install script at build time. (.NET 10 publishes no Debian-slim variants: the official SDK
# image is Ubuntu noble; the SDK ships its own bits, only its libc deps are installed below.)
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0

FROM ${DOTNET_SDK_IMAGE} AS dotnet

FROM agent-runtime-base:latest
# The .NET runtime dependencies (libicu/ICU data, libstdc++, zlib) the copied SDK needs on
# bookworm-slim (libssl3/libgcc-s1/libc6 already ship in the base).
RUN apt-get update \
    && apt-get install -y --no-install-recommends libicu72 libstdc++6 zlib1g \
    && rm -rf /var/lib/apt/lists/*

COPY --from=dotnet /usr/share/dotnet /usr/share/dotnet
ENV DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    PATH="/usr/share/dotnet:/usr/share/dotnet/tools:${PATH}"

COPY agent.json APPEND_SYSTEM.md INITIAL_PROMPT.md settings.json models.json /opt/pi-agent/profile/
COPY skills/ /opt/pi-agent/profile/skills/
COPY git-credential-pat-file /usr/local/bin/git-credential-pat-file
RUN node /opt/agent-runtime/mcp/generate-mcpjson.mjs \
      /opt/pi-agent/profile/agent.json \
      --bundle /opt/agent-runtime/mcp/server.mjs \
      --manifest-arg /opt/pi-agent/profile/agent.json \
      --github-token-file /run/secrets/github-write-pat.txt \
      -o /opt/pi-agent/profile/mcp.json

# The token-file path pointer is non-secret configuration only — the token VALUE stays in the
# host-managed read-only secret file. The worker holds the repo-scoped WRITE PAT, and it is a
# GIT-push credential only: the GitHub MCP server reads the same file for context reads, the
# branch push goes through the credential helper (never a remote URL, never persisted config).
# CC_COMPLETION_GUARD is deliberately NOT set: the worker's clarify/spec Runs settle without
# a pushed branch — the coder-era delivery guard would reject their report_completion.
ENV GIT_CLONE_TOKEN_FILE=/run/secrets/github-write-pat.txt

# uid 1000 (`node`) is the user the Run Worker chowns the per-Run mounts to. /opt/pi-agent/profile
# is chowned to `node` — the FILES remain image-baked (nothing mounts over them), the ownership
# only lets pi write its own state files (mcp.log et al.) inside the ephemeral container layer.
RUN chmod +x /usr/local/bin/git-credential-pat-file \
    && chown -R node:node /opt/pi-agent/profile
USER node
