#!/bin/sh
# Start Vault, then make it usable without a human: initialise on first boot, unseal on
# every boot, and make sure the transit mount, the KEK and the application token all exist.
#
# This lives inside the Vault container rather than in a sidecar on purpose. The outage on
# 2026-11-12 happened because provisioning was a separate `restart: "no"` container: when
# the host rebooted, Docker restarted Vault and did not restart the sidecar, so Vault came
# back with no op2-transit mount and the web app answered every mail call with
# `no handler for route "op2-transit/decrypt/op2-kek"`. A step that must run on every boot
# cannot live in a container that only runs on `compose up`.
#
# The unseal key and root token are written to /vault/file/init, beside the data they
# unseal. They share a volume on purpose: a backup that takes one without the other
# restores to an unopenable safe, so there is no useful state where they are apart.
# /vault/file is the one path the image pre-creates owned by the `vault` user, which is
# what a named volume mounted there inherits; a volume on any other path arrives
# root-owned and Vault cannot write to it. That is
# auto-unseal without a KMS: anyone who can read the volume can read the data, so this is
# worth no more than the host's own disk. It is a deliberate trade for a single-user,
# single-host deployment, and it is strictly better than the dev mode it replaced, which
# kept the master key in RAM and lost every credential on reboot.
set -eu

VAULT_ADDR="http://127.0.0.1:8200"
export VAULT_ADDR

CONFIG="${OP2_VAULT_CONFIG:-/vault/config/vault.hcl}"
INIT_DIR="${OP2_VAULT_INIT_DIR:-/vault/file/init}"
UNSEAL_FILE="$INIT_DIR/unseal.key"
ROOT_FILE="$INIT_DIR/root.token"

MOUNT="${OP2_VAULT_MOUNT:-op2-transit}"
KEY="${OP2_VAULT_KEY:-op2-kek}"
APP_TOKEN="${OP2_VAULT_TOKEN:-}"

if [ -z "$APP_TOKEN" ]; then
  echo "vault-boot: OP2_VAULT_TOKEN is not set; the web app would have no way in." >&2
  exit 1
fi

mkdir -p "$INIT_DIR"
chmod 700 "$INIT_DIR" 2>/dev/null || true

vault server -config="$CONFIG" &
SERVER_PID=$!
trap 'kill -TERM "$SERVER_PID" 2>/dev/null || true' INT TERM

# `vault status` exits 0 unsealed, 2 sealed, and something else while the listener is not
# up yet. Both 0 and 2 mean it is answering, which is all we are waiting for here.
listening=0
tries=0
while [ "$tries" -lt 60 ]; do
  set +e
  vault status >/dev/null 2>&1
  rc=$?
  set -e
  if [ "$rc" -eq 0 ] || [ "$rc" -eq 2 ]; then listening=1; break; fi
  tries=$((tries + 1))
  sleep 1
done

if [ "$listening" -ne 1 ]; then
  echo "vault-boot: Vault did not start listening within 60s." >&2
  kill -TERM "$SERVER_PID" 2>/dev/null || true
  exit 1
fi

# `vault status` is non-zero while sealed, so it can never gate an `if` directly.
status_field() {
  set +e
  vault status 2>/dev/null | awk -v want="$1" '$1 == want { print $2 }'
  set -e
}

if [ "$(status_field Initialized)" != "true" ]; then
  echo "vault-boot: first boot, initialising."
  vault operator init -key-shares=1 -key-threshold=1 > "$INIT_DIR/init.out"
  awk '/^Unseal Key 1:/      { print $4 }' "$INIT_DIR/init.out" > "$UNSEAL_FILE"
  awk '/^Initial Root Token:/{ print $4 }' "$INIT_DIR/init.out" > "$ROOT_FILE"
  rm -f "$INIT_DIR/init.out"
  chmod 600 "$UNSEAL_FILE" "$ROOT_FILE" 2>/dev/null || true
fi

if [ ! -s "$UNSEAL_FILE" ] || [ ! -s "$ROOT_FILE" ]; then
  echo "vault-boot: Vault is initialised but $INIT_DIR has no keys. The data volume and" >&2
  echo "vault-boot: the init volume have come apart; this cannot be recovered here." >&2
  kill -TERM "$SERVER_PID" 2>/dev/null || true
  exit 1
fi

if [ "$(status_field Sealed)" = "true" ]; then
  vault operator unseal "$(cat "$UNSEAL_FILE")" >/dev/null
  echo "vault-boot: unsealed."
fi

VAULT_TOKEN="$(cat "$ROOT_FILE")"
export VAULT_TOKEN

if ! vault secrets list 2>/dev/null | grep -q "^${MOUNT}/"; then
  vault secrets enable -path="$MOUNT" transit >/dev/null
  echo "vault-boot: enabled transit at ${MOUNT}/."
fi

# Never `write -f` unconditionally: that is a no-op on an existing key, but reading first
# makes the "we created a NEW key" case visible in the log instead of silent. A new KEK
# over existing rows is the loss event, not a routine start.
if ! vault read "$MOUNT/keys/$KEY" >/dev/null 2>&1; then
  vault write -f "$MOUNT/keys/$KEY" >/dev/null
  echo "vault-boot: CREATED A NEW KEK at ${MOUNT}/keys/${KEY}. Anything wrapped with a"
  echo "vault-boot: previous key is now undecryptable and must be reconnected."
fi

vault policy write op2-app - >/dev/null <<EOF
path "${MOUNT}/encrypt/${KEY}" { capabilities = ["update"] }
path "${MOUNT}/decrypt/${KEY}" { capabilities = ["update"] }
path "${MOUNT}/rewrap/${KEY}"  { capabilities = ["update"] }
path "auth/token/lookup-self"  { capabilities = ["read"] }
path "auth/token/renew-self"   { capabilities = ["update"] }
EOF

# The app's token is scoped to this one key, not root. Periodic so renew-self keeps it
# alive indefinitely, which is what VaultOptions.RenewBefore expects.
if ! vault token lookup "$APP_TOKEN" >/dev/null 2>&1; then
  vault token create -id="$APP_TOKEN" -policy=op2-app -orphan -period=768h >/dev/null
  echo "vault-boot: issued the application token."
fi

unset VAULT_TOKEN
echo "vault-boot: ready - ${MOUNT}/keys/${KEY} unsealed and reachable."

wait "$SERVER_PID"
