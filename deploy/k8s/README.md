# Deploying OutPost2 to the lab cluster

```sh
./deploy/k8s/apply.sh                       # build, push, apply, wait
./deploy/k8s/apply.sh --no-build            # config-only change; the image must already be pushed
./deploy/k8s/apply.sh --render-only out/    # validate + render into out/, touch nothing
./deploy/k8s/apply.sh --render-only out/ --tag <running tag> && kubectl diff -f out/
```

Every required `.env` variable is checked before anything is built or applied, every
manifest is rendered and checked for leftover `__PLACEHOLDER__`s before the first
`kubectl apply`, and `--no-build` refuses to run if the tag is not in the registry
(the Deployment is `Recreate`, so a bad tag means nothing serving). The pod template
carries a checksum of the generated secrets, so a changed `.env` rolls the pod.

## Why this exists

The compose stack kept the KEK in a Vault on the same workstation. On 2026-11-12 that
host rebooted, the dev-mode Vault came back empty, and all seven stored credentials
became permanently undecryptable. The compose Vault is persistent now, but it is still
one auto-unseal key sitting beside the data it unseals, with no backup.

The cluster runs an HA Vault with transit enabled, reachable from the cluster, and
backed up on a schedule. That is the difference this move buys.

The hybrid — compose app, cluster Vault — was built first and does not work: Docker
Desktop containers on the workstation have no route to the lab LAN at all, not even
to the host's own LAN address, while the internet and `host.docker.internal` both work.
In-cluster there is no such problem.

## What is where

| | |
|---|---|
| image | `$OP2_REGISTRY/outpost2-web:<git short sha>` |
| namespace | `outpost2` |
| database | Postgres 17 StatefulSet, `$OP2_STORAGE_CLASS` (NFS) RWO, 10Gi |
| object store | Garage, single node, buckets `op2-staging` and `op2-attachments` |
| KEK | `$OP2_K8S_VAULT_ADDR`, transit mount `op2-transit`, key `op2-kek` |
| LAN | `http://$OP2_LAN_HOST` |
| public | `https://$OP2_PUBLIC_HOST`, via the cluster's cloudflared |

Nothing secret is committed. `apply.sh` builds every secret from `.env` (gitignored) and
from the cluster's own Vault TLS secret (`$OP2_K8S_VAULT_TLS_SECRET`) — **this repo is public.**

## Moving the public hostname

Applying `40-ingress.yaml` does not move the public hostname by itself. Until the
tunnel route is repointed in the Cloudflare dashboard, that name still resolves to the
workstation's compose stack. Test on the LAN host first, then switch.

The hostname does not change in the move, so **no OAuth redirect URI changes** — no Entra
app edit, no Google portal round trip, no GitHub app edit.

## Known follow-ups

- **AppRole, not Kubernetes auth.** A k8s auth role would store no secret in the cluster
  at all and is strictly better. Creating one needs a Vault root token, which is escrowed
  off this machine, so the AppRole that already exists is used instead.
- **Postgres has no backup here.** The volume is on NFS, which is better than the
  workstation, but nothing dumps it on a schedule the way the cluster Vault is snapshotted.
- **Credentials must be re-consented after the move.** The KEK in the cluster is not the
  one the compose stack now holds, so anything encrypted against the local Vault does not
  travel. Reconnect once, on this side, and not before.
