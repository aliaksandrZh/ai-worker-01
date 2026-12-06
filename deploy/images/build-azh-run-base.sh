#!/usr/bin/env bash
#
# Builds and imports the Run Worker base VM image (azh-run-base) from the
# declarative definition next to this script (ADR-0010; spec #80).
#
# Env knobs (both optional):
#   DOCKER_VERSION    — the pinned docker-ce version; default matches the YAML's
#                       baked state; a bump = a commit to azh-run-base.yaml + this default
#   INCUS_BRIDGE_IP   — the Incus bridge's host-side IPv4; must match deploy/.env's
#                       INCUS_BRIDGE_IP (the registry mirror target the VM daemons pull from)
#
# Requires: distrobuilder (sudo-capable; install per
# https://linuxcontainers.org/distrobuilder/docs/latest/howto/install/),
# the incus CLI (group incus-admin), and an initialized Incus.
#
set -euo pipefail

cd "$(dirname "$0")/../.."   # repo root: relative paths below are repo-relative

DEF="deploy/images/azh-run-base.yaml"

command -v distrobuilder >/dev/null 2>&1 || {
  echo "distrobuilder is not installed — install per https://linuxcontainers.org/distrobuilder/docs/latest/howto/install/" >&2
  exit 1
}
incus info >/dev/null 2>&1 || {
  echo "the incus daemon is unreachable (group membership? initialized?)" >&2
  exit 1
}

DOCKER_VERSION="${DOCKER_VERSION:-26.0.0-1}"
INCUS_BRIDGE_IP="${INCUS_BRIDGE_IP:-10.200.0.1}"

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

# Render the placeholders — the committed YAML never carries environment values.
sed -e "s/__DOCKER_VERSION__/$DOCKER_VERSION/g" \
    -e "s/__BRIDGE_IP__/$INCUS_BRIDGE_IP/g" \
    "$DEF" > "$TMP/azh-run-base.yaml"

# Build a single unified VM tarball (sudo: distrobuilder builds a chroot).
(cd "$TMP" && sudo distrobuilder build-incus --unified-incus --vm azh-run-base.yaml)

if ! ls "$TMP"/incus*.tar* >/dev/null 2>&1; then
  echo "unexpected distrobuilder output — artifacts kept in $TMP for inspection" >&2
  ls -l "$TMP" >&2
  trap - EXIT
  exit 1
fi

incus image import "$TMP"/incus.tar.xz
FP=$(incus image list --format csv -c f | head -n1)
echo "Imported fingerprint: $FP"

# Re-point the alias the operator and the readiness docs reference.
incus image alias delete azh-run-base 2>/dev/null || true
incus image alias create azh-run-base "$FP"

echo "Rebuilt azh-run-base (docker-ce $DOCKER_VERSION, bridge $INCUS_BRIDGE_IP)."
echo "UPDATE deploy/.env: Incus__BaseImageFingerprint=$FP  (readiness checks the fingerprint, not the alias)"
