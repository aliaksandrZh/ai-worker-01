#!/bin/sh
#
# Exports the deployment/build plane (deploy/config/settings.json's `Build` group plus the
# agent image tag, RunWorker:ImageTag) as environment variables for docker compose
# interpolation and docker build args (ticket #132). The committed settings file is the
# single home of these values — compose and the Dockerfiles carry no duplicates: compose
# interpolates `${POSTGRES_IMAGE:?...}`-style refs and the Dockerfiles take them as
# build args, both sourced from here by the task recipes that run docker.
#
# Sourced, never executed: `source deploy/config/settings-env.sh`.
# POSIX sh — the task runner executes command lines with its own shell, not bash.
# Fails (exit 1) when the settings file is missing or a value is empty — a broken
# build plane must fail loudly, not build unpinned images.
#
set -eu

# resolved relative to the caller's CWD — the task recipes run from the repo root;
# elsewhere, pass PI_AGENT_SETTINGS_FILE=/path/to/settings.json
SETTINGS_FILE="${PI_AGENT_SETTINGS_FILE:-deploy/config/settings.json}"
[ -f "$SETTINGS_FILE" ] || {
  echo "settings-env: missing $SETTINGS_FILE (run from the repo root, or set PI_AGENT_SETTINGS_FILE)" >&2
  exit 1
}

# `//` line comments out, string-aware (the settings grammar's comment handling — the
# same strip deploy/scripts/bootstrap.sh applies before jq)
_settings_env_json="$(awk '
  {
    line = $0; out = ""; in_str = 0; i = 1
    while (i <= length(line)) {
      c = substr(line, i, 1)
      if (in_str) {
        out = out c
        if (c == "\\" && i < length(line)) { out = out substr(line, i + 1, 1); i += 2; continue }
        if (c == "\"") in_str = 0
        i++
      } else {
        if (c == "/" && substr(line, i + 1, 1) == "/") break
        out = out c
        if (c == "\"") in_str = 1
        i++
      }
    }
    print out
  }' "$SETTINGS_FILE")"

_settings_env_export() {   # _settings_env_export <ENV_NAME> <jq-path>
  _settings_env_name="$1"
  _settings_env_value="$(printf '%s' "$_settings_env_json" | jq -r "$2")"
  if [ -z "$_settings_env_value" ] || [ "$_settings_env_value" = "null" ]; then
    echo "settings-env: $2 is missing or empty in $SETTINGS_FILE — every Build value is explicit" >&2
    exit 1
  fi
  export "$_settings_env_name=$_settings_env_value"
}

_settings_env_export DOTNET_SDK_IMAGE      '.Build.DotnetSdkImage'
_settings_env_export DOTNET_ASPNET_IMAGE   '.Build.DotnetAspnetImage'
_settings_env_export POSTGRES_IMAGE        '.Build.PostgresImage'
_settings_env_export REGISTRY_IMAGE        '.Build.RegistryImage'
_settings_env_export LOKI_IMAGE            '.Build.LokiImage'
_settings_env_export ALLOY_IMAGE           '.Build.AlloyImage'
_settings_env_export GRAFANA_IMAGE         '.Build.GrafanaImage'
_settings_env_export PI_VERSION            '.Build.PiVersion'
_settings_env_export NODE_IMAGE            '.Build.NodeImage'
_settings_env_export DOCKER_CLI_IMAGE      '.Build.DockerCliImage'
_settings_env_export DOCKER_COMPOSE_IMAGE  '.Build.DockerComposeImage'
_settings_env_export GH_VERSION            '.Build.GhVersion'
_settings_env_export AGENT_IMAGE_TAG       '.RunWorker.ImageTag'

# the compose bind sources come from the Run Worker's ABSOLUTE HOST paths
# (RunWorker:WorkspaceHostRoot / SecretsHostDir — the settings-file keys that replaced
# the RunWorker__WorkspaceHostRoot / SecretsHostDir env forwarding): one value for the
# compose bind source and the .NET mirror, both resolved by the host daemon.
# REGISTRY_HOST_PORT exports from the Incus group's RegistryPort (the publish and its
# .NET mirror stay paired). The Deploy group exports the stack's identity — the database
# NAME and the published ports; the CREDENTIAL pairs (POSTGRES_USER+PASSWORD,
# GRAFANA_ADMIN_USER+PASSWORD) stay in deploy/.env with their secrets.
_settings_env_export STORAGE_ROOT          '.RunWorker.WorkspaceHostRoot'
_settings_env_export SECRETS_DIR           '.RunWorker.SecretsHostDir'
_settings_env_export REGISTRY_HOST_PORT    '.Incus.RegistryPort'
_settings_env_export POSTGRES_DB           '.Deploy.PostgresDb'
_settings_env_export POSTGRES_HOST_PORT    '.Deploy.PostgresHostPort'
_settings_env_export LOKI_HOST_PORT        '.Deploy.LokiHostPort'
_settings_env_export GRAFANA_HOST_PORT     '.Deploy.GrafanaHostPort'

# the Incus bridge's host-side IPv4 (Incus:BridgeIp) shapes the incus layer's port
# publishes — compose interpolates ${INCUS_BRIDGE_IP:?} from here, from the settings
# file, not from a .env variable (the file is the value's single home). Empty = the
# publish interpolation itself fails closed naming the variable (direct mode never
# reaches the incus layer; a broken BridgeIp is the incus stack's problem).
_settings_bridge_ip="$(printf '%s' "$_settings_env_json" | jq -r '.Incus.BridgeIp // empty')"
[ -n "$_settings_bridge_ip" ] && export INCUS_BRIDGE_IP="$_settings_bridge_ip"

# the profile layers build FROM the shared runtime base at the configured tag — one
# reference, both images built with it
export AGENT_BASE_IMAGE="agent-runtime-base:${AGENT_IMAGE_TAG}"
