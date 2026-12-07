#!/usr/bin/env bash
#
# One-time setup of the hardened Incus transport (ticket #92, amending ADR-0010): the
# Run Worker stops being a host-admin unix-socket client and becomes a restricted TLS
# client confined to a dedicated Incus project.
#
# Idempotent on consistent state (re-runs are no-ops); on DRIFT — a trust-store
# certificate whose bundle is not on disk, or a bundle not in the trust store — it fails
# closed instead of silently swapping trust: convergence here would mean replacing a
# certificate some client may still hold. The error names both remedies.
#
# What it does:
#   1. Creates the `azh` project with every `features.*` off — a pure instance sandbox
#      that shares the base VM image, the profiles and the bridge network from the
#      default project (a restricted certificate can reach them only this way: a
#      project-scoped cert sees the default project's shared resources, while its own
#      project's redacted network config carries no IPv4 address — observed on 6.0.7).
#   2. Generates the client certificate ONCE (a PEM bundle: CERTIFICATE + PRIVATE KEY)
#      into the host-managed secrets directory — the same delivery as the GitHub PAT
#      files: a file under `secrets/`, mounted read-only into the app host, never baked,
#      never an environment value.
#   3. Adds the certificate to the Incus trust store restricted to the `azh` project.
#   4. Verifies the result: the restricted client can reach the daemon over HTTPS and is
#      REFUSED outside its project (negative check — write to the default project → 403).
#   5. Prints the daemon's server-certificate fingerprint for the optional
#      `Incus__ServerFingerprint` pin in deploy/.env.
#
# Env knobs (all optional):
#   SECRETS_DIR   — the host-managed secrets directory (default: repo-root `secrets/`,
#                   the same value deploy/.env's SECRETS_DIR resolves to)
#   PROJECT       — the project name (default: azh, the code default `Incus:Project`)
#
# Requires: incus CLI (admin socket access), openssl, curl.
#
set -euo pipefail

cd "$(dirname "$0")/../../.."   # repo root: relative paths below are repo-relative

PROJECT="${PROJECT:-azh}"
ENDPOINT="${Incus__Endpoint:-https://127.0.0.1:8443}"   # one variable per knob (ticket #108)
SECRETS_DIR="${SECRETS_DIR:-secrets}"
CERT_BUNDLE="$SECRETS_DIR/incus-client.pem"
CERT_NAME="azh-worker"
TRUST_FINGERPRINT=""
SERVER_FINGERPRINT=""

incus info >/dev/null 2>&1 || { echo "the incus daemon is unreachable (group membership?)" >&2; exit 1; }

# ── 1. the project: a pure instance sandbox ─────────────────────────────────────────
if ! incus project show "$PROJECT" >/dev/null 2>&1; then
  # --description has no shorthand on Incus 6.0.7 (`-d` is rejected)
  incus project create "$PROJECT" --description "Run Worker VMs only (ticket #92: the restricted TLS client's sandbox)"
fi
# every feature off = the project shares the default project's images, profiles and
# networks; nothing else (instances only) can exist inside it
incus project set "$PROJECT" \
  features.images=false features.profiles=false \
  features.storage.volumes=false features.storage.buckets=false \
  features.networks=false features.networks.zones=false

# ── 2. the client certificate, once, into the host-managed secrets dir ──────────────
mkdir -p "$SECRETS_DIR"
if [ -f "$CERT_BUNDLE" ]; then
  echo "» certificate bundle exists: $CERT_BUNDLE (kept)"
else
  # the bundle carries the private key — owner-only on disk; the umask is scoped to this
  # subshell: a leaked umask 177 made the later mktemp -d directories mode 600 (no execute
  # bit) and the verification section died writing into them (observed)
  (
    umask 177
    TMP_KEY="$(mktemp "$SECRETS_DIR/.incus-client-key.XXXXXX")"
    TMP_CRT="$(mktemp "$SECRETS_DIR/.incus-client-crt.XXXXXX")"
    openssl genrsa -out "$TMP_KEY" 2048 2>/dev/null
    openssl req -new -x509 -key "$TMP_KEY" -out "$TMP_CRT" -days 825 -subj "/CN=$CERT_NAME"
    cat "$TMP_CRT" "$TMP_KEY" > "$CERT_BUNDLE"   # the bundle the app host loads (IncusTlsClient)
    rm -f "$TMP_KEY" "$TMP_CRT"
  )
  echo "» generated certificate bundle: $CERT_BUNDLE"
fi

# ── 3. the trust store: restricted, scoped to the project ───────────────────────────
TRUST_CRT="$(mktemp)"
openssl x509 -in "$CERT_BUNDLE" -out "$TRUST_CRT" 2>/dev/null
TRUST_FINGERPRINT="$(openssl x509 -in "$TRUST_CRT" -noout -fingerprint -sha256 | cut -d= -f2 | tr -d : | tr 'A-F' 'a-f')"
# the trust store lists fingerprints in the short (12-hex) form — match by prefix
SHORT_FINGERPRINT="${TRUST_FINGERPRINT:0:12}"
PRESENT_LINE="$(incus config trust list --format csv -c nfp 2>/dev/null | awk -F, -v n="$CERT_NAME" '$1 == n {print $2":"$1}')"
PRESENT_FINGERPRINT="${PRESENT_LINE%%:*}"
if [ -n "$PRESENT_FINGERPRINT" ]; then
  if [ "$PRESENT_FINGERPRINT" != "$SHORT_FINGERPRINT" ]; then
    echo "» trust store holds a DIFFERENT '$CERT_NAME' certificate (fingerprint $PRESENT_FINGERPRINT) — state drift:" >&2
    echo "  the bundle on disk ($CERT_BUNDLE) is NOT the certificate the daemon trusts." >&2
    echo "  Pick one:" >&2
    echo "    a) the on-disk bundle is the real one → drop the stale trust entry and re-run:" >&2
    echo "         incus config trust remove $PRESENT_FINGERPRINT && $0" >&2
    echo "    b) the trusted one is the real one → restore ITS bundle over $CERT_BUNDLE, then re-run." >&2
    exit 1
  fi
  echo "» trust store already holds the certificate (restricted)"
else
  incus config trust add-certificate --restricted --projects "$PROJECT" --name "$CERT_NAME" "$TRUST_CRT"
  echo "» added to the trust store: restricted, projects: $PROJECT"
fi
rm -f "$TRUST_CRT"

# ── 4. verification over the hardened transport ─────────────────────────────────────
VERIFY_DIR="$(mktemp -d)"
VERIFY_CRT="$VERIFY_DIR/c.pem"; VERIFY_KEY="$VERIFY_DIR/k.pem"
openssl x509 -in "$CERT_BUNDLE" -out "$VERIFY_CRT"
openssl rsa -in "$CERT_BUNDLE" -out "$VERIFY_KEY" 2>/dev/null
SERVER_CRT="$(mktemp)"
openssl s_client -connect "$(echo $ENDPOINT | sed s#https://##)" -servername localhost -cert "$VERIFY_CRT" -key "$VERIFY_KEY" </dev/null 2>/dev/null \
  | openssl x509 -out "$SERVER_CRT" 2>/dev/null || true
SERVER_FINGERPRINT="$(openssl x509 -in "$SERVER_CRT" -noout -fingerprint -sha256 2>/dev/null | cut -d= -f2 | tr -d : | tr 'A-F' 'a-f' || true)"
rm -rf "$VERIFY_DIR" "$SERVER_CRT"

# the verification curls accept the daemon's self-signed server certificate (-k): what they
# verify is the CLIENT certificate's trust and project confinement, not the server chain
CURL="curl -sSk --cert $CERT_BUNDLE"
ROOT_OK=$(bash -c "$CURL -o /dev/null -w '%{http_code}' $ENDPOINT/1.0") || ROOT_OK="000"
echo "» GET /1.0 over HTTPS with the client certificate: HTTP $ROOT_OK"
[ "$ROOT_OK" = "200" ] || { echo "the restricted client cannot reach the daemon — check the trust store" >&2; exit 1; }

# the negative check: outside the project, the daemon refuses the restricted certificate
DEFAULT_WRITE=$(bash -c "$CURL -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/json' \
  -d '{\"name\":\"azh-negative-check\",\"source\":{\"type\":\"none\"}}' $ENDPOINT/1.0/instances?project=default") || DEFAULT_WRITE="000"
echo "» instance create in the default project (negative check): HTTP $DEFAULT_WRITE"
[ "$DEFAULT_WRITE" = "403" ] || {
  echo "expected the default project to refuse the restricted certificate (403), got $DEFAULT_WRITE" >&2; exit 1;
}

# ── 5. the optional server-certificate pin ──────────────────────────────────────────
echo
echo "» done. deploy/.env additions for incus mode:"
echo "    Incus__CertificateFile=/etc/pi-agent/secrets/incus-client.pem   # compose maps the secrets mount"
echo "    Incus__BridgeIp=\$INCUS_BRIDGE_IP                                # compose wires this already"
if [ -n "$SERVER_FINGERPRINT" ]; then
  echo "    # optional pin of the daemon's server certificate:"
  echo "    Incus__ServerFingerprint=$SERVER_FINGERPRINT"
fi
