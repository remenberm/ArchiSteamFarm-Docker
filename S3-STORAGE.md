# S3-backed, stateless ASF deployments

This fork adds two things on top of upstream ArchiSteamFarm:

1. **S3 configuration storage** – the whole `config` directory (global config, bot configs, bot databases, `.maFile`s, `IPC.config`, …) is downloaded from a bucket at startup and pushed back whenever it changes. ASF can therefore run on ephemeral storage: no volume, no PVC, no bind mount, nothing to lose when the container is replaced.
2. **Environment-only configuration** – global config, per-bot config and the IPC password can be provided through environment variables, which is what stateless platforms (Cloud Run, Fly.io, Kubernetes, plain `docker run`) expect for secrets.

Everything is opt-in: without `ASF_S3_BUCKET` the build behaves exactly like upstream ASF.

---

## How the synchronisation works

| Phase | Behaviour |
| --- | --- |
| Startup | The `config` directory is created, environment-provided files are materialised, then the bucket listing is fetched and every missing/older local file is downloaded. Files that only exist locally but not in the bucket are uploaded, so a first start with an existing config directory seeds the bucket. |
| Runtime | A `FileSystemWatcher` (recursive, debounced by 3 s) uploads changed files. A full reconciliation runs every `ASF_S3_SYNC_INTERVAL` seconds (default 60) to catch anything the watcher missed (e.g. files written through bind mounts or NFS). |
| Shutdown | The watcher is stopped and a final reconciliation pushes everything that is still pending. This includes the bots' `.db` files, which ASF saves when bots are stopped cleanly. |

Conflict resolution is timestamp-based with a 2 second tolerance:

* local file newer than the bucket object → upload,
* bucket object newer than the local file → download,
* both within the tolerance window → treated as already synchronised.

Objects are stored under `PREFIX/relative/path`, so a bucket layout looks like this:

```
asf/ASF.json
asf/ASF.db
asf/my_bot.json
asf/my_bot.db
asf/76561198000000000.maFile
asf/IPC.config
```

Notes:

* Only `config` is synchronised. `logs/`, `plugins/` and the binaries stay local (and disappear with the container, which is the point).
* Files produced from environment variables (`ASF_BOTS_JSON`, `ASF_IPC_CONFIG_JSON`) are **never** uploaded, so environment-provided secrets don't leak into the bucket.
* Zero-length files are never uploaded (they would only ever be half-written snapshots), and `.gitkeep`/temporary files are ignored as well.
* Use **one writer at a time**. Two replicas sharing the same prefix will overwrite each other's bot databases; if you need rollouts, stop the old instance first.

---

## Environment variables: S3 storage

| Variable | Default | Description |
| --- | --- | --- |
| `ASF_S3_BUCKET` | *(unset – S3 storage disabled)* | Bucket name. Setting it enables the feature. |
| `ASF_S3_PREFIX` | *(empty)* | Key prefix (a "folder") inside the bucket, e.g. `asf` or `prod/asf-1`. |
| `ASF_S3_REGION` | `us-east-1` | AWS region, or `auto` for Cloudflare R2. |
| `ASF_S3_ENDPOINT` | *(empty)* | Custom endpoint URL for S3-compatible services, e.g. `https://minio.local:9000`, `https://<account>.r2.cloudflarestorage.com`. |
| `ASF_S3_ACCESS_KEY` | *(empty)* | Access key ID. When empty the AWS default credential chain is used (IAM role, IRSA, `AWS_ACCESS_KEY_ID`, …). |
| `ASF_S3_SECRET_KEY` | *(empty)* | Secret access key. Required together with the access key. |
| `ASF_S3_SESSION_TOKEN` | *(empty)* | Session token, for temporary credentials. |
| `ASF_S3_FORCE_PATH_STYLE` | `true` when an endpoint is set, `false` otherwise | Path-style addressing (`endpoint/bucket/key`) required by MinIO and many self-hosted gateways. |
| `ASF_S3_SYNC_INTERVAL` | `60` | Seconds between full reconciliations (minimum 5). |
| `ASF_S3_READ_ONLY` | `false` | Download only, never upload. Useful for debugging or for read-only replicas. |
| `ASF_S3_MIRROR_DELETES` | `false` | When a previously synchronised file is removed locally, delete it from the bucket too. |
| `ASF_S3_SSE` | *(empty)* | Server side encryption method, e.g. `AES256` or `aws:kms`. |
| `ASF_S3_SSE_KMS_KEY_ID` | *(empty)* | KMS key for `aws:kms`. |
| `ASF_S3_STORAGE_CLASS` | *(empty)* | Storage class, e.g. `STANDARD_IA`. |

The bucket must already exist; ASF never creates buckets.

---

## Environment variables: configuration layer

Precedence for the global config: config file from the bucket → `ASF_GLOBAL_CONFIG_JSON` → the flat aliases below. The aliases win, because they are the most explicit statement of intent (and are how secrets are meant to be injected).

| Variable | Maps to `ASF.json` property |
| --- | --- |
| `ASF_GLOBAL_CONFIG_JSON` | Full JSON object merged (deep merge) into the loaded config, e.g. `{"IPC":true,"FarmingDelay":15}` |
| `ASF_IPC_PASSWORD` | `IPCPassword` (always plain text, i.e. `IPCPasswordFormat` is forced to `PlainText`) |
| `ASF_IPC` | `IPC` |
| `ASF_HEADLESS` | `Headless` |
| `ASF_DEBUG` | `Debug` |
| `ASF_AUTO_RESTART` | `AutoRestart` |
| `ASF_FILTER_BAD_BOTS` | `FilterBadBots` |
| `ASF_SHUTDOWN_IF_POSSIBLE` | `ShutdownIfPossible` |
| `ASF_STEAM_OWNER_ID` | `SteamOwnerID` |
| `ASF_CURRENT_CULTURE` | `CurrentCulture` |
| `ASF_COMMAND_PREFIX` | `CommandPrefix` |
| `ASF_DEFAULT_BOT` | `DefaultBot` |
| `ASF_STEAM_MESSAGE_PREFIX` | `SteamMessagePrefix` |
| `ASF_WEB_PROXY` | `WebProxy` |
| `ASF_CONNECTION_TIMEOUT`, `ASF_FARMING_DELAY`, `ASF_IDLE_FARMING_PERIOD`, `ASF_INVENTORY_LIMITER_DELAY`, `ASF_LOGIN_LIMITER_DELAY`, `ASF_MAX_FARMING_TIME`, `ASF_MAX_TRADE_HOLD_DURATION`, `ASF_UPDATE_PERIOD`, `ASF_WEB_LIMITER_DELAY` | corresponding numeric properties |

Per-bot configuration:

| Variable | Description |
| --- | --- |
| `ASF_BOTS_JSON` | Object of `botName → bot config JSON`. Every entry is written to `config/<botName>.json` before ASF starts; those files are not uploaded back to the bucket. |
| `ASF_BOT_<NAME>_JSON` | JSON object merged into `config/<NAME>.json` at load time, without touching the file on disk. |
| `ASF_BOT_<NAME>_STEAM_PASSWORD` | Sets `SteamPassword` (and `PasswordFormat` to plain text) for that bot, without touching the file on disk. |

`<NAME>` is the bot config file name without the `.json` extension, upper-cased, with `-`, `.` and spaces replaced by `_`. For example bot `my_account` → `ASF_BOT_MY_ACCOUNT_STEAM_PASSWORD`.

Environment values are applied **in memory only**: they are never written back to the config files (and therefore never pushed to the bucket), and the automatic config-file migration is skipped while environment overrides are active. A side effect worth knowing: if you provide `ASF_IPC_PASSWORD` while the bucket holds a different (hashed) password, the environment value wins for authentication and the bucket copy stays untouched.

The `config` directory is created automatically at startup, so a completely empty container works on the first start.

IPC.listen configuration:

| Variable | Description |
| --- | --- |
| `ASF_IPC_CONFIG_JSON` | Content of `config/IPC.config` (Kestrel configuration). The container image defaults it to `{"Kestrel":{"Endpoints":{"Http":{"Url":"http://0.0.0.0:1242"}}}}` so the WebUI is reachable from outside; set it yourself to change the port, enable HTTPS or restrict the bind address. |

---

## Building the image

```sh
# Local build (ASF-ui is built from the submodule; the Dockerfile clones it if the submodule is missing)
git clone --recurse-submodules <this-fork>
docker build -f Dockerfile.s3 -t asf-s3 .

# Multi-arch, pushed to GHCR by GitHub Actions
# .github/workflows/docker-publish-s3.yml builds linux/amd64 + linux/arm64 on every push to main,
# on v* tags and on manual dispatch, then runs a smoke test against the WebUI endpoint.
```

The workflow publishes `ghcr.io/<owner>/<repo>:s3`, `:latest` (default branch), `:<tag>` and `:sha-<short>`.
For a package that should be pullable by others, set the package visibility to *public* in the repository's
*Packages* settings.

---

## Examples

### Docker, AWS S3 with an IAM role (recommended for AWS)

```sh
docker run -d --name asf \
  -p 1242:1242 \
  -e ASF_S3_BUCKET=my-asf-config \
  -e ASF_S3_PREFIX=asf \
  -e ASF_S3_REGION=eu-central-1 \
  -e ASF_IPC_PASSWORD='change-me' \
  -e ASF_GLOBAL_CONFIG_JSON='{"IPC":true,"Headless":true,"SteamOwnerID":76561198000000000}' \
  -e AWS_ACCESS_KEY_ID -e AWS_SECRET_ACCESS_KEY \
  ghcr.io/<owner>/<repo>:s3
```

The minimum IAM policy for a dedicated prefix:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Effect": "Allow",
      "Action": ["s3:ListBucket"],
      "Resource": "arn:aws:s3:::my-asf-config",
      "Condition": { "StringLike": { "s3:prefix": ["asf/*"] } }
    },
    {
      "Effect": "Allow",
      "Action": ["s3:GetObject", "s3:PutObject", "s3:DeleteObject"],
      "Resource": "arn:aws:s3:::my-asf-config/asf/*"
    }
  ]
}
```

### Docker Compose with MinIO / Cloudflare R2 / Backblaze B2

See [`docker-compose.example.yml`](docker-compose.example.yml). For R2 set
`ASF_S3_ENDPOINT=https://<account-id>.r2.cloudflarestorage.com`, `ASF_S3_REGION=auto` and
`ASF_S3_FORCE_PATH_STYLE=true`.

### Kubernetes (no PVC)

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: asf
spec:
  replicas: 1            # never scale up: one writer per bucket prefix
  selector:
    matchLabels: { app: asf }
  template:
    metadata:
      labels: { app: asf }
    spec:
      containers:
        - name: asf
          image: ghcr.io/<owner>/<repo>:s3
          ports:
            - containerPort: 1242
          envFrom:
            - secretRef: { name: asf-secrets }   # ASF_IPC_PASSWORD, ASF_S3_ACCESS_KEY, ...
          env:
            - name: ASF_S3_BUCKET
              value: my-asf-config
            - name: ASF_S3_PREFIX
              value: asf
```

Because all state lives in the bucket, the pod can be killed at any time; the only thing a hard kill can lose is
the last few seconds of bot database writes (which ASF also treats as non-critical).

---

## Render (and other PaaS that inject `PORT`)

Render assigns the listening port through the `PORT` environment variable, and the entrypoint honours it: when neither
`ASF_IPC_CONFIG_JSON` nor a `config/IPC.config` from the bucket is present, ASF binds `0.0.0.0:$PORT` (and `1242` when
`PORT` is unset, e.g. plain Docker). The image health check uses the same port. Render's disks are ephemeral, which is
exactly what this fork is built for.

Create a **Web Service → Deploy an existing image** with:

```
ghcr.io/remenberm/archisteamfarm-docker:latest
```

Health check path: `/`. Environment:

```ini
ASF_S3_BUCKET=git-gamerfarm-render
ASF_S3_PREFIX=render/asf
ASF_S3_ENDPOINT=https://s3.us-west-004.backblazeb2.com
ASF_S3_REGION=us-west-004
ASF_S3_ACCESS_KEY=<keyID>
ASF_S3_SECRET_KEY=<applicationKey>
ASF_S3_FORCE_PATH_STYLE=true
ASF_S3_SYNC_INTERVAL=60
ASF_IPC_PASSWORD=<strong-password>
ASF_GLOBAL_CONFIG_JSON={"IPC":true,"Headless":true,"SteamOwnerID":76561198000000000}
```

Notes for Render:

* Use a prefix that belongs to this deployment only (`render/asf`, `prod/render-asf`, …). Never point it at the
  prefix used by another running instance — one writer per prefix.
* Do **not** set `ASF_IPC_CONFIG_JSON` unless you want a fixed port; `PORT` is handled for you.
* Render restarts (deploys, spin-down of free instances, OOM kills) are harmless: the container has no state, everything
  is re-pulled from the bucket on boot.
* Free instances have 512 MB of RAM and spin down when idle; for a handful of bots a paid instance is the realistic
  choice. `ASF_GLOBAL_CONFIG_JSON` can carry `"OptimizationMode":1` (minimal memory) if needed.
* The same variable list works for Railway / Fly.io / Koyeb — they also inject `PORT`.

---

## Operational notes

* **Secrets**: `ASF_IPC_PASSWORD`, `ASF_S3_SECRET_KEY` and bot passwords are read from the environment only. They are never written to the bucket. Prefer platform secret stores (`envFrom.secretRef`, Cloud Run secrets, Docker secrets piped into variables) over plain `-e` on a shared host.
* **Encryption at rest**: enable bucket-side encryption (SSE-S3/SSE-KMS, or R2/B2 defaults) and bucket versioning; the bucket contains Steam credentials and bot databases.
* **Single writer**: two ASF instances on the same prefix will clobber each other. Use one prefix per account group if you really need parallelism.
* **Update channel**: the image is built with whatever ASF commit you built it from. Upstream's self-update mechanism is not used inside the image (`update` is not part of the container lifecycle); rebuild and redeploy to update.
* **Logs** are written to `/app/logs` inside the container. If you need them, use the platform's log driver, or mount a volume *just* for `/app/logs`.
* **`--no-restart`** is not required: the entrypoint execs `dotnet ArchiSteamFarm.dll` as PID 1, so `SIGTERM` reaches ASF and the shutdown flush completes before the container exits.

## Troubleshooting

| Symptom | Likely cause |
| --- | --- |
| `[S3 Config] Unable to read the configuration from the bucket` and ASF exits | Wrong bucket/region/credentials, missing `s3:ListBucket` permission, or the endpoint is unreachable from the container. Set `ASF_S3_FORCE_PATH_STYLE` correctly for MinIO-style gateways. |
| ASF starts but the bucket stays empty | `ASF_S3_READ_ONLY=true`, or the files came from `ASF_BOTS_JSON`/`ASF_IPC_CONFIG_JSON` (intentionally not uploaded). |
| WebUI not reachable from outside the container | `ASF_IPC` is false, or a `config/IPC.config` from the bucket binds `localhost` instead of `0.0.0.0`. Override it with `ASF_IPC_CONFIG_JSON`. |
| Config changes made through the IPC WebUI are lost on restart | The bucket sync is disabled (`ASF_S3_BUCKET` not set) or the final flush timed out — check the log for `Final synchronisation timed out`. |
| `Access Denied` on `ListObjectsV2` only | The IAM policy needs `s3:ListBucket` on the bucket itself and `s3:GetObject`/`s3:PutObject` on `bucket/prefix/*`. |