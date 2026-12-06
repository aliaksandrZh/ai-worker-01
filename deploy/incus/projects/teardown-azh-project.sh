#!/usr/bin/env bash
#
# Teardown of the hardened Incus transport setup — the counterpart of
# setup-azh-project.sh: removes the restricted trust-store certificate, the client
# certificate bundle from the host-managed secrets dir, and the `azh` project itself.
#
# Safety: the project may hold Run Worker VMs. Instances are listed and the project is
# deleted only when it is empty — or with FORCE=1, which stops and deletes every
# instance in it (their Docker caches and anything inside is destroyed).
#
# Env knobs (same as the setup script):
#   SECRETS_DIR   — the host-managed secrets directory (default: repo-root `secrets/`)
#   PROJECT       — the project name (default: azh)
#   FORCE=1       — stop and delete the project's instances before deleting the project
#
# Requires: incus CLI (admin socket access).
#
set -euo pipefail

cd "$(dirname "$0")/../../.."   # repo root: relative paths below are repo-relative

PROJECT="${PROJECT:-azh}"
SECRETS_DIR="${SECRETS_DIR:-secrets}"
CERT_NAME="azh-worker"
CERT_BUNDLE="$SECRETS_DIR/incus-client.pem"

incus info >/dev/null 2>&1 || { echo "the incus daemon is unreachable (group membership?)" >&2; exit 1; }

# ── 1. the trust-store certificate (remove wants the fingerprint, not the name) ─────
FP=$(incus config trust list --format csv -c nfp 2>/dev/null | awk -F, -v n="$CERT_NAME" '$1 == n {print $2}')
if [ -n "$FP" ]; then
  incus config trust remove "$FP"
  echo "» removed trust entry $CERT_NAME ($FP)"
else
  echo "» no trust entry named $CERT_NAME"
fi

# ── 2. the client certificate bundle (the app host's secret file) ───────────────────
if [ -f "$CERT_BUNDLE" ]; then
  rm -f "$CERT_BUNDLE"
  echo "» removed $CERT_BUNDLE"
else
  echo "» no bundle at $CERT_BUNDLE"
fi
rmdir "$SECRETS_DIR" 2>/dev/null || true   # only disappears when the operator's other secrets are gone

# ── 3. the project — only when empty, unless FORCE ──────────────────────────────────
if incus project show "$PROJECT" >/dev/null 2>&1; then
  INSTANCES=$(incus list --project "$PROJECT" --format csv -c n 2>/dev/null)
  if [ -n "$INSTANCES" ] && [ "${FORCE:-0}" != "1" ]; then
    echo "» project $PROJECT still holds instances — refusing (set FORCE=1 to stop+delete them):" >&2
    printf '    %s\n' $INSTANCES >&2
    exit 1
  fi
  for NAME in $INSTANCES; do
    incus stop --project "$PROJECT" "$NAME" --force 2>/dev/null || true
    incus delete --project "$PROJECT" "$NAME" --force
    echo "» deleted instance $NAME"
  done
  incus project delete "$PROJECT"
  echo "» project $PROJECT deleted"
else
  echo "» no project $PROJECT"
fi
