#!/usr/bin/env bash
#
# Bootstrap (GLOSSARY.md): converge the dev machine to a ready-to-run state.
# Starts NOTHING — launching the stack stays `task run-incus`.
#
# What it does, in order:
#   1. Preflight — ONE pass, ONE report: tool availability, deploy/.env (created from
#      deploy/.env.example when missing; placeholder `<…>`/empty values count as missing),
#      the required secret files, and that the sync PAT's GitHub login equals
#      `GithubSync:BotLogin` from deploy/config/settings.json. Never interactive: anything
#      missing is reported with a remedy and the run aborts (exit 1).
#   2. Transport repair — when the `azh` project or the client certificate is missing,
#      the idempotent deploy/incus/projects/setup-azh-project.sh is invoked (it fails
#      closed on trust drift and names both remedies).
#   3. Drift convergence — Incus is the source of truth: the base image fingerprint
#      (`Incus__BaseImageFingerprint`, readiness checks the fingerprint, never the alias)
#      and the bridge IP (`INCUS_BRIDGE_IP`) are rewritten in deploy/.env when they
#      diverge, each fix printed. Everything else is only reported. A note on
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
ALIAS="azh-run-base"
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
             SECRETS_DIR SECRETS_HOST_DIR RunWorker__ProvisionMode Incus__Endpoint \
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

# the sync PAT's login must equal GithubSync:BotLogin in settings.json (README quick start)
if [ -s "$SECRETS_DIR/github-sync-pat.txt" ] && have curl && have jq && [ -f "$SETTINGS_CONFIG" ]; then
  bot_login="$(sed 's://.*$::' "$SETTINGS_CONFIG" | jq -r '."GithubSync".BotLogin' 2>/dev/null || true)"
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
bridge_ip="$(incus network get incusbr0 ipv4.address | cut -d/ -f1)"

if [ "$(env_value Incus__BaseImageFingerprint)" != "$base_fp" ]; then
  upsert_env Incus__BaseImageFingerprint "$base_fp"
  echo "» drift fixed: Incus__BaseImageFingerprint → $base_fp"
else
  echo "» Incus__BaseImageFingerprint is in sync ($base_fp)"
fi

if [ "$(env_value INCUS_BRIDGE_IP)" != "$bridge_ip" ]; then
  upsert_env INCUS_BRIDGE_IP "$bridge_ip"
  echo "» drift fixed: INCUS_BRIDGE_IP → $bridge_ip"
else
  echo "» INCUS_BRIDGE_IP is in sync ($bridge_ip)"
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

# every agent profile image (agents/<profile>/ → agent-<profile>:latest)
for dir in agents/*/; do
  profile="$(basename "$dir")"
  [ "$profile" = "_runtime" ] && continue
  if docker image inspect "agent-${profile}:latest" >/dev/null 2>&1; then
    echo "» agent image present: agent-${profile}:latest"
  else
    echo "✗ agent image missing: agent-${profile}:latest" >&2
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
echo "» converged. provision mode: $(env_value RunWorker__ProvisionMode)"
echo "» base image fingerprint: $base_fp"
echo "» bridge IP: $bridge_ip"
echo "» next: task run-incus"
echo "═══════════════════════════════════════════════════════════════════"
