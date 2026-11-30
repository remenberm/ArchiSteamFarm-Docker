# ASF fork — change inventory & upstream-sync playbook

> 用途：记录本次对 `JustArchiNET/ArchiSteamFarm` 的全部改动，以及将来把上游更新合并进
> `remenberm/ArchiSteamFarm-Docker` 时的操作步骤、冲突点和验证流程。
> 会话内随时可直接按本文执行；改完请回来更新本文件。

- 上游基线：`JustArchiNET/ArchiSteamFarm` @ `e6e550e`（"Update ASF-ui digest to 846e071"，版本 7.0.0.12，`net11.0`）
- 本 fork 仓库：`remenberm/ArchiSteamFarm-Docker`（public，`main`）
- 本地工作副本：`/workspace/asf-s3`（另有只用于 diff 的干净上游：`/tmp/asf-src`）
- 镜像：`ghcr.io/remenberm/archisteamfarm-docker:latest` / `:s3` / `:sha-<short>` / `:vX.Y.Z`（linux/amd64 + linux/arm64）
- 凭据：`/workspace/.github-finegrained-pat`（fine-grained，`remenberm`；有 Contents/Admin/Workflows，**无 Packages**）

---

## 1. 改动总览

### 1.1 新增文件（fork 独有）

| 文件 | 作用 | 规模 |
| --- | --- | --- |
| `ArchiSteamFarm/Storage/S3ConfigStorage.cs` | `config/` ↔ S3 双向同步：启动拉取、FileSystemWatcher 推送、周期对账、关机冲刷 | ~776 行 |
| `ArchiSteamFarm/Storage/EnvironmentConfig.cs` | 纯环境变量配置层：全局/单 bot 覆盖、env 产物落盘、secret 判定 | ~397 行 |
| `Dockerfile.s3` | 三阶段镜像（node 编 ASF-ui → dotnet publish → aspnet runtime，非 root，PORT 感知） | ~135 行 |
| `docker/entrypoint.sh` | headless、`--no-restart`、`0.0.0.0:${PORT:-1242}` 自动绑定 | ~41 行 |
| `.github/workflows/docker-publish-s3.yml` | 多架构构建 + 推 GHCR + 起容器 smoke test | ~141 行 |
| `S3-STORAGE.md` | 完整变量表、同步语义、示例（含 Render 一节）、排错 | ~270 行 |
| `docker-compose.example.yml` | Compose 示例 | ~70 行 |
| `render.yaml` | Render Blueprint（image web service + 全部变量，secret 用 `sync: false`） | ~45 行 |
| `README.md` | 整份重写（fork 定位、环境变量、同步机制、部署、构建、安全说明、中文速览） | ~244 行 |

### 1.2 修改的上游文件（非常小、都是「插点」）

| 文件 | 改动 | 锚点（合并冲突时按这里找） |
| --- | --- | --- |
| `ArchiSteamFarm/Program.cs` | ① `InitCore` 在「配置文件目录存在性检查」之前插入 `InitConfigStorage()` 调用；② 新增私有方法 `InitConfigStorage`（建目录 → `EnvironmentConfig.MaterializeAsync` → `S3ConfigStorage.InitializeAsync`）；③ `InitGlobalConfigAndLanguage` 取 `EnvironmentConfig.GetGlobalConfigOverrides()` 并在「文件存在 **或** 有 env 覆盖」时调用 `GlobalConfig.Load(file, overrides, ct)`；④ `InitShutdownSequence` 在 `OS.UnregisterProcess()` 之前插入 `await S3ConfigStorage.FlushAsync()`；⑤ 顶部 `using System.Text.Json.Nodes;` | `Program.cs:324`（调用）、`:341`（方法）、`:372`（overrides）、`:525`（flush） |
| `ArchiSteamFarm/Storage/GlobalConfig.cs` | ① `Load(string filePath, JsonNode? overrides = null, CancellationToken ct = default)`（新增中间参数）；② 文件不存在但有 overrides 时用 `"{}"` 兜底；③ 有 overrides 时合并 JSON；④ 迁移写盘条件加 `!exists \|\| overrides != null`（env 值不落盘）；⑤ `ShouldSerializeIPCPassword` / `ShouldSerializeIPCPasswordFormat` 追加 `!EnvironmentConfig.IsIPCPasswordProvidedByEnvironment()` | `GlobalConfig.cs` 的 `Load`、两个 `ShouldSerialize*` |
| `ArchiSteamFarm/Core/ASF.cs` | 配置热重载（监听到 `ASF.json` 变化）调用同样的 `GlobalConfig.Load(file, EnvironmentConfig.GetGlobalConfigOverrides(), ct)` | `ASF.cs:395` |
| `ArchiSteamFarm/Steam/Storage/BotConfig.cs` | ① `Load` 里取 `EnvironmentConfig.GetBotConfigOverrides(botName)` 并合并 JSON；② `Write` 里按文件名标记 `EnvironmentSourcedSteamPassword`；③ 有 overrides 时跳过迁移写盘；④ `ShouldSerializeSteamPassword` / `ShouldSerializePasswordFormat` 追加 `!EnvironmentSourcedSteamPassword`；⑤ 新增 `internal bool EnvironmentSourcedSteamPassword`；⑥ 补 `using ArchiSteamFarm.Storage;`、`using System.Text.Json.Nodes;` | `BotConfig.cs` 的 `Load`/`Write`/`ShouldSerialize*` |
| `ArchiSteamFarm/Core/Utilities.cs` | `public static class Utilities` 上加 `[SuppressMessage("Naming","CA1724", …)]`——引入 AWSSDK 后 analyzer 会把它和新依赖图里的 `ThirdParty.BouncyCastle.Asn1.Utilities` 冲突判为错误（Release 是 warnings-as-errors） | `Utilities.cs:48` |
| `Directory.Packages.props` | 新增 `<PackageVersion Include="AWSSDK.S3" Version="3.7.511.8" />` | 第 4 行 |
| `ArchiSteamFarm/ArchiSteamFarm.csproj` | 新增 `<PackageReference Include="AWSSDK.S3" />` | 第 9 行 |
| `.gitmodules` | 只保留 `ASF-ui`（删掉 `wiki`），submodule 固定在 `846e071f8322a71bf595b3ac68a3837830ce6251`（与上游 digest 一致） | — |
| `.github/workflows/ci.yml` | 矩阵收成 `os: [ubuntu-latest]`（macOS runner 在这套环境里不稳定，且只为 fork 自检） | 第 15–22 行 |
| `AGENTS.md` | 增加「Stateless Deployments (S3 configuration storage)」一节，记录 fork 不变量 | 文末 |

### 1.3 删除的上游文件

被删的上游 workflow（都需要 DockerHub / Crowdin / 签名密钥，在本 fork 里必然红）：
`docker-publish-main.yml`、`docker-publish-stable.yml`、`docker-publish-released.yml`、`docker-publish-latest.yml`、
`docker-ci.yml`、`crowdin-ci.yml`、`translations.yml`、`publish.yml`、`lock-threads.yml`。
上游的 `Dockerfile` / `Dockerfile.Service` / `run.sh` / `cc.sh` / 全部 C# 项目结构保持原样。

---

## 2. 行为变更（合并上游时最容易被破坏的语义）

1. **配置目录自动创建**：`Program.InitCore` 现在会在检查前 `Directory.CreateDirectory(config)`，所以「配置目录不存在就报错退出」这条上游行为被放宽（无盘场景必需）。
2. **`GlobalConfig.Load` 签名变了**（新增第 2 个参数）。上游若新增调用点，编译会直接报错——按 `.ConfigureAwait` 前的实参顺序补 `null` 或 `EnvironmentConfig.GetGlobalConfigOverrides()`。
3. **env 提供的值永不落盘**：`overrides != null` 时跳过 config 迁移写盘；IPC 密码、bot 密码在序列化时被抑制。上游若新增敏感字段（例如新的 token/password 属性），要按同样手法加 `ShouldSerialize*` 守卫。
4. **同步范围 = 整个 `config/` 目录**（含 `.db`、`.maFile`、`IPC.config`、子目录）。忽略清单：`ASF.crash`、`*.tmp`、`*.s3tmp`、`*.lock`、`.gitkeep`、`logs/`、零字节文件、以及由 `ASF_BOTS_JSON` / `ASF_IPC_CONFIG_JSON` 生成的 env-managed 文件。
5. **冲突判定**：先看内存状态（size+mtime+ETag），再比 mtime（2s 容差）；已知文件「本地消失」不触发回灌（原子写窗口），除非 `ASF_S3_MIRROR_DELETES=true`。
6. **关机冲刷是 push-only**（不列桶、不下载），45s 上限；`SIGTERM` 从收到到退出实测 ~1s（无 bot 时）。
7. **镜像行为**：`ASF_PATH=/app`、uid 1000、无 `VOLUME`、headless 默认、`--no-restart`、监听 `0.0.0.0:${PORT:-1242}`、healthcheck 用 `bash /dev/tcp`（镜像里没有 curl）。
8. **前缀是「独占命名空间」**：`Prefix + "/"` 严格匹配，`render/asf-1` 与 `render/asf-2` 完全隔离；同前缀双实例会互相覆盖（无租约、无条件写）。

---

## 3. 合并上游更新的步骤（playbook）

```sh
cd /workspace/asf-s3
git remote add upstream https://github.com/JustArchiNET/ArchiSteamFarm.git   # 首次
git fetch upstream --tags
git log --oneline upstream/main -1        # 记下新基线
git merge upstream/main                   # 或 git rebase upstream/main
```

合并时按下面的清单处理冲突（基本都会命中）：

| 位置 | 期望处理 |
| --- | --- |
| `Program.cs` 的 `InitCore` | 把我们的 `InitConfigStorage` 调用放在上游新代码之后、`if (!Directory.Exists(SharedInfo.ConfigDirectory))` 之前；方法体整体保留 |
| `Program.cs` / `Core/ASF.cs` 的 `GlobalConfig.Load(...)` 调用 | 上游若批量改签名，保留我们的 `overrides` 参数位置（第 2 个） |
| `GlobalConfig.cs` | 保留 `Load` 的新签名、`"{}"` 兜底、迁移条件、两个 `ShouldSerialize*` 守卫；上游若加字段，评估是否需要 env 别名/守卫 |
| `BotConfig.cs` | 保留 `EnvironmentSourcedSteamPassword`、`Load`/`Write` 的 overrides 逻辑、迁移条件 |
| `.github/workflows/*` | 上游新增/修改的 workflow 一律**不要引入**（我们只要 `ci.yml` + `docker-publish-s3.yml`），冲突时取 `--ours` 后按需删文件 |
| `Directory.Packages.props` / `ArchiSteamFarm.csproj` | 保留 `AWSSDK.S3`（版本可随上游策略升，但注意 v4 改了 API：`PutObjectRequest.FilePath` 在 v4 被移除，升级需改代码） |
| `README.md` / `AGENTS.md` | 整份保留我们的版本 |
| `.gitmodules` | 只保留 `ASF-ui`；上游若 bump digest，同步更新 submodule 指针 |
| `Dockerfile` / `Dockerfile.Service` | 保持上游原样；我们的镜像只走 `Dockerfile.s3` |

合并后必须检查：

```sh
grep -rn "GlobalConfig.Load(" ArchiSteamFarm/ | grep -v "overrides"   # 有漏传 overrides 的调用点吗
grep -rn "ShouldSerializeIPCPassword\|ShouldSerializeSteamPassword" ArchiSteamFarm/
grep -rn "ASF_S3_\|ASF_GLOBAL_CONFIG_JSON\|ASF_BOT_" ArchiSteamFarm/Storage/ | head
```

---

## 4. 本地编译与验证环境（这套沙箱里已踩过的坑）

```sh
export DOTNET_ROOT=/workspace/.dotnet11 PATH=/workspace/.dotnet11:$PATH
export DOTNET_CLI_HOME=/workspace/.dotnethome HOME=/workspace NUGET_PACKAGES=/workspace/.nuget
export LD_LIBRARY_PATH=/workspace/icu/root/usr/lib/x86_64-linux-gnu   # 系统没有 libicu，已手动解包
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

dotnet build ArchiSteamFarm -c Release -p:UseAppHost=false -p:UseSharedCompilation=false
dotnet test  ArchiSteamFarm.Tests -c Release -p:UseAppHost=false -p:UseSharedCompilation=false \
            --filter "TestCategory!=Manual"
dotnet publish ArchiSteamFarm -c Release -o /workspace/asf-run \
       -p:ASFVariant=docker -p:UseAppHost=false -r linux-x64 --no-self-contained
```

- **必须 `-p:UseSharedCompilation=false`**（或先 `dotnet build-server shutdown`）：VBCSCompiler 会复用旧环境，导致
  ResxSourceGenerator 在缺少 ICU 的进程里生成坏代码（报 `CS0548` 一堆）。改过 `LD_LIBRARY_PATH` 尤其要这样做。
- ASF-ui 本地构建：`npm ci` 前 `unset NODE_ENV`（否则 devDependencies 被跳过，`webpack-cli` 缺失），然后 `npm run deploy`。
- 端到端自测（可选，成本低）：
  - 假 S3：`node /workspace/s3mock/server.js`（127.0.0.1:9000，path-style，支持 ListObjectsV2/PUT/GET/DELETE/aws-chunked 解码）
  - 独立校验：`node /workspace/s3mock/s3-ls.js <host> <region> <ak> <sk> <bucket> <prefix>` / `s3-rm.js`（SigV4，只删指定前缀）
  - 真 B2：`<BUCKET>` / `s3.us-west-004.backblazeb2.com` / `us-west-004`，**测试前缀一律 `s3test-*`；生产前缀 `gamerfarm/`（114 个对象）与 `gamerfarm2/`（94 个对象）绝对不能触碰**
- 真容器构建：InstaBox `agent-browser-go68`（Docker 29.8.2，`instabox exec --background` 跑 build，`instabox resume/suspend` 控制计费），命令见 `/workspace/INSTABOX.md`。

---

## 5. 发布流程

两条 workflow **都是手动触发**（`workflow_dispatch`），push 不会自动跑：

```sh
cd /workspace/asf-s3
git add -A && git commit -m "…"
# 推送（GitHub 偶发 TLS/401：加 HTTP/1.1 + 代理重试）
git config http.version HTTP/1.1
git push "https://x-access-token:$(cat /workspace/.github-finegrained-pat)@github.com/remenberm/ArchiSteamFarm-Docker.git" main

# 手动触发镜像构建（需要 PAT 带 Actions: write）
curl -X POST -H "Authorization: Bearer $(cat /workspace/.github-finegrained-pat)" \
     -H "Accept: application/vnd.github+json" \
     https://api.github.com/repos/remenberm/ArchiSteamFarm-Docker/actions/workflows/docker-publish-s3.yml/dispatches \
     -d '{"ref":"main"}'

# 手动触发 CI（编译 + 测试）
curl -X POST -H "Authorization: Bearer $(cat /workspace/.github-finegrained-pat)" \
     https://api.github.com/repos/remenberm/ArchiSteamFarm-Docker/actions/workflows/ci.yml/dispatches \
     -d '{"ref":"main"}'
```

镜像 workflow 做的事：多架构构建（amd64+arm64）→ 推
`ghcr.io/remenberm/archisteamfarm-docker:{latest,s3,sha-xxx}` → 再起容器 curl WebUI 验收。

注意点：
- push 只更新代码，**不会**自动出镜像；要出镜像必须手动 dispatch（或网页 Actions 页面点 Run workflow）。
- GHCR 包是 **public**，匿名可拉；删除/管理包需要 PAT 的 `Packages: Read and write`（当前**没有**，所以
  `pkgs/container/archisteamfarm` 旧包删不掉）。
- workflow 的 `concurrency: cancel-in-progress` 会取消上一轮未完成的构建，连续 dispatch 只有最后一轮落地。

---

## 6. 待办 / 已知边界

- 无跨实例租约：同一 `ASF_S3_PREFIX` 只能一个实例；需要双活得先实现 `.lease`（条件 PUT `If-None-Match: *` + 心跳 + 自动降级只读）。
- 旧包 `pkgs/container/archisteamfarm` 需要用户给 `Packages` 权限或网页手动删除。
- `ASF.crash` 不同步 = 跨重启不保留「上次是否异常退出」的判定（有意为之）。
- Render 零停机部署会有秒级双实例重叠（ASF.db 可能秒级回退），要严格就先停再起。
- 上游若把 `net11.0` 升到 `net12`、或把 trimming/self-contained 打开，Dockerfile.s3 的 publish 参数要跟着调（当前 `--no-self-contained`、无 trimming）。