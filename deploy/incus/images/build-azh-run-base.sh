#!/usr/bin/env bash
#
# Builds and imports the Run Worker base VM image (azh-run-base): launches a
# stock images:ubuntu/24.04 VM, runs the install script (deploy/incus/images/
# install-azh-run-base.sh) inside it, then stops and publishes (ADR-0010; #80).
#
# Zero new host-side dependencies: only the incus CLI (group incus-admin) and an
# initialized Incus. The install happens inside the build VM over the network
# (a few minutes; occasional rebuilds only).
#
# Env knobs (all optional):
#   DOCKER_VERSION    — the pinned docker-ce version; a bump = a commit to the
#                       install script + this default
#   LAZYDOCKER_VERSION  — the pinned lazydocker version (no leading "v"; ticket
#                       #103); a bump = a commit to the install script + this
#                       default
#   INCUS_BRIDGE_IP   — the Incus bridge's host-side IPv4; by default it is read
#                       from Incus itself (no stale-default footgun); override only
#                       if deploy/.env's INCUS_BRIDGE_IP disagrees with the bridge
#
# The build identity and the VM contract are the settings file's Incus group
# (deploy/config/settings.json, ticket #132): the build VM name (Incus:BaseImageBuildVm),
# the image alias (Incus:BaseImageAlias), the managed bridge network
# (Incus:BridgeNetwork — the bridge IP is read from IT, not a hardcoded name) and the
# Docker daemon port inside the VM (Incus:DockerDaemonPort — the same key the worker's
# drop-in baseline uses, so image and worker can never disagree on the port).
# The docker drop-in's FILE NAME is read from the same file (Incus:DaemonDropInName) —
# the same key the worker reads, so the baked image and the drift-repair baseline can
# never disagree on the path. Fail-closed: a missing key aborts the build instead of
# baking a mismatched value.
#
set -euo pipefail

cd "$(dirname "$0")/../../.."   # repo root: relative paths below are repo-relative

SETTINGS="deploy/config/settings.json"
INNER="deploy/incus/images/install-azh-run-base.sh"
# the settings-file value of one Incus-group key: string keys via setting_str, integer
# keys via setting_int (the same shape the DaemonDropInName read already used)
setting_str() { sed -n "s/^[[:space:]]*\"$1\"[[:space:]]*:[[:space:]]*\"\([^\"]*\)\".*/\1/p" "$SETTINGS" | head -n1; }
setting_int() { sed -n "s/^[[:space:]]*\"$1\"[[:space:]]*:[[:space:]]*\([0-9][0-9]*\).*/\1/p" "$SETTINGS" | head -n1; }

BUILD_VM="$(setting_str BaseImageBuildVm)"
ALIAS="$(setting_str BaseImageAlias)"
BRIDGE_NETWORK="$(setting_str BridgeNetwork)"
DOCKER_DAEMON_PORT="$(setting_int DockerDaemonPort)"
DROP_IN_NAME="$(setting_str DaemonDropInName)"
for key_value in "BaseImageBuildVm:$BUILD_VM" "BaseImageAlias:$ALIAS" "BridgeNetwork:$BRIDGE_NETWORK" \
                 "DockerDaemonPort:$DOCKER_DAEMON_PORT" "DaemonDropInName:$DROP_IN_NAME"; do
  key="${key_value%%:*}"; value="${key_value#*:}"
  [ -n "$value" ] || {
    echo "Incus:$key is missing or empty in $SETTINGS — refusing to bake an image the worker does not read" >&2
    exit 1
  }
done
DOCKER_VERSION="${DOCKER_VERSION:-5:29.10.1-1~ubuntu.24.04~noble}"
LAZYDOCKER_VERSION="${LAZYDOCKER_VERSION:-0.25.2}"
# The bridge IP comes from Incus itself, on the settings-named network — the source of
# truth both the VM's daemon.json mirror and deploy/.env must agree with.
INCUS_BRIDGE_IP="${INCUS_BRIDGE_IP:-$(incus network get "$BRIDGE_NETWORK" ipv4.address | cut -d/ -f1)}"
echo "» bridge IP: $INCUS_BRIDGE_IP (network $BRIDGE_NETWORK, Incus:BridgeNetwork)"
echo "» drop-in name: $DROP_IN_NAME (Incus:DaemonDropInName)"
echo "» VM docker daemon port: $DOCKER_DAEMON_PORT (Incus:DockerDaemonPort)"

incus info >/dev/null 2>&1 || {
  echo "the incus daemon is unreachable (group membership? initialized?)" >&2
  exit 1
}

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

# Render the placeholders — the committed scripts never carry environment values.
sed -e "s/__DOCKER_VERSION__/$DOCKER_VERSION/g" \
    -e "s/__BRIDGE_IP__/$INCUS_BRIDGE_IP/g" \
    -e "s/__LAZYDOCKER_VERSION__/$LAZYDOCKER_VERSION/g" \
    -e "s/__DROP_IN_NAME__/$DROP_IN_NAME/g" \
    -e "s/__DAEMON_PORT__/$DOCKER_DAEMON_PORT/g" \
    "$INNER" > "$TMP/install.sh"

# Clean slate for the build VM (a previous failed run's leftover is disposed).
incus delete "$BUILD_VM" --force 2>/dev/null || true

echo "» launching build VM $BUILD_VM (images:ubuntu/24.04)"
incus launch images:ubuntu/24.04 "$BUILD_VM" --vm

echo "» waiting for the guest to boot…"
boot_wait=0
until [ "$(incus exec "$BUILD_VM" -- systemctl is-system-running 2>/dev/null || true)" = "running" ]; do
  sleep 5
  boot_wait=$((boot_wait + 5))
  [ "$boot_wait" -lt 180 ] || {
    echo "the VM did not finish booting in 180s — console: incus console $BUILD_VM --show-log" >&2
    trap - EXIT
    exit 1
  }
done

echo "» installing Docker, htop + lazydocker and baking the daemon configuration (a few minutes over the network)…"
if ! incus exec "$BUILD_VM" -- bash -s < "$TMP/install.sh"; then
  echo "install failed inside the VM — it is kept for inspection (incus exec $BUILD_VM -- bash)" >&2
  trap - EXIT
  exit 1
fi

echo "» verifying"
incus exec "$BUILD_VM" -- docker version --format "server {{.Server.Version}}" \
  || { echo "docker does not answer inside the VM" >&2; trap - EXIT; exit 1; }
incus exec "$BUILD_VM" -- docker info 2>/dev/null | grep -q "$INCUS_BRIDGE_IP" \
  || { echo "the registry mirror is not visible in docker info" >&2; trap - EXIT; exit 1; }
incus exec "$BUILD_VM" -- bash -c "curl -fs http://localhost:$DOCKER_DAEMON_PORT/_ping >/dev/null" \
  || { echo "the TCP listener ($DOCKER_DAEMON_PORT, Incus:DockerDaemonPort) is not answering inside the VM" >&2; trap - EXIT; exit 1; }
incus exec "$BUILD_VM" -- htop --version > /dev/null 2>&1 \
  || { echo "htop does not run inside the VM" >&2; trap - EXIT; exit 1; }
incus exec "$BUILD_VM" -- lazydocker --version 2> /dev/null | grep -qF "$LAZYDOCKER_VERSION" \
  || { echo "lazydocker $LAZYDOCKER_VERSION does not run inside the VM" >&2; trap - EXIT; exit 1; }

echo "» stopping and publishing"
incus stop "$BUILD_VM" --timeout 120
incus publish "$BUILD_VM" \
  --alias "$ALIAS" \
  --reuse \
  description="azh Run Worker base VM: Ubuntu 24.04, docker-ce $DOCKER_VERSION, lazydocker $LAZYDOCKER_VERSION (built $(date -u +%Y-%m-%dT%H:%MZ), ADR-0010)"

incus delete "$BUILD_VM" --force 2>/dev/null || true

FP=$(incus image list --format csv -c f "$ALIAS" | head -n1)
echo "Imported fingerprint: $FP"
echo "Rebuilt $ALIAS (docker-ce $DOCKER_VERSION, lazydocker $LAZYDOCKER_VERSION, bridge $INCUS_BRIDGE_IP)."
echo "UPDATE deploy/.env: Incus__BaseImageFingerprint=$FP  (readiness checks the fingerprint, not the alias)"
