# ArchiSteamFarm-Docker（S3 无状态版 ASF）

[![ASF-S3 Docker image](https://img.shields.io/github/actions/workflow/status/remenberm/ArchiSteamFarm-Docker/docker-publish-s3.yml?branch=main&label=Docker&logo=docker)](https://github.com/remenberm/ArchiSteamFarm-Docker/actions/workflows/docker-publish-s3.yml)
[![ASF-ci](https://img.shields.io/github/actions/workflow/status/remenberm/ArchiSteamFarm-Docker/ci.yml?branch=main&label=Build&logo=github)](https://github.com/remenberm/ArchiSteamFarm-Docker/actions/workflows/ci.yml)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE.txt)
[![Image](https://img.shields.io/badge/ghcr.io-archisteamfarm--docker-2496ed?logo=docker)](https://github.com/remenberm/ArchiSteamFarm-Docker/pkgs/container/archisteamfarm-docker)

本项目是 **[ArchiSteamFarm](https://github.com/JustArchiNET/ArchiSteamFarm) 的无状态分支**：把整个 `config` 目录
放到 S3（或任何 S3 兼容对象存储）里，配置可以全部用环境变量给定，并打包成一个自带 ASF-ui 的容器镜像——
**不需要任何持久卷，专为Render等无持久化磁盘的容器使用**，可以直接跑在 Render、Fly.io、Railway、Koyeb 或者裸的 `docker run` 上，容器删了重建，
状态自动从桶里恢复。

上游 ASF 需要一个可写、持久的 `config/` 目录和一叠 JSON 文件；本分支把这个前提去掉了：

| | 上游 ASF | 本分支 |
| --- | --- | --- |
| 配置存放 | 本地 `config/` 目录 | 与 S3 桶双向同步（`ASF_S3_*`） |
| 配置来源 | JSON 文件 | JSON 文件**或**环境变量（`ASF_*`） |
| 持久卷 | 必需 | 不使用，容器不留状态 |
| 镜像 | `justarchi/archisteamfarm` | `Dockerfile.s3`：内置 ASF-ui、非 root、识别 `PORT` |
| 发布 | Docker Hub（上游 CI） | GitHub Actions → GHCR，多架构 + 起容器自检 |

完整变量表、同步语义、排错手册见 **[S3-STORAGE.md](S3-STORAGE.md)**。

---

## 快速开始

```sh
docker run -d --name asf --restart unless-stopped -p 1242:1242 \
  -e ASF_S3_BUCKET=my-asf-config \
  -e ASF_S3_PREFIX=prod/asf \
  -e ASF_S3_REGION=eu-central-1 \
  -e ASF_S3_ACCESS_KEY=... -e ASF_S3_SECRET_KEY=... \
  -e ASF_IPC_PASSWORD='一个强密码' \
  ghcr.io/remenberm/archisteamfarm-docker:latest
```

浏览器打开 `http://<主机>:1242/`，用 `ASF_IPC_PASSWORD` 登录。**桶必须事先存在**；ASF 首次启动会把当前配置写入桶，
之后每次重启都从桶里恢复。

用 S3 兼容服务（B2 / R2 / MinIO）时再加两个变量：`ASF_S3_ENDPOINT`（例如
`https://s3.us-west-004.backblazeb2.com`、`https://minio.local:9000`、`https://<账号>.r2.cloudflarestorage.com`）
和 `ASF_S3_FORCE_PATH_STYLE=true`（设置 endpoint 后默认就是 true）。

### 用 Backblaze B2 的完整示例

```sh
docker run -d --name asf -p 1242:1242 --restart unless-stopped \
  -e ASF_S3_BUCKET=my-asf-config \
  -e ASF_S3_PREFIX=prod/asf-1 \
  -e ASF_S3_ENDPOINT=https://s3.us-west-004.backblazeb2.com \
  -e ASF_S3_REGION=us-west-004 \
  -e ASF_S3_ACCESS_KEY=<keyID> \
  -e ASF_S3_SECRET_KEY=<applicationKey> \
  -e ASF_S3_FORCE_PATH_STYLE=true \
  -e ASF_IPC_PASSWORD='一个强密码' \
  ghcr.io/remenberm/archisteamfarm-docker:latest
```

几条必须记住的规则：

- `ASF_S3_PREFIX` 是**这套部署独占的命名空间**，**同一个前缀同一时刻只能有一个实例在写**，否则两个实例会互相
  覆盖 `ASF.db` / `<bot>.db` / `.maFile`。要多开就按 bot 分组，每组一个前缀（`prod/asf-1`、`prod/asf-2`）。
- 两个实例的 **Steam 账号不能重叠**（会互相踢下线），同一个账号的 `.maFile` 只能由一个实例持有。
- `ASF_GLOBAL_CONFIG_JSON` 可以完全不填（`IPC` 默认就是开）；`SteamOwnerID` 只影响「从 Steam 聊天发指令」的
  owner 权限，网页和 API 用 `ASF_IPC_PASSWORD`，不需要它。

---

## 环境变量

### 存储（`ASF_S3_*`）

| 变量 | 默认值 | 说明 |
| --- | --- | --- |
| `ASF_S3_BUCKET` | *（不设置则关闭同步）* | 桶名，设置后启用 S3 存储 |
| `ASF_S3_PREFIX` | *（空）* | 桶内前缀（“目录”），如 `prod/asf-1` |
| `ASF_S3_REGION` | `us-east-1` | AWS 区域；Cloudflare R2 填 `auto` |
| `ASF_S3_ENDPOINT` | *（空）* | S3 兼容服务的自定义 Endpoint |
| `ASF_S3_ACCESS_KEY` | *（空）* | Access Key ID；留空则走 AWS 默认凭据链（IAM Role / IRSA / `AWS_*`） |
| `ASF_S3_SECRET_KEY` | *（空）* | Secret Key，和 Access Key 成对出现 |
| `ASF_S3_SESSION_TOKEN` | *（空）* | 临时凭据的 session token |
| `ASF_S3_FORCE_PATH_STYLE` | 设置 endpoint 时为 `true` | 路径式寻址（MinIO 和多数网关必需） |
| `ASF_S3_SYNC_INTERVAL` | `60` | 全量对账间隔（秒），最小 5 |
| `ASF_S3_READ_ONLY` | `false` | 只拉不推（只读副本） |
| `ASF_S3_MIRROR_DELETES` | `false` | 本地删除同步到桶 |
| `ASF_S3_SSE` / `ASF_S3_SSE_KMS_KEY_ID` | *（空）* | 服务端加密（`AES256` / `aws:kms` + key id） |
| `ASF_S3_STORAGE_CLASS` | *（空）* | 存储类型，如 `STANDARD_IA` |

### 配置层（**只存在于内存**）

环境变量提供的值**永远不会写回配置文件**，因此也永远不会被推到桶里。优先级：桶里的配置文件 →
`ASF_GLOBAL_CONFIG_JSON` → 下面的扁平别名。

| 变量 | 对应 `ASF.json` 字段 |
| --- | --- |
| `ASF_GLOBAL_CONFIG_JSON` | 完整 JSON 对象，深合并到已加载的全局配置 |
| `ASF_IPC_PASSWORD` | `IPCPassword`（始终按明文处理），WebUI / API 的登录密码 |
| `ASF_IPC` / `ASF_HEADLESS` / `ASF_DEBUG` | `IPC` / `Headless` / `Debug` |
| `ASF_AUTO_RESTART` / `ASF_SHUTDOWN_IF_POSSIBLE` / `ASF_FILTER_BAD_BOTS` | 同名字段 |
| `ASF_STEAM_OWNER_ID` | `SteamOwnerID`（可选，只影响 Steam 聊天指令的 owner 权限） |
| `ASF_CURRENT_CULTURE` / `ASF_COMMAND_PREFIX` / `ASF_DEFAULT_BOT` / `ASF_STEAM_MESSAGE_PREFIX` / `ASF_WEB_PROXY` | 同名字段 |
| `ASF_CONNECTION_TIMEOUT`、`ASF_FARMING_DELAY`、`ASF_IDLE_FARMING_PERIOD`、`ASF_INVENTORY_LIMITER_DELAY`、`ASF_LOGIN_LIMITER_DELAY`、`ASF_MAX_FARMING_TIME`、`ASF_MAX_TRADE_HOLD_DURATION`、`ASF_UPDATE_PERIOD`、`ASF_WEB_LIMITER_DELAY` | 对应的数值字段 |

单个 bot 的配置：

| 变量 | 说明 |
| --- | --- |
| `ASF_BOTS_JSON` | `botName → bot 配置` 的对象；启动前落盘成文件，且这些文件不会再被上传到桶 |
| `ASF_BOT_<NAME>_JSON` | 加载时合并进 `config/<NAME>.json`，不写盘 |
| `ASF_BOT_<NAME>_STEAM_PASSWORD` | 单独给该 bot 设置 `SteamPassword`，不写盘 |

`<NAME>` 是 bot 配置文件名去掉 `.json`、转大写、把 `-` `.` 空格 换成 `_` 的结果
（bot `my_account` → `ASF_BOT_MY_ACCOUNT_STEAM_PASSWORD`）。

IPC / WebUI 监听：

| 变量 | 说明 |
| --- | --- |
| `ASF_IPC_CONFIG_JSON` | `config/IPC.config` 的内容（Kestrel 配置）。**一般不用设置**：镜像会自动绑定 `0.0.0.0:$PORT`（没有 `PORT` 时为 `1242`）。仅在需要 HTTPS、固定端口或限制监听地址时使用 |

### 镜像行为

- 以 **uid 1000** 运行，`ASF_PATH=/app`，不使用 `VOLUME` —— 容器被替换时没有任何东西可丢。
- 监听 `0.0.0.0:${PORT:-1242}`；健康检查是对同一端口做 TCP 连接（镜像里没有 curl）。
- 默认 headless，并以 `--no-restart` 启动：重启交给平台。收到 `SIGTERM` 会走 ASF 的干净关停，并把待写入的配置
  冲刷到桶里。
- 日志写到容器内 `/app/logs`（随容器消失）。需要留存就用平台的日志流，或者**只**为这个目录挂卷。
- 内置官方插件：`ItemsMatcher`、`MobileAuthenticator`、`SteamTokenDumper`（最后一个没有上游 build token 时会
  自动禁用，属正常现象）。

---

## 同步是怎么工作的

| 阶段 | 行为 |
| --- | --- |
| 启动 | 拉取桶内列表，下载缺失/更旧的文件；只有本地存在而桶里没有的文件会被上传（所以带着现成 `config/` 首次启动会“种子化”桶） |
| 运行 | `FileSystemWatcher` 监听变更，3 秒防抖后上传；每 `ASF_S3_SYNC_INTERVAL` 秒做一次全量对账，兜住监听漏掉的情况 |
| 关机 | 停止监听、推送尚未上传的本地变更、释放客户端 |

- 冲突判定：先看内存中的同步状态（大小 + mtime + ETag），再比 mtime（2 秒容差）。
- **永不同步**：`ASF.crash`、`*.tmp`、`*.lock`、`.gitkeep`、`logs/`、零字节文件，以及由 `ASF_BOTS_JSON` /
  `ASF_IPC_CONFIG_JSON` 生成的文件。
- 桶内布局与 `config/` 一一对应：`PREFIX/ASF.json`、`PREFIX/ASF.db`、`PREFIX/<bot>.json` …
- 只同步 `config/`；`plugins/` 不同步（需要插件就把 DLL 打进自己的镜像）。

---

## 部署

### Docker Compose

见 [`docker-compose.example.yml`](docker-compose.example.yml)。

### Render

[`render.yaml`](render.yaml) 是一份现成的 Blueprint：镜像型 Web Service、健康检查 `/`、除三个 secret
（标了 `sync: false`）以外全部变量已写好。

1. Render → **New → Blueprint** 选本仓库，或 **New → Web Service → Deploy an existing image** 填
   `ghcr.io/remenberm/archisteamfarm-docker:latest`；
2. 健康检查路径 `/`；在面板里补 `ASF_S3_ACCESS_KEY`、`ASF_S3_SECRET_KEY`、`ASF_IPC_PASSWORD`；
3. **不要自己设 `PORT`**（Render 会注入），也**不要设** `ASF_IPC_CONFIG_JSON`。

部署时若报 `Port scan timeout reached, no open ports detected`，按下面顺序处理（**只改变量，不需要动仓库**）：

- 加 `PORT=1242`（Render 允许覆盖它注入的端口，镜像绑定 `0.0.0.0:1242`，扫描立刻命中）；或改用
  `ASF_IPC_CONFIG_JSON={"Kestrel":{"Endpoints":{"Http":{"Url":"http://0.0.0.0:10000"}}}}`（Render 默认端口 10000）。
- 加 `ASF_GLOBAL_CONFIG_JSON={"IPC":true,"Headless":true}`，防止桶里已有的 `ASF.json` 把 `IPC` 关掉。
- 重新部署一次：ASF 首次启动有 ~15 秒“欢迎/隐私”等待，之后 `ASF.db` 已在桶里，第二次启动会快很多。
- 仍是超时基本就是免费实例 CPU 被限（0.1 核）导致 .NET 冷启动 > 60 秒：换 Starter 计划，或加
  `DOTNET_gcServer=0`、`DOTNET_GCHeapHardLimit=0x10000000` 防止 512 MB 内存被 GC 吃满。

同一套变量也适用于 Railway / Fly.io / Koyeb。免费实例休眠、被重排、被 OOM 都无所谓——容器本来就没有状态。

### Kubernetes

```yaml
spec:
  replicas: 1                     # 一个前缀只能有一个写者，永远不要扩容
  containers:
    - name: asf
      image: ghcr.io/remenberm/archisteamfarm-docker:latest
      ports: [{ containerPort: 1242 }]
      envFrom:
        - secretRef: { name: asf-secrets }
```

不需要 PVC；把 S3 密钥和 IPC 密码放进 `Secret` 即可。

---

## 构建与发布

```sh
docker build -t asf-s3 .
```

仓库里有三个 Dockerfile，**根目录 `Dockerfile` 就是无状态 S3 版**（PaaS 的自动探测基本都只看根目录那一个）：

| 文件 | 用途 |
| --- | --- |
| `Dockerfile` | 无状态 S3 版（默认，根目录） |
| `Dockerfile.s3` | 同一构建流程的别名（仅头部注释不同），CI 显式用它构建 |
| `Dockerfile.upstream` | 上游原版（配置挂本地卷，无 S3 支持） |

ASF-ui 优先取 `ASF-ui` submodule（`git clone --recurse-submodules …`）；**submodule 没初始化时（多数 PaaS 平台
就是普通 `git clone`）构建会自动从 GitHub 拉取**（`ASF_UI_REF`，默认 `main`），因此构建过程不依赖
`.git/modules/ASF-ui`，可以直接在 orkestr / Render / Zeabur 这类只克隆仓库的平台上构建。

发布由 [`.github/workflows/docker-publish-s3.yml`](.github/workflows/docker-publish-s3.yml) 负责（**手动触发**）：

- **只有手动触发**（`workflow_dispatch`）：push 代码不会自动出镜像，需要在 Actions 页面点
  **Run workflow**，或调 `POST /repos/<owner>/<repo>/actions/workflows/docker-publish-s3.yml/dispatches`；
- 构建 `linux/amd64` + `linux/arm64`，推到 `ghcr.io/<owner>/<repo>`，标签为 `latest` / `s3`（默认分支）、
  `sha-<short>` 和 release tag；
- 之后还有一个 job：重新构建镜像、启动容器、等到 WebUI 在 1242 端口应答为止（冒烟测试）。

Fork 之后镜像名会自动变成 `ghcr.io/<你的账号>/<你的仓库>`，不需要任何 secret——workflow 用的是内置
`GITHUB_TOKEN`。

本仓库已发布的镜像：

```
ghcr.io/remenberm/archisteamfarm-docker:latest      # 同时有 :s3、:sha-<short>、:vX.Y.Z
```

---

## 目录结构

| 路径 | 作用 |
| --- | --- |
| `ArchiSteamFarm/Storage/S3ConfigStorage.cs` | 桶 ↔ `config/` 同步（启动拉取、变更推送、周期对账、关机冲刷） |
| `ArchiSteamFarm/Storage/EnvironmentConfig.cs` | 纯环境变量配置层（全局/bot 覆盖、env 生成文件、secret 判定） |
| `ArchiSteamFarm/Program.cs` | 在配置加载前接入存储初始化，关停时冲刷 |
| `Dockerfile`、`Dockerfile.s3`、`docker/entrypoint.sh` | 镜像构建：ASF-ui、`dotnet publish`、非 root 运行时、`PORT` 处理（根 `Dockerfile` 即无状态版） |
| `S3-STORAGE.md` | 完整变量表、行为说明、示例、排错 |
| `render.yaml`、`docker-compose.example.yml` | 现成的部署描述 |
| `.github/workflows/docker-publish-s3.yml` | 多架构 GHCR 构建 + 容器冒烟测试 |
| `Dockerfile.upstream`、`Dockerfile.Service` | 上游原版，未改动 |

---

## 安全建议

- 桶里放的是 Steam 凭据、bot 数据库和 `.maFile`：请开启存储端加密与版本控制，并把密钥权限限制在
  `list` + `bucket/prefix/*` 的 `get/put/delete`。
- 通过环境变量提供的密钥（`ASF_IPC_PASSWORD`、`ASF_BOT_*_STEAM_PASSWORD`、S3 key）**不会**写入配置文件、
  也永远不会进桶；但它们存在于平台环境里，请用平台的 Secret 管理，而不是明文写进 compose 文件。
- 一个前缀只能一个写者，两个实例共用前缀会互相覆盖 bot 数据库。
- 升级 ASF 只能重建镜像：容器内不使用自更新。

---

## 致谢与许可

本项目是 [JustArchiNET/ArchiSteamFarm](https://github.com/JustArchiNET/ArchiSteamFarm)（Apache-2.0）的分支，并内置
上游 [ASF-ui](https://github.com/JustArchiNET/ASF-ui) 网页界面。ASF 本身的全部功劳属于 JustArchi 与 ASF 贡献者；
本分支只增加了无状态存储/配置层和容器发布流水线，与 JustArchiNET 无隶属关系。遵循 Apache License 2.0，
详见 [LICENSE.txt](LICENSE.txt)。
