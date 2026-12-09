# azh-worker profile image: agent-runtime-base + the worker's toolchain and the BAKED SKILLS.
# The agent delta is data: agent.json (clone_mode + tools + the profile settings the worker
# interprets itself) + the prompts + the skills (agents/azh-worker/skills/ — the loop-stage
# skills and the bundled reference skills; Pi discovers them at PI_CODING_AGENT_DIR/skills and
# loads them model-invocably). mcp.json is GENERATED at build from agent.json (the
# generator baked in the base): the seven communication signals ride the communication MCP
# transport; there is no GitHub MCP server — `gh` is the worker's one GitHub interface
# (ADR-0008; the gh CLI below shares the write PAT with git push).
# The .NET SDK the worker builds/tests with is a FLEET policy, not a per-repository fit: the
# worker runs against every registered repository (the repository registry, ADR-0011), so the image carries
# the latest SDK of the major the fleet is expected to use. A target repo's own global.json
# (it arrives via the workspace clone) remains the repo's lever. Supporting a NEW SDK major =
# bump this ARG = a profile image bump. Copied from the official image, never a curl|bash
# install script at build time. (.NET 10 publishes no Debian-slim variants: the official SDK
# image is Ubuntu noble; the SDK ships its own bits, only its libc deps are installed below.)
# Build plane (ticket #132): every pin is the Build group of deploy/config/settings.json,
# passed as build args by the task recipes (deploy/config/settings-env.sh) — no defaults.
ARG AGENT_BASE_IMAGE
ARG DOTNET_SDK_IMAGE
ARG DOCKER_CLI_IMAGE
ARG DOCKER_COMPOSE_IMAGE

FROM ${DOTNET_SDK_IMAGE} AS dotnet

# Docker CLI + compose plugin (owner decision, ticket #85 — fleet policy): projects the agent
# serves may drive `docker compose` against their VM's daemon (DOCKER_HOST, unsecured TCP —
# the image ships the CLI only, never a daemon; compose-created containers and networks live
# on the same VM daemon, other agents' VMs stay unreachable, ADR-0010's boundary holds).
# Same version family as the daemon in the base VM image azh-run-base (docker-ce 5:29.10.1) —
# a daemon major bump = bump both pins together (the compose image is the release
# contemporaneous with that CLI). Source: the official docker library images rather than the
# download.docker.com apt repo (ticket #85, https://github.com/aliaksandrZh/ai-worker-01/issues/85)
# — the apt path (keyrings + curl + version-pinned install) is broken in the Docker Desktop
# build environment: its embedded DNS resolver answers empty for download.docker.com's large
# CloudFront record set, while Docker Hub pulls go through the host daemon. The -cli/-dind
# images ship the same bits as the docker-ce-cli/docker-compose-plugin packages:
# /usr/local/bin/docker (CLI) and /usr/local/libexec/docker/cli-plugins/docker-compose (plugin).
# The ARG pins above are global (before the first FROM) so every FROM sees them.
FROM ${DOCKER_CLI_IMAGE} AS docker-cli
FROM ${DOCKER_COMPOSE_IMAGE} AS docker-compose

FROM ${AGENT_BASE_IMAGE}
# gh CLI: the worker's one GitHub API interface (it already holds the push carve-out credential).
# Pinned upstream .deb from the official cli/cli release, checksum-verified at build — never a
# curl|bash of an unversioned script. A new gh feature the worker needs = bump the pin in
# the settings file's Build group (Build:GhVersion).
ARG GH_VERSION
ARG TARGETARCH
# The .NET runtime dependencies (libicu/ICU data, libstdc++, zlib) the copied SDK needs on
# bookworm-slim (libssl3/libgcc-s1/libc6 already ship in the base).
RUN apt-get update \
    && apt-get install -y --no-install-recommends libicu72 libstdc++6 zlib1g \
    && rm -rf /var/lib/apt/lists/*

# gh CLI from the pinned official release .deb (dpkg, no unversioned scripts), verified against
# the checksums file published in the same release. TARGETARCH is set by the builder.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && curl -fsSL -o "/tmp/gh_${GH_VERSION}_linux_${TARGETARCH}.deb" "https://github.com/cli/cli/releases/download/v${GH_VERSION}/gh_${GH_VERSION}_linux_${TARGETARCH}.deb" \
    && curl -fsSL -o /tmp/gh.checksums "https://github.com/cli/cli/releases/download/v${GH_VERSION}/gh_${GH_VERSION}_checksums.txt" \
    && grep "  gh_${GH_VERSION}_linux_${TARGETARCH}.deb" /tmp/gh.checksums | (cd /tmp && sha256sum -c -) \
    && dpkg -i "/tmp/gh_${GH_VERSION}_linux_${TARGETARCH}.deb" \
    && rm -f "/tmp/gh_${GH_VERSION}_linux_${TARGETARCH}.deb" /tmp/gh.checksums

# The pinned CLI and compose plugin ride in from the official docker library images above
# (see the comment there) — no apt repo, no keyring dance, no download.docker.com at build time.
COPY --from=docker-cli /usr/local/bin/docker /usr/local/bin/docker
COPY --from=docker-compose /usr/local/libexec/docker/cli-plugins/docker-compose \
    /usr/local/lib/docker/cli-plugins/docker-compose

COPY --from=dotnet /usr/share/dotnet /usr/share/dotnet
ENV DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    PATH="/usr/share/dotnet:/usr/share/dotnet/tools:${PATH}"

COPY agent.json APPEND_SYSTEM.md settings.json models.json /opt/pi-agent/profile/
COPY skills/ /opt/pi-agent/profile/skills/
COPY git-credential-pat-file /usr/local/bin/git-credential-pat-file
COPY gh-pat-file /usr/local/bin/gh
RUN node /opt/agent-runtime/mcp/generate-mcpjson.mjs \
      /opt/pi-agent/profile/agent.json \
      --bundle /opt/agent-runtime/mcp/server.mjs \
      --manifest-arg /opt/pi-agent/profile/agent.json \
      -o /opt/pi-agent/profile/mcp.json

# Agent packages declared in settings.json are BAKED here, so no per-Run pi start reconciles a
# missing install (a ~16 MB tarball over a cold npm cache in every Run, in every served
# repository; offline-safe starts). `pi install` with the spec already declared in settings.json
# is idempotent — it only materializes the npm tree under the profile; the committed settings
# stay byte-identical. Bump the pin here and in settings.json together: a divergence just falls
# back to the per-Run network install (pi warns, skips the package, keeps running).
RUN PI_CODING_AGENT_DIR=/opt/pi-agent/profile PI_TELEMETRY=0 PI_SKIP_VERSION_CHECK=1 \
    pi install npm:modern-web-guidance@1.0.3 \
    && pi install npm:pi-subagents@0.90.0

# The token-file path pointer is non-secret configuration only — the token VALUE stays in the
# host-managed read-only secret file. The worker holds the repo-scoped WRITE PAT, and it serves
# every GitHub write the worker performs: the branch push goes through the credential helper,
# the gh CLI (the worker's one GitHub interface — comments, reads, the PR) goes through the
# gh-pat-file wrapper (both read this file per call — never a remote URL, never persisted
# config, never a long-lived env var).
# CC_COMPLETION_GUARD is deliberately NOT set: the worker's clarify/spec Runs settle without
# a pushed branch — the coder-era delivery guard would reject their report_completion.
ENV GIT_CLONE_TOKEN_FILE=/run/secrets/github-write-pat.txt

# uid 1000 (`node`) is the user the Run Worker chowns the per-Run mounts to. /opt/pi-agent/profile
# is chowned to `node` — the FILES remain image-baked (nothing mounts over them), the ownership
# only lets pi write its own state files (mcp.log et al.) inside the ephemeral container layer.
RUN chmod +x /usr/local/bin/git-credential-pat-file /usr/local/bin/gh \
    && chown -R node:node /opt/pi-agent/profile
USER node
