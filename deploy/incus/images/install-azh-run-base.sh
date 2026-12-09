#!/usr/bin/env bash
# Runs INSIDE the build VM (incus exec): installs Docker and bakes the daemon
# configuration. The outer build script renders the placeholders and feeds this
# via stdin; the content must stay byte-identical in spirit to
# WorkflowVmManager.DaemonDropIn / DaemonJson (the drift-repair baseline), and the
# drop-in's FILE NAME comes from the same settings-file key the worker reads
# (Incus:DaemonDropInName) — a name mismatch would fire the drift repair on every
# fresh VM.
#
# Placeholders (rendered by the outer script, never committed):
#   __DOCKER_VERSION__     — the pinned docker-ce version (Build:DockerCeVersion)
#   __BRIDGE_IP__          — the Incus bridge's host-side IPv4 (registry mirror target)
#   __LAZYDOCKER_VERSION__ — the pinned lazydocker version, no leading "v" (Build:LazydockerVersion)
#   __DROP_IN_NAME__       — the docker systemd drop-in's file name (Incus:DaemonDropInName)
#   __DAEMON_PORT__        — the VM's Docker TCP listener port (Incus:DockerDaemonPort —
#                            the same key the worker's drift-repair baseline reads)
set -euo pipefail

export DEBIAN_FRONTEND=noninteractive

apt-get update -qq
apt-get install -y -qq ca-certificates curl htop

install -m 0755 -d /etc/apt/keyrings
curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo $VERSION_CODENAME) stable" > /etc/apt/sources.list.d/docker.list
apt-get update -qq

apt-get install -y -qq docker-ce=__DOCKER_VERSION__ docker-ce-cli=__DOCKER_VERSION__ containerd.io docker-buildx-plugin docker-compose-plugin

mkdir -p /etc/systemd/system/docker.service.d
cat > /etc/systemd/system/docker.service.d/__DROP_IN_NAME__ <<EOF
[Service]
ExecStart=
ExecStart=/usr/bin/dockerd -H fd:// -H tcp://0.0.0.0:__DAEMON_PORT__ --containerd=/run/containerd/containerd.sock
EOF
# (An empty ExecStart= resets the stock unit line; `hosts` in daemon.json must NOT
# be used — it conflicts with socket activation.)

cat > /etc/docker/daemon.json <<EOF
{"registry-mirrors": ["http://__BRIDGE_IP__:5000"], "insecure-registries": ["__BRIDGE_IP__:5000"]}
EOF

systemctl daemon-reload
systemctl enable docker.service
systemctl restart docker.service

# The docker group is created by the docker-ce package; membership is granted
# so lazydocker also connects to the daemon from a non-root terminal (the Incus
# UI terminal root is always fine — /var/run/docker.sock is group docker).
usermod -aG docker ubuntu

# Interactive terminal tools for the Incus UI terminal (ticket #103) — they run
# only when a developer opens them, never as services or background processes:
# htop shows the VM's processes and resource usage; lazydocker shows the
# containers of the VM's Docker daemon. lazydocker is not in Ubuntu 24.04 —
# it comes from a pinned GitHub release, checksum-verified for reproducibility.
LAZYDOCKER_VERSION=__LAZYDOCKER_VERSION__
case "$(dpkg --print-architecture)" in
  amd64) LAZYDOCKER_ARCH=x86_64 ;;   # dpkg arch → lazydocker release asset arch
  arm64) LAZYDOCKER_ARCH=arm64 ;;
  *) echo "unsupported architecture for lazydocker" >&2; exit 1 ;;
esac
LAZYDOCKER_ASSET="lazydocker_${LAZYDOCKER_VERSION}_Linux_${LAZYDOCKER_ARCH}.tar.gz"
curl -fsSL "https://github.com/jesseduffield/lazydocker/releases/download/v${LAZYDOCKER_VERSION}/${LAZYDOCKER_ASSET}" -o "/tmp/${LAZYDOCKER_ASSET}"
curl -fsSL "https://github.com/jesseduffield/lazydocker/releases/download/v${LAZYDOCKER_VERSION}/checksums.txt" -o /tmp/lazydocker.checksums
grep " ${LAZYDOCKER_ASSET}$" /tmp/lazydocker.checksums \
  | { cd /tmp && sha256sum -c -; }
tar -xzf "/tmp/${LAZYDOCKER_ASSET}" -C /usr/local/bin lazydocker
rm -f "/tmp/${LAZYDOCKER_ASSET}" /tmp/lazydocker.checksums

# Self-check: both interactive tools answer before the image is published.
htop --version > /dev/null
lazydocker --version | grep -qF "${LAZYDOCKER_VERSION}"

docker version --format "server {{.Server.Version}}"
