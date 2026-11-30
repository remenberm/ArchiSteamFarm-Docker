# ArchiSteamFarm-Docker

[![ASF-S3 Docker image](https://img.shields.io/github/actions/workflow/status/remenberm/ArchiSteamFarm-Docker/docker-publish-s3.yml?branch=main&label=Docker&logo=docker)](https://github.com/remenberm/ArchiSteamFarm-Docker/actions/workflows/docker-publish-s3.yml)
[![ASF-ci](https://img.shields.io/github/actions/workflow/status/remenberm/ArchiSteamFarm-Docker/ci.yml?branch=main&label=Build&logo=github)](https://github.com/remenberm/ArchiSteamFarm-Docker/actions/workflows/ci.yml)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE.txt)
[![Image](https://img.shields.io/badge/ghcr.io-archisteamfarm--docker-2496ed?logo=docker)](https://github.com/remenberm/ArchiSteamFarm-Docker/pkgs/container/archisteamfarm-docker)

A stateless fork of **[ArchiSteamFarm](https://github.com/JustArchiNET/ArchiSteamFarm)**: the whole `config` directory
lives in an S3 (or S3-compatible) bucket, everything can be configured through environment variables, and the result is
shipped as a container image — ASF-ui included — that runs on ephemeral platforms such as Render, Fly.io, Railway, Koyeb
or plain `docker run` with no volume at all.

Upstream ASF expects a writable, persistent `config/` directory and JSON files on disk. This fork removes that
requirement:

| | Upstream ASF | This fork |
| --- | --- | --- |
| Configuration storage | local `config/` directory | two-way sync with an S3 bucket (`ASF_S3_*`) |
| Configuration source | JSON files | JSON files **or** environment variables (`ASF_*`) |
| Persistent volume | required | not used — the container keeps no state |
| Image | `justarchi/archisteamfarm` | `Dockerfile.s3`: ASF-ui bundled, non-root, `PORT`-aware |
| Publishing | Docker Hub (upstream CI) | GitHub Actions → GHCR, multi-arch + container smoke test |

Full environment variable reference, sync semantics and troubleshooting: **[S3-STORAGE.md](S3-STORAGE.md)**.

---

## Quick start

```sh
docker run -d --name asf --restart unless-stopped -p 1242:1242 \
  -e ASF_S3_BUCKET=my-asf-config \
  -e ASF_S3_PREFIX=prod/asf \
  -e ASF_S3_REGION=eu-central-1 \
  -e ASF_S3_ACCESS_KEY=... -e ASF_S3_SECRET_KEY=... \
  -e ASF_IPC_PASSWORD='a-strong-password' \
  ghcr.io/remenberm/archisteamfarm-docker:latest
```

Open `http://<host>:1242/` and log in with `ASF_IPC_PASSWORD`. The bucket must exist beforehand; ASF seeds it on the
first start and restores everything on every restart.

S3-compatible services need two more variables: `ASF_S3_ENDPOINT` (e.g. `https://s3.us-west-004.backblazeb2.com`,
`https://minio.local:9000`, `https://<account>.r2.cloudflarestorage.com`) and `ASF_S3_FORCE_PATH_STYLE=true`
(already the default once an endpoint is set).

## 中文速览

```sh
docker run -d --name asf -p 1242:1242 --restart unless-stopped \
  -e ASF_S3_BUCKET=git-gamerfarm-render \
  -e ASF_S3_PREFIX=prod/asf \
  -e ASF_S3_ENDPOINT=https://s3.us-west-004.backblazeb2.com \
  -e ASF_S3_REGION=us-west-004 \
  -e ASF_S3_ACCESS_KEY=<keyID> -e ASF_S3_SECRET_KEY=<applicationKey> \
  -e ASF_S3_FORCE_PATH_STYLE=true \
  -e ASF_IPC_PASSWORD='<强密码>' \
  ghcr.io/remenberm/archisteamfarm-docker:latest
```

- 配置（`ASF.json`、`ASF.db`、每个 bot 的 `.json`/`.db`、`.maFile`、`IPC.config`）全部存在桶里，容器无盘，删了重建即自动恢复。
- `ASF_S3_PREFIX` 必须是这套部署独享的前缀：**同一个前缀同一时刻只能有一个实例在写**，否则会互相覆盖 bot 数据库。
- Render / Railway / Fly 会注入 `PORT`，镜像已适配：**不要自己设 `PORT`，也不要设 `ASF_IPC_CONFIG_JSON`**。
- `ASF_GLOBAL_CONFIG_JSON` 可以完全不填（`IPC` 默认就是开）；`SteamOwnerID` 只影响「Steam 聊天里发指令」的 owner 权限，网页/API 用 `ASF_IPC_PASSWORD`，不需要它。
- 完整说明（含 Render 一节）：[S3-STORAGE.md](S3-STORAGE.md)。

---

## Environment variables

### Storage (`ASF_S3_*`)

| Variable | Default | Description |
| --- | --- | --- |
| `ASF_S3_BUCKET` | *(unset — storage disabled)* | Bucket name; enables the feature. |
| `ASF_S3_PREFIX` | *(empty)* | Key prefix ("folder") inside the bucket, e.g. `prod/asf-1`. |
| `ASF_S3_REGION` | `us-east-1` | AWS region, or `auto` for Cloudflare R2. |
| `ASF_S3_ENDPOINT` | *(empty)* | Custom endpoint for S3-compatible services. |
| `ASF_S3_ACCESS_KEY` | *(empty)* | Access key ID; when empty the AWS default credential chain is used (IAM role / IRSA / `AWS_*`). |
| `ASF_S3_SECRET_KEY` | *(empty)* | Secret key, required together with the access key. |
| `ASF_S3_SESSION_TOKEN` | *(empty)* | Session token for temporary credentials. |
| `ASF_S3_FORCE_PATH_STYLE` | `true` with a custom endpoint | Path-style addressing, required by MinIO and most gateways. |
| `ASF_S3_SYNC_INTERVAL` | `60` | Seconds between full reconciliations (minimum 5). |
| `ASF_S3_READ_ONLY` | `false` | Pull only, never push. |
| `ASF_S3_MIRROR_DELETES` | `false` | Propagate local deletions to the bucket. |
| `ASF_S3_SSE` / `ASF_S3_SSE_KMS_KEY_ID` | *(empty)* | Server-side encryption (`AES256`, `aws:kms` + key id). |
| `ASF_S3_STORAGE_CLASS` | *(empty)* | Storage class, e.g. `STANDARD_IA`. |

### Configuration layer

Applied **in memory only** — environment values are never written back to the config files, and therefore never pushed
to the bucket. Precedence: config file from the bucket → `ASF_GLOBAL_CONFIG_JSON` → the flat aliases below.

| Variable | Maps to `ASF.json` |
| --- | --- |
| `ASF_GLOBAL_CONFIG_JSON` | Full JSON object, deep-merged into the loaded global config |
| `ASF_IPC_PASSWORD` | `IPCPassword` (always plain text) — the password the WebUI/API asks for |
| `ASF_IPC` / `ASF_HEADLESS` / `ASF_DEBUG` | `IPC` / `Headless` / `Debug` |
| `ASF_AUTO_RESTART` / `ASF_SHUTDOWN_IF_POSSIBLE` / `ASF_FILTER_BAD_BOTS` | same-named properties |
| `ASF_STEAM_OWNER_ID` | `SteamOwnerID` — only grants "owner" rights for Steam chat commands, optional |
| `ASF_CURRENT_CULTURE` / `ASF_COMMAND_PREFIX` / `ASF_DEFAULT_BOT` / `ASF_STEAM_MESSAGE_PREFIX` / `ASF_WEB_PROXY` | same-named properties |
| `ASF_CONNECTION_TIMEOUT`, `ASF_FARMING_DELAY`, `ASF_IDLE_FARMING_PERIOD`, `ASF_INVENTORY_LIMITER_DELAY`, `ASF_LOGIN_LIMITER_DELAY`, `ASF_MAX_FARMING_TIME`, `ASF_MAX_TRADE_HOLD_DURATION`, `ASF_UPDATE_PERIOD`, `ASF_WEB_LIMITER_DELAY` | matching numeric properties |

Per-bot configuration:

| Variable | Description |
| --- | --- |
| `ASF_BOTS_JSON` | Object of `botName → bot config`; files are materialised before ASF starts and are never uploaded. |
| `ASF_BOT_<NAME>_JSON` | JSON merged into `config/<NAME>.json` at load time, without touching the file on disk. |
| `ASF_BOT_<NAME>_STEAM_PASSWORD` | Sets `SteamPassword` for that bot, on disk untouched. |

`<NAME>` is the bot config file name without `.json`, upper-cased, with `-`, `.` and spaces replaced by `_`
(bot `my_account` → `ASF_BOT_MY_ACCOUNT_STEAM_PASSWORD`).

IPC/WebUI binding:

| Variable | Description |
| --- | --- |
| `ASF_IPC_CONFIG_JSON` | Content of `config/IPC.config` (Kestrel). Leave it unset: the image binds `0.0.0.0:$PORT` (or `1242`) automatically. Set it only for HTTPS, a fixed port or a restricted bind address. |

### Image behaviour

* Runs as **uid 1000**, `ASF_PATH=/app`, no `VOLUME` — nothing to lose when the container is replaced.
* Listens on `0.0.0.0:${PORT:-1242}`; the health check is a plain TCP connect to the same port (no `curl` needed).
* Headless by default and started with `--no-restart`: restarts are the platform's job. `SIGTERM` performs ASF's clean
  shutdown, which flushes pending configuration to the bucket.
* Logs go to `/app/logs` inside the container (ephemeral). Use the platform log stream, or mount a volume *only* for
  that directory if you need the files.
* Bundled official plugins: `ItemsMatcher`, `MobileAuthenticator`, `SteamTokenDumper` (the last one stays disabled
  without an upstream build token, which is expected).

---

## How the synchronisation works

| Phase | Behaviour |
| --- | --- |
| Startup | The bucket listing is fetched, every missing/older local file is downloaded, local-only files are uploaded — so a first start with an existing `config/` seeds the bucket. |
| Runtime | `FileSystemWatcher` uploads changed files after a 3 s debounce; a full reconciliation runs every `ASF_S3_SYNC_INTERVAL` seconds to catch anything the watcher missed. |
| Shutdown | The watcher stops, pending local changes are pushed, then the client is disposed. |

* Conflict resolution uses the in-memory sync state (size + mtime + ETag) first, then mtime comparison with a 2 s
  tolerance.
* Never synchronised: `ASF.crash`, `*.tmp`, `*.lock`, `.gitkeep`, `logs/`, zero-length files, and anything produced from
  `ASF_BOTS_JSON` / `ASF_IPC_CONFIG_JSON`.
* Bucket layout mirrors the config directory: `PREFIX/ASF.json`, `PREFIX/ASF.db`, `PREFIX/<bot>.json`, ….

---

## Deployments

### Docker Compose

See [`docker-compose.example.yml`](docker-compose.example.yml).

### Render

[`render.yaml`](render.yaml) is a ready blueprint: image-based web service, health check on `/`, every variable set
except the three secrets (marked `sync: false`).

1. Render → **New → Blueprint** → pick this repository, or **New → Web Service → Deploy an existing image** with
   `ghcr.io/remenberm/archisteamfarm-docker:latest`.
2. Health check path `/`; fill `ASF_S3_ACCESS_KEY`, `ASF_S3_SECRET_KEY` and `ASF_IPC_PASSWORD` in the dashboard.
3. Do not set `PORT` (Render injects it) and do not set `ASF_IPC_CONFIG_JSON`.

The same variables work on Railway, Fly.io and Koyeb. Free instances sleep and restart freely — the container keeps no
state, so that is harmless.

### Kubernetes

```yaml
spec:
  replicas: 1                     # one writer per prefix, never scale up
  containers:
    - name: asf
      image: ghcr.io/remenberm/archisteamfarm-docker:latest
      ports: [{ containerPort: 1242 }]
      envFrom:
        - secretRef: { name: asf-secrets }
```

No PVC is required; keep the S3 keys and the IPC password in a `Secret`.

---

## Building and publishing

```sh
docker build -f Dockerfile.s3 -t asf-s3 .
```

ASF-ui comes from the `ASF-ui` submodule when it is checked out (`git clone --recurse-submodules …`); otherwise the
build fetches it from GitHub (`ASF_UI_REF`, default `main`).

Publishing is automated by [`.github/workflows/docker-publish-s3.yml`](.github/workflows/docker-publish-s3.yml):

* triggers on pushes to `main`, on `v*` tags and on manual dispatch;
* builds `linux/amd64` + `linux/arm64` and pushes to `ghcr.io/<owner>/<repository>` with the tags `latest` and `s3`
  (default branch), `sha-<short>` and the release tag;
* runs a follow-up job that builds the image again, starts it and waits until the WebUI answers on port 1242.

A fork gets its own image name automatically (`ghcr.io/<your-account>/<your-repo>`) and needs no secrets — the workflow
uses the built-in `GITHUB_TOKEN`.

Published image for this repository:

```
ghcr.io/remenberm/archisteamfarm-docker:latest      # also :s3, :sha-<short>, :vX.Y.Z
```

---

## Repository layout

| Path | Purpose |
| --- | --- |
| `ArchiSteamFarm/Storage/S3ConfigStorage.cs` | bucket ↔ `config/` synchronisation (pull, watch/push, reconcile, shutdown flush) |
| `ArchiSteamFarm/Storage/EnvironmentConfig.cs` | environment-only configuration layer (global/bot overrides, env-provided files) |
| `ArchiSteamFarm/Program.cs` | wires the storage bootstrap before config load, flushes on shutdown |
| `Dockerfile.s3`, `docker/entrypoint.sh` | the image: ASF-ui build, `dotnet publish`, non-root runtime, `PORT` handling |
| `S3-STORAGE.md` | full variable reference, behaviour, examples, troubleshooting |
| `render.yaml`, `docker-compose.example.yml` | ready-made deployment descriptions |
| `.github/workflows/docker-publish-s3.yml` | multi-arch GHCR build + container smoke test |
| `Dockerfile`, `Dockerfile.Service` | untouched upstream Dockerfiles |

---

## Security notes

* The bucket holds Steam credentials, bot databases and `.maFile`s: enable bucket-side encryption and versioning, and
  scope the key to `list` plus `get/put/delete` on `bucket/prefix/*` only.
* Secrets provided through environment variables (`ASF_IPC_PASSWORD`, `ASF_BOT_*_STEAM_PASSWORD`, S3 keys) are **not**
  written to the config files and never reach the bucket — but they do live in the platform environment, so prefer the
  platform secret store over a world-readable compose file.
* One writer per prefix. Two instances sharing a prefix will overwrite each other's bot databases.
* Updating ASF means rebuilding the image: self-update is not used inside the container.

---

## Credits and license

This is a fork of [JustArchiNET/ArchiSteamFarm](https://github.com/JustArchiNET/ArchiSteamFarm) (Apache-2.0) and bundles
the upstream [ASF-ui](https://github.com/JustArchiNET/ASF-ui) web interface. All credit for ASF itself goes to JustArchi
and the ASF contributors; this fork only adds the stateless storage/configuration layer and the container pipeline. Not
affiliated with JustArchiNET. Licensed under the Apache License 2.0 — see [LICENSE.txt](LICENSE.txt).