#!/usr/bin/env bash
#
# Bootstrap (GLOSSARY.md): converge the dev machine to a ready-to-run state.
# Starts NOTHING — launching the stack stays `task run-incus`.
#
# What it does, in order:
#   1. Preflight — ONE pass, ONE report: tool availability, deploy/.env (created from
#      deploy/.env.example when missing; placeholder `<…>`/empty values count as missing),
#      the required secret files, the settings file's presence and every group's keys
#      against the landed schema (missing or invalid values are reported by name; nothing
#      is generated or repaired — ADR-0011, ticket #122), and that the sync PAT's GitHub
#      login equals `GithubSync:BotLogin` from deploy/config/settings.json. Never
#      interactive: anything missing is reported with a remedy and the run aborts (exit 1).
#   2. Transport repair — when the `azh` project or the client certificate is missing,
#      the idempotent deploy/incus/projects/setup-azh-project.sh is invoked (it fails
#      closed on trust drift and names both remedies).
#   3. Drift convergence — Incus is the source of truth: the base image fingerprint is
#      rewritten into deploy/config/settings.json (Incus:BaseImageFingerprint — the
#      readiness gate checks the fingerprint, never the alias; the legacy .env line, if
#      one survived from the pre-settings layout, is removed — an env override would
#      fight the file's drift repair) and the bridge IP (`Incus:BridgeIp`) are rewritten
#      in deploy/config/settings.json when they diverge (the publishes interpolate the
#      bridge IP from the settings-env export), each fix printed. Everything else is only
#      reported. A note on
#      POSTGRES_PASSWORD: a real password must be set BEFORE the first postgres volume
#      initialization — compose applies it at volume init only, so `change-me` on an
#      already-initialized volume is harmless and is NOT treated as a missing value.
#   4. Build everything — `task build-agents` (also brings the local registry up and
#      pushes the profile images) and `task rebuild` (the control-plane images with the
#      .NET code built inside). With --fast both builds are SKIPPED: the end-state check
#      then requires the images to exist and fails loudly when they do not — a missing
#      image is never a silent pass. The base image (`azh-run-base`) is deliberately
#      NOT rebuilt per run: it takes minutes and downloads from the network; use
#      --rebuild-base (the fingerprint is re-synced automatically afterwards).
#   5. End-state verification + summary: agent and control-plane images exist locally
#      (and in the local registry when it is up), fingerprint/bridge agree with Incus,
#      then the next command is printed.
#
# Flags:
#   --fast          — skip the image builds (step 4); everything else runs
#   --rebuild-base  — additionally rebuild the azh-run-base VM image first
#
# Exit codes: 0 converged; 1 preflight or end-state failure.
#
set -euo pipefail

cd "$(dirname "$0")/../.."   # repo root: everything below is repo-relative

ENV_FILE="deploy/.env"
ENV_EXAMPLE="deploy/.env.example"
SETTINGS_CONFIG="deploy/config/settings.json"
SECRETS_DIR="secrets"
PROJECT="azh"
# the base image identity is the settings file's Incus group (ticket #132; the shared
# readers live in deploy/config/settings-read.sh)
source deploy/config/settings-read.sh
# the compose exports (the Build group, the image tag, the Incus bridge IP — all from the
# settings file) ride in the bootstrap's own shell: its docker compose runs read the same
# interpolation the task recipes export
source deploy/config/settings-env.sh
SETTINGS_FILE="$SETTINGS_CONFIG"
ALIAS="$(setting_str BaseImageAlias)"
require_setting "Incus:BaseImageAlias" "$ALIAS"
COMPOSE="docker compose --env-file deploy/.env -f deploy/compose.yaml"
COMPOSE_INCUS="$COMPOSE -f deploy/compose.incus.yaml"
COMPOSE_PROJECT="pi-agent-control-plane"
FAST=0
REBUILD_BASE=0

for arg in "$@"; do
  case "$arg" in
    --fast) FAST=1 ;;
    --rebuild-base) REBUILD_BASE=1 ;;
    *) echo "unknown flag: $arg (supported: --fast, --rebuild-base)" >&2; exit 2 ;;
  esac
done

# ── preflight problem collection ────────────────────────────────────────────────────
PROBLEMS=()   # each entry: title<TAB>remedy

problem() {   # problem <title> <remedy>
  PROBLEMS+=("$1"$'\t'"$2")
}

have() { command -v "$1" >/dev/null 2>&1; }

# ── small helpers ───────────────────────────────────────────────────────────────────
env_value() {   # env_value <KEY> — the value of KEY in deploy/.env (empty when absent;
                # the last occurrence wins, matching how compose resolves duplicates)
  grep "^${1}=" "$ENV_FILE" 2>/dev/null | tail -n1 | cut -d= -f2- || true
}

missing_value() {   # a missing value is empty or an <…> placeholder (NOT `change-me`:
                    # on an already-initialized postgres volume that value is harmless)
  local v="$1"
  [[ -z "$v" || "$v" == '<'* ]]
}

dedup_env() {   # keep the LAST occurrence of every duplicate KEY= line; compose already
                # resolves duplicates as last-wins — this only makes the file honest
  local dupes
  dupes="$(grep -oE '^[A-Za-z_][A-Za-z0-9_]*=' "$ENV_FILE" | sort | uniq -d || true)"
  [ -z "$dupes" ] && return 0
  while IFS= read -r key; do
    echo "» dedup: removed an earlier duplicate of ${key%=} (last occurrence kept)"
  done <<< "$dupes"
  local tmp; tmp="$(mktemp)"
  tac "$ENV_FILE" | awk -F= '/^[[:space:]]*($|#)/ {print; next} !seen[$1]++ {print}' | tac > "$tmp"
  mv "$tmp" "$ENV_FILE"
}

upsert_env() {   # upsert_env <KEY> <VALUE> — rewrite KEY in place, append when absent
  local key="$1" value="$2"
  if grep -qE "^${key}=" "$ENV_FILE"; then
    sed -i "s|^${key}=.*|${key}=${value}|" "$ENV_FILE"
  else
    printf '\n# appended by bootstrap (Incus is the source of truth)\n%s=%s\n' "$key" "$value" >> "$ENV_FILE"
  fi
}

strip_json_comments() {   # strip_json_comments <file> — `//` line comments out, string-aware
                          # (a value's `http://…` and a comment's quotes both survive); the
                          # settings grammar's comment handling (ConfigJson: `//` only)
  awk '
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
    }' "$1"
}

# The settings-file schema (ADR-0011, ticket #122): every Settings group landed so far —
# section → key → check. Mirrors the settings-file DTOs (Platform/Config machinery plus
# each module's Options class); when a group gains a key there, extend this map too. The
# Bootstrap reports missing or invalid values by name like it reports missing env values —
# everything reported, nothing changed, never interactive; the values stay the settings
# file's own concern (the committed file is the audit trail). Machine-plane Incus keys are
# env (checked in the .env loop above); the settings-file Incus keys are checked here.
SETTINGS_SCHEMA_FILTER='
def e($p; $m): ["\u0027" + $p + "\u0027 " + $m];

def posint($p):
  if (type == "number") and (. > 0) and (. == floor) then [] else e($p; "must be a positive integer") end;

def nonnegint($p):
  if (type == "number") and (. >= 0) and (. == floor) then [] else e($p; "must not be negative") end;

def nonempty($noun; $p):
  if (type == "string") and ((gsub("^\\s+|\\s+$"; "") | length) > 0)
  then [] else e($p; "must be a non-empty " + $noun) end;

def perm($p):   # the host lowercases first (Permissions.IsValid) — case-insensitive match
  . as $v |
  if (type == "string") and ((["read", "triage", "write", "maintain", "admin"] | index($v | ascii_downcase)) != null)
  then [] else e($p; "must be a GitHub permission tier (read, triage, write, maintain, admin)") end;

def names($p):   # Orchestrator:ProfileSecrets — names only, the ProfileSecretName grammar
  if type != "object" then e($p; "must be an object of profile → secret names")
  else
    [ to_entries[] as $entry |
      (if ($entry.value | type) != "array" then
         e($p + "[" + $entry.key + "]"; "must be a list of secret names")
       else
         [ $entry.value[] as $name |
           (if (($name | type) != "string") or (($name | length) == 0) then
              e($p + "[" + $entry.key + "]"; "secret reference must be a non-empty name")
            elif ($name | test("^[A-Za-z0-9][A-Za-z0-9._-]*$") | not) then
              e($p + "[" + $entry.key + "]";
                "secret reference \u0027" + $name + "\u0027 must match [A-Za-z0-9][A-Za-z0-9._-]* (a single file name)")
            elif $name == "callback-token" then
              e($p + "[" + $entry.key + "]";
                "secret reference \u0027" + $name + "\u0027 is reserved for the per-Run callback credential")
            else [] end) ]
       end) ]
    | flatten
  end;

def labels($p):   # Orchestrator:StatusLabels — the non-empty Status label vocabulary
  if (type != "array") or (length == 0) then e($p; "must be a non-empty Status label vocabulary")
  else
    [ .[] as $label |
      (if (($label | type) != "string") or (($label | gsub("^\\s+|\\s+$"; "") | length) == 0) then
         e($p; "must not contain a blank label")
       else [] end) ]
    | flatten
  end;

def resumemap($p):   # Orchestrator:ProfileResumeSession — profile → boolean
  if type != "object" then e($p; "must be an object of profile → boolean")
  else
    [ to_entries[] as $entry |
      (if ($entry.value | type) != "boolean" then
         e($p + "[" + $entry.key + "]"; "must be a boolean")
       else [] end) ]
    | flatten
  end;

def posints($p):   # a non-empty array of positive integers (Bridge:RetryBackoffSeconds)
  if (type == "array") and (length > 0) and ([.[] | (type == "number") and (. > 0) and (. == floor)] | all)
  then [] else e($p; "must be a non-empty sequence of positive integers") end;

def boolean($p):   # a JSON boolean (Bridge:StubStayAlive)
  if type == "boolean" then [] else e($p; "must be a boolean") end;

def stringish($p):   # a JSON string, possibly empty (Bridge:CcCompletionGuard — empty = off)
  if type == "string" then [] else e($p; "must be a string (empty = off)") end;

def gates($p):   # Workers:<Name>:Enabled — the per-worker gate object
  if type != "object" then e($p; "must be a gate object")
  elif has("Enabled") | not then e($p + ":Enabled"; "is missing from the settings file")
  elif (.Enabled | type) != "boolean" then e($p + ":Enabled"; "must be a boolean")
  else [] end;

def mode($p):   # RunWorker:ProvisionMode — the provisioning posture (ADR-0010)
  if (type == "string") and ((["direct", "incus"] | index(.)) != null)
  then [] else e($p; "must be direct or incus") end;

def valid($spec; $p):
  if $spec[0] == "posint" then posint($p)
  elif $spec[0] == "nonnegint" then nonnegint($p)
  elif $spec[0] == "nonempty" then nonempty($spec[1]; $p)
  elif $spec[0] == "gates" then gates($p)
  elif $spec[0] == "mode" then mode($p)
  elif $spec[0] == "perm" then perm($p)
  elif $spec[0] == "names" then names($p)
  elif $spec[0] == "labels" then labels($p)
  elif $spec[0] == "resumemap" then resumemap($p)
  elif $spec[0] == "posints" then posints($p)
  elif $spec[0] == "boolean" then boolean($p)
  elif $spec[0] == "stringish" then stringish($p)
  else [] end;

def group($name; $spec):
  if has($name) | not then e($name; "is missing from the settings file")
  elif (.[$name] | type) != "object" then e($name; "must be a settings group (an object)")
  else
    .[$name] as $g |
    [ $spec | to_entries[] as $kv |
      (if $g | has($kv.key) | not then
         e($name + ":" + $kv.key; "is missing from the settings file")
       else
         $g[$kv.key] | valid($kv.value; $name + ":" + $kv.key)
       end) ]
    | flatten
  end;

[ group("EventLog"; {
    PollIntervalSeconds: ["posint"],
    VisibilityTimeoutSeconds: ["posint"],
    MaxAttempts: ["posint"],
    Batch: ["posint"] }),
  group("GithubSync"; {
    PollIntervalSeconds: ["posint"],
    BotLogin: ["nonempty", "login"],
    PageSize: ["posint"] }),
  group("GitHub"; {
    HttpTimeoutSeconds: ["posint"],
    SyncPatFile: ["nonempty", "secret file path"],
    WritePatFile: ["nonempty", "secret file path"] }),
  group("Workers"; {
    Orchestrator: ["gates"],
    Publisher: ["gates"],
    GithubSync: ["gates"],
    RunWorker: ["gates"] }),
  group("Orchestrator"; {
    MinCommandPermission: ["perm"],
    WorkerProfile: ["nonempty", "profile name"],
    MaxRunRetries: ["nonnegint"],
    DefaultBranchFallback: ["nonempty", "branch name"],
    ProfileSecrets: ["names"],
    StatusLabels: ["labels"],
    AwaitingUserLabel: ["nonempty", "label"],
    ProfileResumeSession: ["resumemap"] }),
  group("Incus"; {
    Endpoint: ["nonempty", "daemon endpoint"],
    CertificateFile: ["stringish"],
    Project: ["nonempty", "project name"],
    ServerFingerprint: ["stringish"],
    BaseImageFingerprint: ["stringish"],
    BridgeIp: ["stringish"],
    RegistryPort: ["posint"],
    VmCpu: ["posint"],
    VmMemory: ["nonempty", "memory limit"],
    MaxActiveVms: ["nonnegint"],
    DaemonPortBase: ["posint"],
    DaemonPortRange: ["posint"],
    VmStartTimeoutSeconds: ["posint"],
    DaemonRestartTimeoutSeconds: ["posint"],
    VmAgentBootTimeoutSeconds: ["posint"],
    WorkspaceRoot: ["nonempty", "VM-internal path"],
    BridgeNetwork: ["nonempty", "network name"],
    DockerDaemonPort: ["posint"],
    BaseImageAlias: ["nonempty", "image alias"],
    BaseImageBuildVm: ["nonempty", "VM name"],
    OperationWaitSeconds: ["posint"],
    ConnectTimeoutSeconds: ["posint"],
    ReadinessTimeoutSeconds: ["posint"],
    AgentBootPollIntervalSeconds: ["posint"],
    DaemonPollIntervalSeconds: ["posint"] }),
  group("Docker"; {
    SocketPath: ["nonempty", "socket path"],
    SocketConnectTimeoutSeconds: ["posint"],
    ReadinessConnectTimeoutSeconds: ["posint"],
    ReadinessRequestTimeoutSeconds: ["posint"] }),
  group("Bridge"; {
    HttpDeliveryTimeoutSeconds: ["posint"],
    RetryBackoffSeconds: ["posints"],
    TerminalRetryIntervalSeconds: ["posint"],
    EmptySpoolPollIntervalMs: ["posint"],
    RpcCommandTimeoutMs: ["posint"],
    StopSettleWaitMs: ["posint"],
    StdinGraceMs: ["posint"],
    SigtermGraceMs: ["posint"],
    ChildProcessPollIntervalMs: ["posint"],
    ChildProcessWaitIntervalMs: ["posint"],
    InputFile: ["nonempty", "container path"],
    Workspace: ["nonempty", "container path"],
    SessionDir: ["nonempty", "container path"],
    LogsDir: ["nonempty", "container path"],
    SpoolDir: ["nonempty", "container path"],
    MaxLogMb: ["posint"],
    GitAuthorName: ["nonempty", "git author name"],
    GitAuthorEmail: ["nonempty", "git author email"],
    AgentManifest: ["nonempty", "manifest path"],
    CcCompletionGuard: ["stringish"],
    StubStayAlive: ["boolean"] }),
  group("Build"; {
    PiVersion: ["nonempty", "version pin"],
    NodeImage: ["nonempty", "image pin"],
    DotnetSdkImage: ["nonempty", "image pin"],
    DotnetAspnetImage: ["nonempty", "image pin"],
    DockerCliImage: ["nonempty", "image pin"],
    DockerComposeImage: ["nonempty", "image pin"],
    GhVersion: ["nonempty", "version pin"],
    DockerCeVersion: ["nonempty", "version pin"],
    LazydockerVersion: ["nonempty", "version pin"],
    PostgresImage: ["nonempty", "image pin"],
    RegistryImage: ["nonempty", "image pin"],
    LokiImage: ["nonempty", "image pin"],
    AlloyImage: ["nonempty", "image pin"],
    GrafanaImage: ["nonempty", "image pin"] }),
  group("RunWorker"; {
    RunTimeoutSeconds: ["posint"],
    StopGraceSeconds: ["nonnegint"],
    ContainerUserId: ["nonnegint"],
    IdleSweepSeconds: ["posint"],
    IdleVmStopMinutes: ["posint"],
    AgentNetwork: ["nonempty", "network name"],
    CallbackBaseUrl: ["nonempty", "base URL"],
    ImageTag: ["nonempty", "tag"],
    WorkspaceRoot: ["nonempty", "run-tree root"],
    WorkspaceHostRoot: ["stringish"],
    SecretsDir: ["stringish"],
    SecretsHostDir: ["stringish"],
    ProvisionMode: ["mode"],
    StubBehavior: ["nonempty", "stub lever"],
    StubSpecApproval: ["boolean"],
    IncusCallbackPort: ["posint"],
    ContainerStartTimeoutSeconds: ["posint"],
    ContainerStatusPollIntervalSeconds: ["posint"],
    WatchdogPollIntervalSeconds: ["posint"] }) ]
| flatten | .[]
';

settings_check() {   # settings_check <file> — one problem per line ('Section:Key' message),
                     # nothing when clean; a broken file is a report, never a repair
  local stripped
  stripped="$(strip_json_comments "$1")" || return 0
  if ! printf '%s\n' "$stripped" | jq -e 'type == "object"' >/dev/null 2>&1; then
    echo "the file is not valid JSON (or its top level is not an object)"
    return 0
  fi
  printf '%s\n' "$stripped" | jq -r "$SETTINGS_SCHEMA_FILTER"
}

# ── 1. preflight ────────────────────────────────────────────────────────────────────
echo "── 1/5 preflight ────────────────────────────────────────────────"

for tool in task docker incus curl jq; do
  have "$tool" || problem "tool '$tool' is not installed" "install it (this repo drives everything through task + docker + incus)"
done

if have docker && ! docker info >/dev/null 2>&1; then
  problem "the docker daemon is unreachable" "start the docker service (systemctl start docker)"
fi
if have incus && ! incus info >/dev/null 2>&1; then
  problem "the incus daemon is unreachable" "initialize incus and add yourself to the 'incus-admin' group, then re-login (newgrp incus-admin)"
fi

if [ ! -f "$ENV_FILE" ]; then
  if [ -f "$ENV_EXAMPLE" ]; then
    cp "$ENV_EXAMPLE" "$ENV_FILE"
    echo "» created $ENV_FILE from $ENV_EXAMPLE (validate the copied values below)"
  else
    problem "$ENV_FILE is missing" "and so is $ENV_EXAMPLE — restore the example from git"
  fi
fi

if [ -f "$ENV_FILE" ]; then
  dedup_env
  # the values Bootstrap cannot repair: presence + non-placeholder
  # (fingerprint and bridge IP are repaired later, so they are not checked here)
  for key in POSTGRES_DB POSTGRES_USER POSTGRES_HOST_PORT STORAGE_ROOT STORAGE_HOST_ROOT \
             SECRETS_DIR SECRETS_HOST_DIR \
             REGISTRY_HOST_PORT LOKI_HOST_PORT GRAFANA_HOST_PORT GRAFANA_ADMIN_USER \
             GRAFANA_ADMIN_PASSWORD; do
    if missing_value "$(env_value "$key")"; then
      problem "$ENV_FILE: '$key' is missing or a placeholder" "set a real value in $ENV_FILE (see the comment next to it in $ENV_EXAMPLE)"
    fi
  done

  # the *_HOST_* values must be ABSOLUTE and match their compose bind source
  for pair in "STORAGE_ROOT:../runtime/runs:STORAGE_HOST_ROOT" "SECRETS_DIR:../secrets:SECRETS_HOST_DIR"; do
    IFS=: read -r rel rel_default abs <<< "$pair"
    relv="$(env_value "$rel")"; relv="${relv:-$rel_default}"   # fall back to the compose default
    absv="$(env_value "$abs")"
    if [ -n "$absv" ]; then
      rel_abs="$(cd "$(dirname "$ENV_FILE")" && realpath -m "$relv" 2>/dev/null || true)"
      if [ "$absv" != "$rel_abs" ]; then
        problem "$ENV_FILE: '$abs' ($absv) does not match the absolute path of '$rel' ($relv)" "set '$abs' to the absolute host path of '$rel' resolved from deploy/ (the Run Worker resolves these paths on the host)"
      fi
    else
      problem "$ENV_FILE: '$abs' is missing" "set '$abs' to the absolute host path of '$rel' (resolved from deploy/: $relv)"
    fi
  done
fi

# the host-managed secret files (names travel in deploy/config/settings.json — Orchestrator:ProfileSecrets, values never leave secrets/)
for f in "$SECRETS_DIR/github-sync-pat.txt" "$SECRETS_DIR/github-write-pat.txt" \
         "$SECRETS_DIR/auth.json" "$SECRETS_DIR/incus-client.pem"; do
  [ -s "$f" ] || problem "missing or empty secret file: $f" "create it (see the README quick start for the PAT files; incus-client.pem comes from deploy/incus/projects/setup-azh-project.sh)"
done

# the settings file (ADR-0011) is committed — nothing generates it; the host fails without it
[ -f "$SETTINGS_CONFIG" ] || problem "missing $SETTINGS_CONFIG" "it is committed to the repo — restore it (git checkout -- $SETTINGS_CONFIG)"

# every Settings group's keys against the landed schema (ADR-0011, ticket #122): missing
# and invalid values are reported by name, nothing is generated or repaired, never
# interactive — a broken settings file fails bring-up here, before the stack starts
if [ -f "$SETTINGS_CONFIG" ] && have jq; then
  while IFS= read -r finding; do
    [ -n "$finding" ] || continue
    problem "$SETTINGS_CONFIG: $finding" \
      "fix the value in $SETTINGS_CONFIG — every key is explicit, nothing generates or repairs it (the host reports the same key at startup)"
  done < <(settings_check "$SETTINGS_CONFIG")
fi

# the sync PAT's login must equal GithubSync:BotLogin in settings.json (README quick start)
if [ -s "$SECRETS_DIR/github-sync-pat.txt" ] && have curl && have jq && [ -f "$SETTINGS_CONFIG" ]; then
  bot_login="$(strip_json_comments "$SETTINGS_CONFIG" | jq -r '."GithubSync".BotLogin' 2>/dev/null || true)"
  pat_login="$(curl -fsS --max-time 15 -H "Authorization: Bearer $(cat "$SECRETS_DIR/github-sync-pat.txt")" https://api.github.com/user 2>/dev/null | jq -r '.login' 2>/dev/null || true)"
  if [ -n "$bot_login" ] && [ "$pat_login" != "$bot_login" ]; then
    problem "the sync PAT's login is '$pat_login', but GithubSync:BotLogin is '$bot_login'" "create a PAT whose user is $bot_login and put it in $SECRETS_DIR/github-sync-pat.txt (GithubSync commands only that user)"
  fi
fi

# the base image must exist (Bootstrap does not rebuild it per run)
if have incus && incus info >/dev/null 2>&1; then
  incus image list --format json "$ALIAS" 2>/dev/null | jq -e 'length > 0' >/dev/null 2>&1 \
    || problem "the base image alias '$ALIAS' does not exist in Incus" "build it once: task bootstrap --rebuild-base (or task incus-base-image)"
fi

if [ "${#PROBLEMS[@]}" -gt 0 ]; then
  echo
  echo "✗ preflight failed: ${#PROBLEMS[@]} problem(s); fix these and re-run:"
  local_i=0
  for p in "${PROBLEMS[@]}"; do
    local_i=$((local_i + 1))
    printf '\n  %d) %s\n     → %s\n' "$local_i" "${p%%$'\t'*}" "${p##*$'\t'}"
  done
  exit 1
fi
echo "» preflight clean"

# ── 2. transport repair (idempotent; the setup script fails closed on trust drift) ──
echo "── 2/5 incus transport ──────────────────────────────────────────"
if ! incus project show "$PROJECT" >/dev/null 2>&1 || [ ! -s "$SECRETS_DIR/incus-client.pem" ]; then
  echo "» project '$PROJECT' or the client certificate is missing — running setup-azh-project.sh"
  ./deploy/incus/projects/setup-azh-project.sh
else
  echo "» project '$PROJECT' and the client certificate are in place"
fi

# ── 3. drift convergence (Incus is the source of truth; fixes are printed) ──────────
echo "── 3/5 drift convergence ────────────────────────────────────────"

if [ "$REBUILD_BASE" = 1 ]; then
  echo "» --rebuild-base: building the $ALIAS VM image (a few minutes over the network)…"
  task incus-base-image
fi

base_fp="$(incus image list --format json "$ALIAS" | jq -r '.[0].fingerprint')"
# the managed bridge's name is the settings file's Incus:BridgeNetwork (ticket #132)
BRIDGE_NETWORK="$(setting_str BridgeNetwork)"
require_setting "Incus:BridgeNetwork" "$BRIDGE_NETWORK"
bridge_ip="$(incus network get "$BRIDGE_NETWORK" ipv4.address | cut -d/ -f1)"

if [ -n "$(env_value Incus__BaseImageFingerprint)" ]; then
  # the fingerprint moved into the settings file (Incus:BaseImageFingerprint): drop the
  # legacy .env line — an env override would forever shadow the file's drift repair
  sed -i '/^Incus__BaseImageFingerprint=/d' "$ENV_FILE"
  echo "» legacy Incus__BaseImageFingerprint removed from $ENV_FILE (the key lives in $SETTINGS_CONFIG now)"
fi
if [ "$(setting_str BaseImageFingerprint)" != "$base_fp" ]; then
  sed -i "s|^\(    \"BaseImageFingerprint\": \"\).*\"|\1${base_fp}\"|" "$SETTINGS_CONFIG"
  echo "» drift fixed: Incus:BaseImageFingerprint → $base_fp"
else
  echo "» Incus:BaseImageFingerprint is in sync ($base_fp)"
fi

# the bridge IP's single home is the settings file (Incus:BridgeIp); the publish value
# compose interpolates (INCUS_BRIDGE_IP) is exported from the file by settings-env.sh
# above and re-exported here after a fix — the bootstrap's own compose runs read it
if [ "$(setting_str BridgeIp)" != "$bridge_ip" ]; then
  sed -i "s|^\(    \"BridgeIp\": \"\).*\"|\1${bridge_ip}\"|" "$SETTINGS_CONFIG"
  export INCUS_BRIDGE_IP="$bridge_ip"
  echo "» drift fixed: Incus:BridgeIp → $bridge_ip"
else
  echo "» Incus:BridgeIp is in sync ($bridge_ip)"
fi

# ── 4. build everything ─────────────────────────────────────────────────────────────
echo "── 4/5 build ────────────────────────────────────────────────────"
if [ "$FAST" = 1 ]; then
  echo "» --fast: skipping the image builds (build-agents, rebuild); the end-state check will require the images to exist"
else
  echo "» building the agent profile images and pushing them to the local registry…"
  task build-agents
  echo "» building the control-plane images (.NET code is built inside)…"
  task rebuild
fi

# ── 5. end-state verification + summary ─────────────────────────────────────────────
echo "── 5/5 end-state ────────────────────────────────────────────────"
FAILURES=0

# the agent image tag is the settings file's RunWorker:ImageTag (ticket #132)
AGENT_IMAGE_TAG="$(setting_str ImageTag)"
require_setting "RunWorker:ImageTag" "$AGENT_IMAGE_TAG"

# every agent profile image (agents/<profile>/ → agent-<profile>:<ImageTag>)
for dir in agents/*/; do
  profile="$(basename "$dir")"
  [ "$profile" = "_runtime" ] && continue
  if docker image inspect "agent-${profile}:${AGENT_IMAGE_TAG}" >/dev/null 2>&1; then
    echo "» agent image present: agent-${profile}:${AGENT_IMAGE_TAG}"
  else
    echo "✗ agent image missing: agent-${profile}:${AGENT_IMAGE_TAG}" >&2
    FAILURES=$((FAILURES + 1))
  fi
done

# the control-plane images (compose project <name>-<service>)
for svc in app-host migrator; do
  image="${COMPOSE_PROJECT}-${svc}:latest"
  if docker image inspect "$image" >/dev/null 2>&1; then
    echo "» control-plane image present: $image"
  else
    echo "✗ control-plane image missing: $image" >&2
    FAILURES=$((FAILURES + 1))
  fi
done

# the local registry (up after build-agents' layered `up registry`; in --fast mode a
# down registry is a note, not a failure — Bootstrap started nothing)
registry_port="$(env_value REGISTRY_HOST_PORT)"
registry_port="${registry_port:-5000}"
if curl -fsS --max-time 5 "http://127.0.0.1:${registry_port}/v2/_catalog?n=100" >/dev/null 2>&1; then
  echo "» local registry answers on 127.0.0.1:${registry_port}"
  repos="$(curl -fsS "http://127.0.0.1:${registry_port}/v2/_catalog?n=100" | jq -r '.repositories[]' 2>/dev/null || true)"
  for dir in agents/*/; do
    profile="$(basename "$dir")"
    [ "$profile" = "_runtime" ] && continue
    if echo "$repos" | grep -qx "library/agent-${profile}"; then
      echo "» registry holds library/agent-${profile}"
    else
      echo "✗ registry misses library/agent-${profile} (run without --fast to build and push)" >&2
      FAILURES=$((FAILURES + 1))
    fi
  done
elif [ "$FAST" = 1 ]; then
  echo "» note: the local registry is not running (nothing was started; it comes up with build-agents / run-incus)"
else
  echo "✗ the local registry does not answer on 127.0.0.1:${registry_port} (build-agents should have brought it up)" >&2
  FAILURES=$((FAILURES + 1))
fi

if [ "$FAILURES" -gt 0 ]; then
  echo
  echo "✗ bootstrap failed: $FAILURES end-state problem(s) above" >&2
  exit 1
fi

echo
echo "═══════════════════════════════════════════════════════════════════"
echo "» converged. provision mode: $(setting_str ProvisionMode) (the settings file)"
echo "» base image fingerprint: $base_fp"
echo "» bridge IP: $bridge_ip"
echo "» next: task run-incus"
echo "═══════════════════════════════════════════════════════════════════"
