#!/usr/bin/env bash
# Build, push and roll out OutPost2 to the lab cluster.
#
#   ./deploy/k8s/apply.sh            build + push + apply + wait
#   ./deploy/k8s/apply.sh --no-build apply only (config change, no new image)
#
# Run it from the repo root. Everything secret is read from .env, which is gitignored,
# and from the cluster itself - this repo is public, so no lab address, token or
# AppRole credential may ever be written into a committed file.
set -euo pipefail

# Git Bash rewrites any argument that looks like an absolute POSIX path, so the
# `kubectl exec garage-0 -- /garage` calls below arrive as
# `C:/Program Files/Git/garage` and the exec fails with a file-not-found that reads
# like a broken image. Nothing in this script wants that translation.
export MSYS_NO_PATHCONV=1

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$REPO_ROOT"

K8S_DIR="deploy/k8s"
NS="outpost2"
# The fixed dev S3 key. Not a secret: Garage here is single-node, cluster-internal,
# and holds staging buffers that are re-fetched from Graph if lost.
OP2_S3_ACCESS_KEY_ID="GK0000000000000000000000d2"
OP2_S3_SECRET="00000000000000000000000000000000000000000000000000000000000000d2"
TAG="$(git rev-parse --short HEAD)"

[ -f .env ] || { echo "no .env in $REPO_ROOT - cannot build the secrets" >&2; exit 1; }
set -a; . ./.env; set +a

# Lab addresses live in .env, never here: this repo is public.
for v in OP2_REGISTRY OP2_STORAGE_CLASS OP2_LAN_HOST OP2_PUBLIC_HOST; do
  [ -n "${!v:-}" ] || { echo "$v is not set in .env - see .env.example" >&2; exit 1; }
done
REGISTRY="$OP2_REGISTRY"
IMAGE="$REGISTRY/outpost2-web"

# Fills the placeholders in a manifest. Every manifest goes through this, not only
# 30-web.yaml, because the storage class and host names are placeholders too.
render() {
  sed -e "s|__TAG__|$TAG|g" -e "s|__REGISTRY__|$OP2_REGISTRY|g" \
      -e "s|__STORAGE_CLASS__|$OP2_STORAGE_CLASS|g" -e "s|__LAN_HOST__|$OP2_LAN_HOST|g" \
      -e "s|__PUBLIC_HOST__|$OP2_PUBLIC_HOST|g" "$1"
}

if [ "${1:-}" != "--no-build" ]; then
  echo "==> building $IMAGE:$TAG"
  docker build -f src/OutPost2.Web/Dockerfile -t "$IMAGE:$TAG" .
  echo "==> pushing $IMAGE:$TAG"
  docker push "$IMAGE:$TAG"
fi

echo "==> namespace"
kubectl apply -f "$K8S_DIR/00-namespace.yaml"

# --- secrets -----------------------------------------------------------------
# The lab CA comes from the cluster's own keyvault-tls secret rather than from a file
# on this workstation: it is the identical bytes, it needs no path that only exists on
# one machine, and it stays right when the CA is rotated.
echo "==> secrets"
CA_CRT="$(kubectl -n keyvault get secret keyvault-tls -o jsonpath='{.data.ca\.crt}' | base64 -d)"

kubectl -n "$NS" create secret generic outpost2-vault \
  --from-literal=role_id="$OP2_VAULT_ROLE_ID" \
  --from-literal=secret_id="$OP2_VAULT_SECRET_ID" \
  --from-literal=ca.crt="$CA_CRT" \
  --dry-run=client -o yaml | kubectl apply -f -

# Generated once and then left alone: regenerating it would orphan the database.
if ! kubectl -n "$NS" get secret outpost2-postgres >/dev/null 2>&1; then
  kubectl -n "$NS" create secret generic outpost2-postgres \
    --from-literal=password="$(head -c 24 /dev/urandom | base64 | tr -d '/+=' | head -c 28)"
fi

kubectl -n "$NS" create secret generic outpost2-app \
  --from-literal=OutPost2__Entra__ClientId="${ENTRA_CLIENT_ID:-}" \
  --from-literal=OutPost2__Entra__ClientSecret="${ENTRA_CLIENT_SECRET:-}" \
  --from-literal=OutPost2__Entra__PersonalAccounts="${ENTRA_PERSONAL_ACCOUNTS:-false}" \
  --from-literal=OutPost2__Google__ClientId="${GOOGLE_CLIENT_ID:-}" \
  --from-literal=OutPost2__Google__ClientSecret="${GOOGLE_CLIENT_SECRET:-}" \
  --from-literal=OutPost2__GitHub__ClientId="${GITHUB_CLIENT_ID:-}" \
  --from-literal=OutPost2__GitHub__ClientSecret="${GITHUB_CLIENT_SECRET:-}" \
  --from-literal=OutPost2__GitHub__AllowedUserIds="${GITHUB_ALLOWED_USER_IDS:-}" \
  --from-literal=OutPost2__Feedback__Url="${FEEDBACK_YOUTRACK_URL:-}" \
  --from-literal=OutPost2__Feedback__Token="${FEEDBACK_YOUTRACK_TOKEN:-}" \
  --from-literal=OutPost2__Telegram__BotToken="${TELEGRAM_BOT_TOKEN:-}" \
  --dry-run=client -o yaml | kubectl apply -f -

# --- garage config, straight from the dev stack's own files ------------------
kubectl -n "$NS" create configmap garage-config \
  --from-file=garage.toml=docker/garage/garage.toml \
  --from-file=init.sh=docker/garage/init.sh \
  --dry-run=client -o yaml | kubectl apply -f -

# --- workloads ---------------------------------------------------------------
echo "==> postgres + garage"
render "$K8S_DIR/10-postgres.yaml" | kubectl apply -f -
render "$K8S_DIR/20-garage.yaml" | kubectl apply -f -
kubectl -n "$NS" rollout status statefulset/postgres --timeout=300s
kubectl -n "$NS" rollout status statefulset/garage   --timeout=300s

# --- garage bootstrap ---------------------------------------------------------
# Driven from here rather than from a Job because dxflrs/garage:v2.1.0 is built FROM
# scratch: it has no /bin/sh, so the init.sh the compose stack mounts cannot execute.
# The binary itself takes arguments fine, so each step is one exec. Idempotent.
garage() { kubectl -n "$NS" exec garage-0 -- /garage -c /etc/garage.toml "$@" 2>/dev/null | grep -v INFO; }

echo "==> garage bootstrap"
if garage layout show | grep -qi "dc1"; then
  echo "    layout already assigned"
else
  NODE="$(garage status | awk '/==== HEALTHY NODES ====/{f=1;next} f && NF && $1!="ID" {print $1; exit}')"
  garage layout assign -z dc1 -c 10G "$NODE" >/dev/null
  # +1, not the current version. `layout show` prints the version in force; applying
  # that same number is rejected with "Invalid new layout version", which reads like a
  # parse error and is really an off-by-one.
  CUR="$(garage layout show | awk '/Current cluster layout version/{print $NF; exit}')"
  garage layout apply --version "$(( ${CUR:-0} + 1 ))" >/dev/null
  echo "    layout applied to $NODE"
fi

garage key info "$OP2_S3_ACCESS_KEY_ID" >/dev/null 2>&1 ||   garage key import --yes -n op2-dev "$OP2_S3_ACCESS_KEY_ID" "$OP2_S3_SECRET" >/dev/null

for B in op2-staging op2-attachments; do
  garage bucket info "$B" >/dev/null 2>&1 || garage bucket create "$B" >/dev/null
  garage bucket allow --read --write --owner "$B" --key "$OP2_S3_ACCESS_KEY_ID" >/dev/null
done
garage bucket list

echo "==> web ($TAG)"
render "$K8S_DIR/30-web.yaml" | kubectl apply -f -
render "$K8S_DIR/40-ingress.yaml" | kubectl apply -f -
kubectl -n "$NS" rollout status deployment/outpost2-web --timeout=300s

echo
echo "serving: http://$OP2_LAN_HOST/healthz"
kubectl -n "$NS" get pods
