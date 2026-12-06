#!/usr/bin/env bash
# Runs INSIDE the build VM (incus exec): installs Docker and bakes the daemon
# configuration. The outer build script renders the placeholders and feeds this
# via stdin; the content must stay byte-identical in spirit to
# WorkflowVmManager.DaemonDropIn / DaemonJson (the drift-repair baseline).
#
# Placeholders (rendered by the outer script, never committed):
#   __DOCKER_VERSION__  — the pinned docker-ce version
#   __BRIDGE_IP__       — the Incus bridge's host-side IPv4 (registry mirror target)
set -euo pipefail

export DEBIAN_FRONTEND=noninteractive

apt-get update -qq
apt-get install -y -qq ca-certificates curl

install -m 0755 -d /etc/apt/keyrings
curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo $VERSION_CODENAME) stable" > /etc/apt/sources.list.d/docker.list
apt-get update -qq

apt-get install -y -qq docker-ce=__DOCKER_VERSION__ docker-ce-cli=__DOCKER_VERSION__ containerd.io docker-buildx-plugin docker-compose-plugin

mkdir -p /etc/systemd/system/docker.service.d
cat > /etc/systemd/system/docker.service.d/tcp.conf <<EOF
[Service]
ExecStart=
ExecStart=/usr/bin/dockerd -H fd:// -H tcp://0.0.0.0:2375 --containerd=/run/containerd/containerd.sock
EOF
# (An empty ExecStart= resets the stock unit line; `hosts` in daemon.json must NOT
# be used — it conflicts with socket activation.)

cat > /etc/docker/daemon.json <<EOF
{"registry-mirrors": ["http://__BRIDGE_IP__:5000"], "insecure-registries": ["__BRIDGE_IP__:5000"]}
EOF

systemctl daemon-reload
systemctl enable docker.service
systemctl restart docker.service

docker version --format "server {{.Server.Version}}"
