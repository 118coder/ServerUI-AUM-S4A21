# 交接文档 · 分级更新方案（v2.24）

日期：2026-12-07
工作目录：`E:\Game\S4A21_CN\AUM管理组件`

## 一、本次交付

1. **2.16 → 2.17 过渡机制**
   - `main` 的 `AUM-version.txt` = `2.17`（旧版唯一能读到的「最新版本」）。
   - 旧工程 `ServerUI/ServerUI.csproj` / `ServerUI-Win7.csproj` / `MainForm.VER` 固定为 2.17。
   - 新增 `ServerUI/Services/ReleaseBootstrap.cs`：无令牌读 `releases/latest/download/latest.json`，
     下载 → sha256/size → PE/FileVersion → `--healthcheck` → `.bak` → 原子替换 → 重启。
   - `CheckAndUpdateAUM` / `CheckAUMUpdate` 已接入：优先发行包，失败才回落源码编译。
   - 只读验收：`ServerUI-*.exe --bridgecheck` → `ServerUI-bridgecheck.json`。

2. **版本路由（互不冲突）**
   - ≤2.16 只认 `AUM-version.txt`（2.17）；
   - 2.17 认 `latest.json`；
   - 2.21–2.23 保留原「tag 内 `AUM-version.txt` == tag」校验，因此发布时 CI 临时把该文件写成真实版本，打完 tag 再恢复 2.17；
   - ≥2.24 只认 `latest.json`，清单保持 `schema=1` 以兼容 2.21–2.23。

3. **无令牌客户端**
   - `AumGitHubSource` 删除 `api.github.com` 列表调用，改为：
     `LatestManifestUrl = .../releases/latest/download/latest.json`；
     清单原文缓存复用，兜底仅读 `/releases/latest` 的 302 Location。
   - `AumNet.AllowedHosts` 移除 `api.github.com`。
   - 清单新增可选 `tag` / `legacyBridge`；`minSupportedVersion` 改为 2.17，并对低版本给出「先升过渡版」提示。
   - `update.ps1` 默认停用（`AUM_LEGACY_SERVER_UPDATE=1` 才允许），并清空所有令牌字面量。
   - `SelfUpdateService` / `UpdateService` 的令牌常量已清空。

4. **服务端/GM 预编译包**
   - 新增 `ServerUI.Web/Bridge/ServerPackage.cs`：读 `server-latest.json`，按 commit 比对本地标记，
     下载校验后解压覆盖 `dist/win-x64` 与 `dfogmtool/publish`，跳过 Data/Pvf/DB/PVF/CRA。
   - `UpdateStartAsync` 优先走该通道；2.24+ 失败时默认不再回落 ps1。

5. **CI**
   - `release.yml`：版本校验改为读 csproj（`AUM-version.txt` 不再参与）。
   - 新增 `auto-release.yml`：每 6h 自动 +1 补丁号、发版、恢复 2.17 指针。
   - 新增 `server-release.yml`：每 6h 克隆上游（Secrets 只读令牌）→ 构建 → 发布 `server-latest`。
   - `tools/make-release.ps1`：清单增加 `tag` / `minSupportedVersion=2.17` / `legacyBridge`；
     不再改写 `AUM-version.txt`，改为校验 csproj 版本。

## 二、已验证

- `ServerUI.Web` 构建 0 错误；`--updatetest` **23/23**（含无令牌通道、新/旧清单解析）。
- `--dxtest` 10/10、`--dlltest` 12/12。
- 旧版 net10 与 net48 均构建通过。
- `--bridgecheck` 实网验证：`{"ok":true,"found":true,"latest":"2.23","tag":"v2.23","kind":"fd"}`（当时最新为 2.23）。

## 三、需要用户做的一次性操作

1. GitHub 仓库 Settings → Variables/Secrets：
   - `UPSTREAM_REPO`、`GMTOOL_REPO`（可选）
   - `UPSTREAM_READ_TOKEN`（只读 fine-grained PAT）
2. **吊销/轮换**旧的 GitGud / Gitee / GitHub 镜像令牌（历史提交里仍有字符串）。
3. 发布 2.24 后，用 2.17 过渡版实机点一次【更新AUM】做最终验收。

## 四、已知边界

- `server-release.yml` 依赖上游仓库结构（`DfoServer.csproj` / `DfoGmTool.csproj`），工作流会在找不到时明确报错。
- 2.24 的 `auto-release.yml` 首次运行前建议先手工 `workflow_dispatch` 验证一次。
- 2.18–2.20 未发布过 tag，实际链路只有 2.16 / 2.17 / 2.21–2.24。