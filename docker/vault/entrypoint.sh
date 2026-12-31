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

# PID 1 here is this script, not Vault, so `docker stop` / a pod's SIGTERM lands on us.
# It has to be forwarded AND waited for: exiting as soon as the signal arrives tears the
# container down while Vault is still flushing, and the kernel SIGKILLs it mid-shutdown.
# `wait` returns early whenever a trapped signal arrives, so one `wait` is not enough -
# loop until the child is really gone. The same path runs on any other exit, including
# a `set -e` failure during provisioning, so Vault is never left to be killed outright.
SERVER_PID=""
vault_rc=0
stop_vault() {
  [ -n "$SERVER_PID" ] || return 0
  kill -TERM "$SERVER_PID" 2>/dev/null || true
  vault_rc=0
  while kill -0 "$SERVER_PID" 2>/dev/null; do
    set +e
    wait "$SERVER_PID"
    vault_rc=$?
    set -e
  done
  SERVER_PID=""
  echo "vault-boot: Vault has exited (status ${vault_rc})."
}
# shellcheck disable=SC2329 # invoked by the trap below
on_signal() {
  trap '' INT TERM
  echo "vault-boot: signal received, stopping Vault."
  stop_vault
  exit "$vault_rc"
}
die() {
  echo "vault-boot: $*" >&2
  stop_vault
  exit 1
}
trap on_signal INT TERM
trap stop_vault EXIT

vault server -config="$CONFIG" &
SERVER_PID=$!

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
  die "Vault did not start listening within 60s."
fi

# `vault status` is non-zero while sealed, so it can never gate an `if` directly.
status_field() {
  set +e
  vault status 2>/dev/null | awk -v want="$1" '$1 == want { print $2 }'
  set -e
}

INIT_OUT="$INIT_DIR/init.out"

# Pulls one string out of `vault operator init -format=json`. The image has no jq, so the
# JSON is flattened to a single line and matched with sed; neither value can contain a
# double quote (base64 and a token).
init_field() {
  tr -d ' \t\r\n' < "$INIT_OUT" | sed -n "s/.*$1.*/\\1/p"
}

if [ "$(status_field Initialized)" != "true" ]; then
  echo "vault-boot: first boot, initialising."
  # init.out is the ONLY copy of the unseal key until both files below are proven good.
  # It is removed last, and never if anything before that failed: losing it with the key
  # files empty leaves an initialised Vault nobody can ever unseal.
  ( umask 077; vault operator init -key-shares=1 -key-threshold=1 -format=json > "$INIT_OUT" ) \
    || die "vault operator init failed; $INIT_OUT kept as written."
  ( umask 077
    init_field '"unseal_keys_b64":\["\([^"]*\)"' > "$UNSEAL_FILE.new"
    init_field '"root_token":"\([^"]*\)"'         > "$ROOT_FILE.new" )
  if [ ! -s "$UNSEAL_FILE.new" ] || [ ! -s "$ROOT_FILE.new" ]; then
    die "could not parse the unseal key and root token out of $INIT_OUT. It has been KEPT - it holds the only copy of the unseal key."
  fi
  mv -f "$UNSEAL_FILE.new" "$UNSEAL_FILE"
  mv -f "$ROOT_FILE.new" "$ROOT_FILE"
  if [ -s "$UNSEAL_FILE" ] && [ -s "$ROOT_FILE" ]; then
    rm -f "$INIT_OUT"
  else
    die "the key files did not survive being written. $INIT_OUT has been KEPT."
  fi
fi

if [ ! -s "$UNSEAL_FILE" ] || [ ! -s "$ROOT_FILE" ]; then
  if [ -s "$INIT_OUT" ]; then
    die "Vault is initialised but $INIT_DIR has no key files. $INIT_OUT is still there and holds the keys from the first boot; recover them from it by hand."
  fi
  die "Vault is initialised but $INIT_DIR has no keys. The data volume and the init volume have come apart; this cannot be recovered here."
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

# Only reached when Vault exits on its own; a signal goes through on_signal instead.
set +e
wait "$SERVER_PID"
rc=$?
set -e
SERVER_PID=""
echo "vault-boot: Vault exited by itself (status ${rc})." >&2
exit "$rc"
