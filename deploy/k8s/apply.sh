#!/usr/bin/env bash
# Build, push and roll out OutPost2 to the lab cluster.
#
#   ./deploy/k8s/apply.sh                       build + push + apply + wait
#   ./deploy/k8s/apply.sh --no-build            apply only; the image for TAG must already
#                                               be in the registry
#   ./deploy/k8s/apply.sh --render-only <dir>   validate and render every manifest into
#                                               <dir>, then stop: no build, push or apply
#
#   --tag <tag>   use this image tag instead of `git rev-parse --short HEAD`. Only with
#                 --no-build or --render-only: a fresh build is always tagged with HEAD.
#
# Run it from anywhere in the repo. Everything secret is read from .env, which is
# gitignored, and from the cluster itself - this repo is public, so no lab address, token
# or AppRole credential may ever be written into a committed file.
#
# --render-only still reads the Vault CA from the cluster: it feeds the secret checksum
# on the pod template, and a render without it would not be the render that gets applied.
# `kubectl diff -f <dir>` then shows exactly what an apply would change.
set -euo pipefail

# Git Bash rewrites any argument that looks like an absolute POSIX path, so the
# `kubectl exec garage-0 -- /garage` calls below arrive as
# `C:/Program Files/Git/garage` and the exec fails with a file-not-found that reads
# like a broken image. Nothing in this script wants that translation.
export MSYS_NO_PATHCONV=1

usage() { sed -n '2,19p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

MODE=build
RENDER_OUT=""
TAG_OVERRIDE=""
while [ $# -gt 0 ]; do
  case "$1" in
    --no-build)    MODE=no-build; shift ;;
    --render-only) [ $# -ge 2 ] || { echo "--render-only needs a directory" >&2; exit 2; }
                   MODE=render-only; RENDER_OUT="$2"; shift 2 ;;
    --tag)         [ $# -ge 2 ] || { echo "--tag needs a value" >&2; exit 2; }
                   TAG_OVERRIDE="$2"; shift 2 ;;
    -h|--help)     usage; exit 0 ;;
    *)             echo "unknown argument: $1" >&2; usage >&2; exit 2 ;;
  esac
done
if [ -n "$TAG_OVERRIDE" ] && [ "$MODE" = build ]; then
  echo "--tag only goes with --no-build or --render-only; a build is always tagged with HEAD" >&2
  exit 2
fi

# Resolved before the cd below, so a relative <dir> means relative to where you ran it.
if [ -n "$RENDER_OUT" ] && [[ "$RENDER_OUT" != /* ]] && [[ ! "$RENDER_OUT" =~ ^[A-Za-z]: ]]; then
  RENDER_OUT="$PWD/$RENDER_OUT"
fi

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$REPO_ROOT"

K8S_DIR="deploy/k8s"
NS="outpost2"
# The fixed dev S3 key. Not a secret: Garage here is single-node, cluster-internal,
# and holds staging buffers that are re-fetched from Graph if lost.
OP2_S3_ACCESS_KEY_ID="GK0000000000000000000000d2"
OP2_S3_SECRET="00000000000000000000000000000000000000000000000000000000000000d2"
TAG="${TAG_OVERRIDE:-$(git rev-parse --short HEAD)}"

# --- .env ----------------------------------------------------------------------
# Parsed, never sourced: .env is data, and `source` would run anything in it and expand
# every `$` inside a secret. KEY=VALUE lines only; blank lines and `#` comments are
# skipped, a leading `export ` is tolerated, one pair of matching surrounding quotes is
# stripped, and nothing is expanded. Only the names below are taken, and they are set
# as plain shell variables rather than exported, so no child process inherits them.
REQUIRED_VARS=(
  OP2_REGISTRY OP2_STORAGE_CLASS OP2_LAN_HOST OP2_PUBLIC_HOST
  OP2_VAULT_ROLE_ID OP2_VAULT_SECRET_ID
  OP2_K8S_VAULT_ADDR OP2_K8S_VAULT_TLS_SECRET
)
OPTIONAL_VARS=(
  ENTRA_CLIENT_ID ENTRA_CLIENT_SECRET ENTRA_PERSONAL_ACCOUNTS
  GOOGLE_CLIENT_ID GOOGLE_CLIENT_SECRET
  GITHUB_CLIENT_ID GITHUB_CLIENT_SECRET GITHUB_ALLOWED_USER_IDS
  FEEDBACK_YOUTRACK_URL FEEDBACK_YOUTRACK_TOKEN
  TELEGRAM_BOT_TOKEN
)
WANTED=" ${REQUIRED_VARS[*]} ${OPTIONAL_VARS[*]} "

load_env() {
  local line key val
  while IFS= read -r line || [ -n "$line" ]; do
    line="${line%$'\r'}"
    [[ "$line" =~ ^[[:space:]]*(#.*)?$ ]] && continue
    if [[ ! "$line" =~ ^[[:space:]]*(export[[:space:]]+)?([A-Za-z_][A-Za-z0-9_]*)=(.*)$ ]]; then
      echo "warning: .env: ignoring a line that is not KEY=VALUE" >&2
      continue
    fi
    key="${BASH_REMATCH[2]}"
    val="${BASH_REMATCH[3]}"
    [[ "$WANTED" == *" $key "* ]] || continue
    # Trailing whitespace outside any quotes is not part of the value.
    val="${val%"${val##*[![:space:]]}"}"
    if [ "${#val}" -ge 2 ]; then
      case "$val" in
        \"*\"|\'*\') val="${val:1:${#val}-2}" ;;
      esac
    fi
    printf -v "$key" '%s' "$val"
  done < .env
}

[ -f .env ] || { echo "no .env in $REPO_ROOT - cannot build the secrets" >&2; exit 1; }
load_env

# Everything required is checked here, before anything is built, pushed or applied, so a
# missing AppRole credential cannot surface halfway through a rollout.
missing=0
for v in "${REQUIRED_VARS[@]}"; do
  if [ -z "${!v:-}" ]; then
    echo "$v is not set in .env - see .env.example" >&2
    missing=1
  fi
done
[ "$missing" -eq 0 ] || exit 1

if [[ ! "$OP2_K8S_VAULT_TLS_SECRET" =~ ^[a-z0-9]([-a-z0-9]*[a-z0-9])?/[a-z0-9]([-.a-z0-9]*[a-z0-9])?$ ]]; then
  echo "OP2_K8S_VAULT_TLS_SECRET must be <namespace>/<secret-name>" >&2
  exit 1
fi
if [[ ! "$TAG" =~ ^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$ ]]; then
  echo "not a valid image tag: $TAG" >&2
  exit 1
fi

REGISTRY="$OP2_REGISTRY"
IMAGE="$REGISTRY/outpost2-web"
VAULT_TLS_NS="${OP2_K8S_VAULT_TLS_SECRET%%/*}"
VAULT_TLS_NAME="${OP2_K8S_VAULT_TLS_SECRET#*/}"

# --- secret material ----------------------------------------------------------------
# The Vault CA comes from the cluster's own TLS secret for Vault rather than from a file
# on this workstation: it is the identical bytes, it needs no path that only exists on
# one machine, and it stays right when the CA is rotated.
CA_CRT="$(kubectl -n "$VAULT_TLS_NS" get secret "$VAULT_TLS_NAME" -o jsonpath='{.data.ca\.crt}' | base64 -d)"
[ -n "$CA_CRT" ] || { echo "no ca.crt in the Vault TLS secret named by OP2_K8S_VAULT_TLS_SECRET" >&2; exit 1; }

# The literals both generated secrets are built from, in one place so the checksum
# below covers exactly what is applied.
APP_SECRET_ARGS=(
  --from-literal=OutPost2__Entra__ClientId="${ENTRA_CLIENT_ID:-}"
  --from-literal=OutPost2__Entra__ClientSecret="${ENTRA_CLIENT_SECRET:-}"
  --from-literal=OutPost2__Entra__PersonalAccounts="${ENTRA_PERSONAL_ACCOUNTS:-false}"
  --from-literal=OutPost2__Google__ClientId="${GOOGLE_CLIENT_ID:-}"
  --from-literal=OutPost2__Google__ClientSecret="${GOOGLE_CLIENT_SECRET:-}"
  --from-literal=OutPost2__GitHub__ClientId="${GITHUB_CLIENT_ID:-}"
  --from-literal=OutPost2__GitHub__ClientSecret="${GITHUB_CLIENT_SECRET:-}"
  --from-literal=OutPost2__GitHub__AllowedUserIds="${GITHUB_ALLOWED_USER_IDS:-}"
  --from-literal=OutPost2__Feedback__Url="${FEEDBACK_YOUTRACK_URL:-}"
  --from-literal=OutPost2__Feedback__Token="${FEEDBACK_YOUTRACK_TOKEN:-}"
  --from-literal=OutPost2__Telegram__BotToken="${TELEGRAM_BOT_TOKEN:-}"
)
VAULT_SECRET_ARGS=(
  --from-literal=role_id="$OP2_VAULT_ROLE_ID"
  --from-literal=secret_id="$OP2_VAULT_SECRET_ID"
  --from-literal=ca.crt="$CA_CRT"
)

# A changed .env alone never rolls the pod: the env comes from secretRefs, the pod
# template is unchanged, so the Deployment has nothing to roll and the old values stay
# loaded until something else restarts it. Stamping a hash of the secret material onto
# the template turns "the secret changed" into "the template changed". Only the hash is
# rendered, never the values.
SECRET_CHECKSUM="$(printf '%s\0' "${APP_SECRET_ARGS[@]}" "${VAULT_SECRET_ARGS[@]}" | sha256sum | cut -c1-64)"

# --- render ---------------------------------------------------------------------------
# Plain string replacement in bash, not sed: a value holding `|`, `&` or `\` is copied
# through literally. The replacement is quoted so bash 5.2's patsub_replacement does not
# turn `&` into the matched text.
render() {
  local src="$1" dst="$2" content
  content="$(cat "$src")"
  content="${content//__TAG__/"$TAG"}"
  content="${content//__REGISTRY__/"$OP2_REGISTRY"}"
  content="${content//__STORAGE_CLASS__/"$OP2_STORAGE_CLASS"}"
  content="${content//__LAN_HOST__/"$OP2_LAN_HOST"}"
  content="${content//__PUBLIC_HOST__/"$OP2_PUBLIC_HOST"}"
  content="${content//__VAULT_ADDR__/"$OP2_K8S_VAULT_ADDR"}"
  content="${content//__SECRET_CHECKSUM__/"$SECRET_CHECKSUM"}"
  printf '%s\n' "$content" > "$dst"
}

MANIFESTS=(00-namespace.yaml 10-postgres.yaml 20-garage.yaml 30-web.yaml 40-ingress.yaml)

if [ "$MODE" = render-only ]; then
  mkdir -p "$RENDER_OUT"
  RENDERED="$RENDER_OUT"
else
  # The rendered files are handed to kubectl on stdin, never by path: with
  # MSYS_NO_PATHCONV set, a Windows kubectl.exe cannot resolve Git Bash's /tmp, and
  # the first apply failed with "path does not exist" on the lab deploy.
  RENDERED="$(mktemp -d)"
  # The rendered files carry real addresses; do not leave them lying in /tmp.
  trap 'rm -rf "$RENDERED"' EXIT
fi

for m in "${MANIFESTS[@]}"; do
  render "$K8S_DIR/$m" "$RENDERED/$m"
done

# Every placeholder must be gone before anything is applied. A placeholder that slips
# through either fails the apply halfway (after the namespace and secrets went in) or,
# worse, applies: `image: __REGISTRY__/...` is a perfectly valid string.
if left="$(grep -HnoE '__[A-Z_]+__' "${MANIFESTS[@]/#/$RENDERED/}")"; then
  echo "unfilled placeholders after rendering:" >&2
  echo "$left" >&2
  exit 1
fi

if [ "$MODE" = render-only ]; then
  echo "rendered ${#MANIFESTS[@]} manifests for $IMAGE:$TAG into $RENDER_OUT"
  exit 0
fi

# --- image ----------------------------------------------------------------------------
image_exists() {
  docker manifest inspect "$1" >/dev/null 2>&1 \
    || docker manifest inspect --insecure "$1" >/dev/null 2>&1 \
    || docker buildx imagetools inspect "$1" >/dev/null 2>&1
}

if [ "$MODE" = build ]; then
  echo "==> building $IMAGE:$TAG"
  docker build -f src/OutPost2.Web/Dockerfile -t "$IMAGE:$TAG" .
  echo "==> pushing $IMAGE:$TAG"
  docker push "$IMAGE:$TAG"
else
  # The Deployment is Recreate: the running pod is deleted before the new one is
  # scheduled. Pointing it at a tag that was never pushed - the default after any new
  # commit, since TAG is HEAD - leaves nothing serving and a pod stuck in ImagePullBackOff.
  echo "==> checking $IMAGE:$TAG is in the registry"
  if ! image_exists "$IMAGE:$TAG"; then
    echo "$IMAGE:$TAG is not in the registry. Build it (drop --no-build), or pass" >&2
    echo "--tag with the tag that is running now. Nothing has been applied." >&2
    exit 1
  fi
fi

echo "==> namespace"
kubectl apply -f - < "$RENDERED/00-namespace.yaml"

# --- secrets -----------------------------------------------------------------
echo "==> secrets"
kubectl -n "$NS" create secret generic outpost2-vault "${VAULT_SECRET_ARGS[@]}" \
  --dry-run=client -o yaml | kubectl apply -f -

# Generated once and then left alone: regenerating it would orphan the database.
if ! kubectl -n "$NS" get secret outpost2-postgres >/dev/null 2>&1; then
  kubectl -n "$NS" create secret generic outpost2-postgres \
    --from-literal=password="$(head -c 24 /dev/urandom | base64 | tr -d '/+=' | head -c 28)"
fi

kubectl -n "$NS" create secret generic outpost2-app "${APP_SECRET_ARGS[@]}" \
  --dry-run=client -o yaml | kubectl apply -f -

# --- garage config, straight from the dev stack's own files ------------------
kubectl -n "$NS" create configmap garage-config \
  --from-file=garage.toml=docker/garage/garage.toml \
  --from-file=init.sh=docker/garage/init.sh \
  --dry-run=client -o yaml | kubectl apply -f -

# --- workloads ---------------------------------------------------------------
echo "==> postgres + garage"
kubectl apply -f - < "$RENDERED/10-postgres.yaml"
kubectl apply -f - < "$RENDERED/20-garage.yaml"
kubectl -n "$NS" rollout status statefulset/postgres --timeout=300s
kubectl -n "$NS" rollout status statefulset/garage   --timeout=300s

# --- garage bootstrap ---------------------------------------------------------
# Driven from here rather than from a Job because dxflrs/garage:v2.1.0 is built FROM
# scratch: it has no /bin/sh, so the init.sh the compose stack mounts cannot execute.
# The binary itself takes arguments fine, so each step is one exec. Idempotent.
garage() { kubectl -n "$NS" exec garage-0 -- /garage -c /etc/garage.toml "$@" 2>/dev/null | grep -v INFO; }

echo "==> garage bootstrap"
# Not `garage layout show | grep -q`: under pipefail, grep -q exiting early can SIGPIPE
# the left side, and an assigned layout would then read as unassigned.
if grep -qi "dc1" <<<"$(garage layout show)"; then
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
kubectl apply -f - < "$RENDERED/30-web.yaml"
kubectl apply -f - < "$RENDERED/40-ingress.yaml"
kubectl -n "$NS" rollout status deployment/outpost2-web --timeout=300s

echo
echo "serving: http://$OP2_LAN_HOST/healthz"
kubectl -n "$NS" get pods
