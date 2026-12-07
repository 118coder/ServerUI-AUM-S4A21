# 分级更新架构（2.16 → 2.17 → 最新）

> 适用：启动器（AUM 管理器）自身升级 + 服务端/GM 工具预编译包。
> 目标：旧版能确定性升级、各版本互不冲突、客户端不再携带任何 API 令牌、CI 全自动。

---

## 1. 为什么需要分级

| 版本 | 更新器能力 | 能做什么 |
|---|---|---|
| ≤ 2.16 | 旧：读 `AUM-version.txt` → 下载 `main.zip` → 本地 `dotnet publish ServerUI.csproj` | 只认识**源码编译**，不认识新架构 Release 资产 |
| 2.17 | 过渡桥：旧 UI + `ReleaseBootstrap` | 能读 `latest.json`、下载发行包、校验并替换 |
| 2.18–2.20 | 新 UI，但尚无 release 通道（历史版本，未发布） | —— |
| 2.21–2.23 | 新 UI + 现有 release 通道 | 只认「每个 tag 内的 `AUM-version.txt` == tag」 |
| ≥ 2.24 | 新 UI + 无 API/无令牌通道 | 走 `releases/latest/download/latest.json` |

因此升级链固定为：

```
2.16  --(main 源码编译)-->  2.17  --(发行包直替)-->  最新版（≥2.24）
2.21~2.23  --(发行包直替)-->  最新版（≥2.24）
≥2.24  --(发行包直替)-->  未来版本
```

2.16 永远只能到 2.17：`main` 上的 `AUM-version.txt` 固定为 **2.17**，旧工程的
`<Version>` 也固定为 **2.17**，所以它编译出来的产物必然是过渡版。

---

## 2. 版本号真值（三个文件，各管一段）

| 文件/字段 | 值 | 谁读它 | 作用 |
|---|---|---|---|
| `AUM-version.txt`（main） | **2.17**（固定） | 旧版 ≤2.16 的 `SelfUpdateService` | 旧版能看到的「最新版本」= 过渡版 |
| `ServerUI.Web/ServerUI.Web.csproj` 的 `<Version>` | 当前版本（如 2.24） | CI / `make-release.ps1` | 发布版本唯一真值 |
| `latest.json` 的 `version` | 当前版本 | 新版客户端 / 过渡桥 | 目标版本；必须等于 tag |

发布瞬间的「版本号舞蹈」（由 `auto-release.yml` 自动执行）：

1. 把 `AUM-version.txt` 改成真实版本 `v`，提交并打 tag `v`。
2. 推送 `main` 与 tag。tag 快照里 `AUM-version.txt == v`，2.21–2.23 客户端的一致性校验才能过。
3. 立刻在 `main` 上把 `AUM-version.txt` 改回 `2.17` 并推送。

2.16 用户只在第 2–3 步之间可能看到真实版本号；即使看到，它编译的仍是 2.17 源码，
结果不变，不会「跳过」过渡版。

---

## 3. 清单协议（保持 schema=1，向后兼容）

2.24 的 `latest.json`：

```json
{
  "schema": 1,
  "version": "2.24",
  "tag": "v2.24",
  "channel": "stable",
  "minSupportedVersion": "2.17",
  "legacyBridge": { "version": "2.17", "kind": "source-compile" },
  "notesUrl": "https://github.com/.../releases/tag/v2.24",
  "assets": [
    { "kind": "fd", "name": "ServerUI-fd.zip", "sha256": "...", "size": 923953, "inner": "ServerUI-有依赖版.exe" },
    { "kind": "sc", "name": "ServerUI-sc.zip", "sha256": "...", "size": 64861171, "inner": "ServerUI-无依赖版.exe" }
  ]
}
```

- **schema 仍为 1**：2.21–2.23 客户端只接受 1，升 schema 会让它们全部拒绝更新。
- `tag` / `legacyBridge` 是新增可选字段，旧客户端按「未知字段忽略」处理。
- `minSupportedVersion = 2.17`：低于它的客户端会收到「先升级到过渡版 2.17」的明确提示。
- 不再依赖「每个 tag 的 `AUM-version.txt`」做可信校验；改为：
  - 清单 `version` 必须等于候选版本；
  - 资产 `sha256` + `size` 逐字节校验；
  - 下载后校验 PE（x64）与 FileVersion（Major.Minor == 清单版本）；
  - 替换前跑新版 `--healthcheck`。

---

## 4. 过渡版 2.17 的行为

代码：`ServerUI/Services/ReleaseBootstrap.cs`（同时编译进 net10 与 net48 兼容版）。

【更新AUM】流程：

1. `GET https://github.com/118coder/ServerUI-AUM-S4A21/releases/latest/download/latest.json`
   —— 固定短链，零 API、零令牌。
2. 若 `version > 2.17`：弹窗确认 → 选包（有 .NET 10 桌面运行时用 fd，否则 sc）
   → 下载 → sha256/size 校验 → 解压 → PE/版本校验 → 暂存 `*.new`
   → `*.new --healthcheck` → 备份 `*.bak-2.17-<时间戳>` → `File.Replace` → 启动新版。
3. 失败才回落到旧的「源码编译」（需要 SDK），且不会把版本推到 2.17 以上。

验收命令（只读、不下载、不替换）：

```powershell
AUM管理组件\ServerUI-兼容模式.exe --bridgecheck   # 或任意 2.17 产物
# 输出 ServerUI-bridgecheck.json：{"ok":true,"found":true,"latest":"2.24",...}
```

---

## 5. 服务端 / GM 工具：预编译发行包

旧通道：`ps1核心/update.ps1` 用 GitGud/Gitee 的私有 API 令牌拉增量源码，再本地编译。
2.24 起客户端改为：

1. `GET .../releases/download/server-latest/server-latest.json`（固定 tag，零令牌）。
2. 比对本地标记 `ServerS4A21-AUM\dist\win-x64\.aum-server-version` 里的 commit。
3. 有新提交 → 下载 `ServerS4A21-server-win-x64.zip` / `...-gmtool-...zip` → sha256 校验
   → 解压到 staging（**跳过 `Data/`、`Pvf/`、`*.db`、`*.pvf`、`*.cra`**）→ 覆盖 `dist/win-x64`
   与 `dfogmtool/publish` → 写标记。
4. 失败时：2.24+ 默认**不回落**带令牌的 ps1；确实需要时显式设置
   `AUM_LEGACY_SERVER_UPDATE=1`。`update.ps1` 本身也加了同一开关，默认直接退出并提示。

服务端清单 `server-latest.json`：

```json
{
  "schema": 1,
  "channel": "stable",
  "version": "2026.12.07-ab12cd34",
  "commit": "ab12cd34",
  "builtAt": "2026-12-07T06:30:00Z",
  "assets": [
    { "kind": "server", "name": "ServerS4A21-server-win-x64.zip", "sha256": "...", "size": 123, "inner": "DfoServer.exe" },
    { "kind": "gmtool", "name": "ServerS4A21-gmtool-win-x64.zip", "sha256": "...", "size": 45, "inner": "DfoGmTool.exe" }
  ]
}
```

---

## 6. CI 配置

### 6.1 AUM 自动发版（`auto-release.yml`）

- 每 6 小时检查 `ServerUI.Web/` 是否有提交；有则补丁号 +1、改版本文件、打 tag、
  推送并触发 `release.yml` 构建上传，随后把 `main` 的 `AUM-version.txt` 恢复成 2.17。
- 只用 `GITHUB_TOKEN`（`permissions: contents: write`），不需要任何个人 PAT。

### 6.2 服务端/GM 预编译（`server-release.yml`）

一次性在仓库 Settings 配置：

| 类型 | 名称 | 值 |
|---|---|---|
| Variables | `UPSTREAM_CLONE_URL` | 主源克隆地址（**不含令牌**），如 `https://gitgud.io/rewio/ServerS4A21.git` |
| Variables | `GMTOOL_CLONE_URL` | GM 工具克隆地址（可选），如 `https://gitgud.io/rewio/S4A21GmTool.git` |
| Secrets | `UPSTREAM_READ_TOKEN` | 对上述仓库有只读权限的令牌（GitLab 用 `oauth2:`，GitHub 用 `x-access-token:`，工作流按域名自动选） |

之后每 6 小时：克隆上游（令牌只在 runner 内）→ 比对 commit → `dotnet publish`
→ 只打包二进制（排除 Data/Pvf/DB）→ 写清单 → 覆盖上传到固定 tag `server-latest`
（prerelease，不干扰 AUM 的 `releases/latest`）。

令牌不会进入任何构建产物、Release 资产或客户端；客户端只按公开 URL + sha256 下载。

### 6.3 安全提醒

旧版本的令牌（GitGud / Gitee / GitHub 镜像）曾以双重 base64 写在
`SelfUpdateService` / `UpdateService` / `update.ps1` 中，并已进入 git 历史。
本次已从当前源码移除并停用旧通道，但**必须在各平台把旧令牌吊销/轮换**，
否则历史提交里的字符串仍然有效。

---

## 7. 兼容矩阵与验收

| 场景 | 期望 | 验收方式 |
|---|---|---|
| 2.16 → 更新 | 编译出 2.17（旧 UI），revision 不变 | 旧版实机点【更新AUM】 |
| 2.17 → 更新 | 下载 2.24 发行包、自检、替换、重启 | `--bridgecheck` + 实机替换 |
| 2.23 → 更新 | 现有通道直接升 2.24 | 2.23 实机点【更新AUM】 |
| 2.24 → 更新 | `latest.json` 直链，无 API | `--updatetest` 断言 + 抓包确认无 `api.github.com` |
| 服务端更新 | 下载 server-latest 包，Data/Pvf 不动 | 沙箱 `ServerPackage` + 实机 |
| 令牌 | 源码/产物/流量中均无令牌 | `grep -ri token` + 抓包 |