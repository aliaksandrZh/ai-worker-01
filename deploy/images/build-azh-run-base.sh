#!/usr/bin/env bash
#
# Builds and imports the Run Worker base VM image (azh-run-base) from the
# cloud-init definition next to this script (ADR-0010; spec #80).
#
# Zero new host-side dependencies: only the incus CLI (group incus-admin) and an
# initialized Incus. The Docker install happens inside the build VM over the
# network (~a few minutes; occasional rebuilds only — this is the accepted cost
# of the cloud-init approach).
#
# Env knobs (both optional):
#   DOCKER_VERSION    — the pinned docker-ce version; a bump = a commit to the
#                       cloud-init definition + this default
#   INCUS_BRIDGE_IP   — the Incus bridge's host-side IPv4; must match deploy/.env's
#                       INCUS_BRIDGE_IP (the registry mirror target)
#
set -euo pipefail

cd "$(dirname "$0")/../.."   # repo root: relative paths below are repo-relative

DEF="deploy/images/azh-run-base.cloud-init.yaml"
BUILD_VM="azh-img-build"
ALIAS="azh-run-base"
DOCKER_VERSION="${DOCKER_VERSION:-26.0.0-1}"
INCUS_BRIDGE_IP="${INCUS_BRIDGE_IP:-10.200.0.1}"

incus info >/dev/null 2>&1 || {
  echo "the incus daemon is unreachable (group membership? initialized?)" >&2
  exit 1
}

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

# Render the placeholders — the committed YAML never carries environment values.
sed -e "s/__DOCKER_VERSION__/$DOCKER_VERSION/g" \
    -e "s/__BRIDGE_IP__/$INCUS_BRIDGE_IP/g" \
    "$DEF" > "$TMP/cloud-init.yaml"

# Clean slate for the build VM.
incus delete "$BUILD_VM" --force 2>/dev/null || true

echo "» launching build VM $BUILD_VM (images:ubuntu/24.04, cloud-init install)"
incus launch images:ubuntu/24.04 "$BUILD_VM" --vm \
  --config "user.user-data=$(cat "$TMP/cloud-init.yaml")"

echo "» waiting for cloud-init (Docker install runs inside; a few minutes)…"
if ! incus exec "$BUILD_VM" -- cloud-init status --wait >/dev/null 2>&1; then
  echo "cloud-init did not finish cleanly — inspect with: incus exec $BUILD_VM -- cloud-init status --long" >&2
  trap - EXIT
  exit 1
fi

echo "» verifying docker inside the build VM"
incus exec "$BUILD_VM" -- docker version --format "server {{.Server.Version}}" \
  || { echo "docker does not answer inside the VM" >&2; trap - EXIT; exit 1; }
incus exec "$BUILD_VM" -- docker info 2>/dev/null | grep -q "10.200.0.1\|$INCUS_BRIDGE_IP" \
  || { echo "the registry mirror is not visible in docker info" >&2; trap - EXIT; exit 1; }

echo "» stopping and publishing"
incus stop "$BUILD_VM" --timeout 120
incus publish "$BUILD_VM" \
  --alias "$ALIAS" \
  --reuse \
  --description "azh Run Worker base VM: Ubuntu 24.04, docker-ce $DOCKER_VERSION (built $(date -u +%Y-%m-%dT%H:%MZ), ADR-0010)"

incus delete "$BUILD_VM" --force 2>/dev/null || true

FP=$(incus image list --format csv -c f "$ALIAS" | head -n1)
echo "Imported fingerprint: $FP"
echo "Rebuilt $ALIAS (docker-ce $DOCKER_VERSION, bridge $INCUS_BRIDGE_IP)."
echo "UPDATE deploy/.env: Incus__BaseImageFingerprint=$FP  (readiness checks the fingerprint, not the alias)"
