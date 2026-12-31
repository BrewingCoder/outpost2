// Persistent Vault for the single-host deployment.
//
// This replaced `vault server -dev`, which stored everything in memory. Dev mode cost us
// an outage on 2026-11-12: the host rebooted, the container came back empty, the
// op2-transit mount was gone, and because the KEK itself had only ever existed in RAM,
// every wrapped data key in Postgres became permanently undecryptable. All seven
// connections had to be re-consented. File storage is what makes a reboot a restart
// instead of a key loss.
//
// Single node, no HA, no TLS on the listener: nothing but the web container on the
// compose network ever reaches 8200, and it is not published off the host.

ui = false

storage "file" {
  path = "/vault/file/data"
}

listener "tcp" {
  address     = "0.0.0.0:8200"
  tls_disable = true
}

// The container no longer takes IPC_LOCK, so Vault cannot mlock its memory. On a
// single-tenant host with no swap pressure that is the accepted trade; without this
// Vault refuses to start at all.
disable_mlock = true

api_addr = "http://127.0.0.1:8200"
